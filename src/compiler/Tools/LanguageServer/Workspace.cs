using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace BSharp.Tools;

/// <summary>One .bs file as the editor sees it. Immutable: an edit makes a new one.</summary>
public sealed class Document(string path, SourceText text, int? version, bool open)
{
    public string Path { get; } = path;
    public SourceText Text { get; } = text;
    /// <summary>The editor's version, or null when the text came from disk.</summary>
    public int? Version { get; } = version;
    public bool IsOpen { get; } = open;
    private SyntaxTree? _tree;
    /// <summary>The same file with a tree that a compilation already holds.</summary>
    public Document(Document d, SyntaxTree tree) : this(d.Path, d.Text, d.Version, d.IsOpen) => _tree = tree;
    public SyntaxTree Tree => _tree ??= CSharpSyntaxTree.ParseText(Text, Frontend.ParseOptions, Path);
    public CompilationUnitSyntax Root => Tree.GetCompilationUnitRoot();
    public bool HasStatements => Root.Members.Any(m => m is GlobalStatementSyntax);

    private HashSet<string>? _names;
    /// <summary>Names this file declares at file level.</summary>
    public HashSet<string> Names => _names ??= [.. Structure.Members(Root).Select(m => m switch
    {
        BaseTypeDeclarationSyntax t => t.Identifier.ValueText + Arity((t as TypeDeclarationSyntax)?.TypeParameterList),
        DelegateDeclarationSyntax d => d.Identifier.ValueText + Arity(d.TypeParameterList),
        MethodDeclarationSyntax f => f.Identifier.ValueText + "(" + string.Join(",", f.ParameterList.Parameters.Select(p => p.Type?.ToString())),
        _ => "",
    }).Where(n => n.Length > 0)];
    private static string Arity(TypeParameterListSyntax? l) => l is null ? "" : "`" + l.Parameters.Count;
}

/// <summary>Files compiled together, bound on demand.</summary>
public sealed class CodeProgram(ImmutableArray<Document> documents, CSharpCompilation? library = null)
{
    public ImmutableArray<Document> Documents { get; } = documents;
    public bool IsLibrary => library != null;
    private readonly Lazy<CSharpCompilation> _compilation = new(() => library ?? Frontend.Create("program", documents.Select(d => d.Tree),
        documents.Any(d => d.HasStatements) ? OutputKind.ConsoleApplication : OutputKind.DynamicallyLinkedLibrary));
    public CSharpCompilation Compilation => _compilation.Value;

    private readonly Dictionary<SyntaxTree, SemanticModel> _models = [];
    public SemanticModel Model(SyntaxTree tree)
    {
        if (_models.TryGetValue(tree, out var m)) return m;
        var owner = Compilation.ContainsSyntaxTree(tree) ? Compilation : Frontend.Core;
        return _models[tree] = owner.GetSemanticModel(tree);
    }

    /// <summary>Trees of the program, then those of the base library.</summary>
    public IEnumerable<SyntaxTree> AllTrees => IsLibrary ? Compilation.SyntaxTrees : Documents.Select(d => d.Tree).Concat(Frontend.Core.SyntaxTrees);

    public bool Matches(ImmutableArray<Document> other) => Documents.Length == other.Length && Documents.Zip(other).All(p => ReferenceEquals(p.First, p.Second));
}

/// <summary>The documents of the workspace and the programs they form.</summary>
public sealed class Workspace
{
    private readonly Dictionary<string, Document> _documents = new(PathComparer);
    private readonly Dictionary<string, CodeProgram> _programs = new(PathComparer);
    public List<string> Roots { get; } = [];

    public static StringComparer PathComparer => OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;
    private static readonly string s_library = Path.Combine(Frontend.Root, "lib") + Path.DirectorySeparatorChar;
    public static bool IsLibraryFile(string path) => path.StartsWith(s_library, OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);

    public IEnumerable<Document> OpenDocuments => _documents.Values.Where(d => d.IsOpen);

    public void Open(string path, string text, int? version) => _documents[path] = new(path, SourceText.From(text, System.Text.Encoding.UTF8), version, true);

    public void Change(string path, int? version, IEnumerable<(LinePositionSpan? Range, string Text)> changes)
    {
        if (Get(path) is not { } doc) return;
        var text = doc.Text;
        foreach (var (range, s) in changes)
            text = range is { } r ? text.WithChanges(new TextChange(Positions.Span(text, r), s)) : SourceText.From(s, System.Text.Encoding.UTF8);
        _documents[path] = new(path, text, version, true);
    }

    public void Close(string path) => _documents.Remove(path);

    /// <summary>The file changed on disk.</summary>
    public void Refresh(string path) { if (_documents.TryGetValue(path, out var d) && !d.IsOpen) _documents.Remove(path); }

    public Document? Get(string path)
    {
        if (_documents.TryGetValue(path, out var d)) return d;
        try { return _documents[path] = new(path, SourceText.From(File.ReadAllText(path), System.Text.Encoding.UTF8), null, false); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>The program that contains a file.</summary>
    public CodeProgram? ProgramOf(string path)
    {
        if (Get(path) is not { } doc) return null;
        if (IsLibraryFile(path))
        {
            var core = Frontend.Core;
            var old = core.SyntaxTrees.FirstOrDefault(t => PathComparer.Equals(t.FilePath, path));
            if (old != null && !old.GetText().ContentEquals(doc.Text)) core = core.ReplaceSyntaxTree(old, doc.Tree);
            else if (old is null) core = core.AddSyntaxTrees(doc.Tree);
            return new CodeProgram([doc], core);
        }
        var docs = FilesOf(doc).Select(Get).OfType<Document>().ToImmutableArray();
        var key = docs[0].Path + "|" + docs.Length;
        if (_programs.TryGetValue(key, out var p) && p.Matches(docs)) return p;
        return _programs[key] = new CodeProgram(docs);
    }

    /// <summary>
    /// A file with top-level statements is a program together with the files of its folder that have none.
    /// A file that repeats names of its neighbours stands alone.
    /// </summary>
    private IEnumerable<string> FilesOf(Document doc)
    {
        if (Positions.IsUnsaved(doc.Path)) return [doc.Path];
        IEnumerable<string> names;
        try { names = Directory.EnumerateFiles(Path.GetDirectoryName(doc.Path)!, "*.bs"); }
        catch (IOException) { names = []; }
        var near = names.Concat(_documents.Values.Where(d => d.IsOpen && Path.GetDirectoryName(d.Path) == Path.GetDirectoryName(doc.Path)).Select(d => d.Path))
            .Distinct(PathComparer).Order(StringComparer.Ordinal).Select(Get).OfType<Document>().ToList();
        var modules = near.Where(d => !d.HasStatements).ToList();
        var mains = near.Where(d => d.HasStatements).ToList();
        if (!near.Contains(doc)) return [doc.Path];
        var group = doc.HasStatements ? modules.Prepend(doc).ToList() : mains.Count == 1 ? [mains[0], .. modules] : modules;
        var seen = new HashSet<string>();
        if (group.Any(d => d.Names.Any(n => !seen.Add(n)))) return [doc.Path];
        return group.Select(d => d.Path).Order(StringComparer.Ordinal);
    }

    /// <summary>Every .bs file under the workspace folders.</summary>
    public IEnumerable<Document> AllDocuments()
    {
        var paths = new HashSet<string>(PathComparer);
        foreach (var r in Roots)
        {
            var pending = new Stack<string>([r]);
            while (pending.TryPop(out var dir))
            {
                try
                {
                    foreach (var f in Directory.EnumerateFiles(dir, "*.bs")) paths.Add(f);
                    foreach (var d in Directory.EnumerateDirectories(dir))
                        if (Path.GetFileName(d) is not ("node_modules" or "bin" or "obj") and var n && n[0] != '.') pending.Push(d);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
        }
        foreach (var d in OpenDocuments) paths.Add(d.Path);
        return paths.Order(StringComparer.Ordinal).Select(Get).OfType<Document>();
    }
}
