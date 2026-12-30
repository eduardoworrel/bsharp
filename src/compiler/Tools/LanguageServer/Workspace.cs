using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;
using BSharp.Dotnet;

namespace BSharp.Tools;

/// <summary>One .bs file as the editor sees it. Immutable: an edit makes a new one.</summary>
public sealed class Document(string path, SourceText text, int? version, bool open)
{
    public string Path { get; } = path;
    public SourceText Text { get; } = text;
    /// <summary>The editor's version, or null when the text came from disk.</summary>
    public int? Version { get; } = version;
    public bool IsOpen { get; } = open;
    private static long s_clock;
    /// <summary>Grows with every opening and edit.</summary>
    public long Touched { get; } = Interlocked.Increment(ref s_clock);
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
/// <param name="older">What these files were before the last edit. Its view of .NET serves until the new one is ready.</param>
public sealed class CodeProgram(ImmutableArray<Document> documents, CSharpCompilation? library = null, CodeProgram? older = null, PackageView? package = null, ImmutableArray<CSharpCompilation> references = default)
{
    /// <summary>The package these files are, when there is one.</summary>
    public PackageView? Package { get; } = package;
    /// <summary>Its dependencies, in the order of <see cref="Unit.Closure"/>.</summary>
    public ImmutableArray<CSharpCompilation> References { get { _ = Compilation; return _references; } }
    /// <summary>The same before .NET is known. The files are the same ones.</summary>
    private readonly ImmutableArray<CSharpCompilation> _plain = references.IsDefault ? [] : references;
    public ImmutableArray<Document> Documents { get; } = documents;
    public bool IsLibrary => library != null;

    private readonly Lock _lock = new();
    private CSharpCompilation? _compilation;
    private DotnetBindings? _dotnet, _known = older?._known;
    private ImmutableArray<CSharpCompilation> _references = [];
    private (CSharpCompilation Compilation, ImmutableArray<CSharpCompilation> References, DotnetBindings? Dotnet, IReadOnlyList<Diag> Problems)? _exact;
    private List<SyntaxTree>? _trees;
    /// <summary>Everything that may use .NET: the dependencies that are allowed to, and the program.</summary>
    private List<SyntaxTree> DotnetTrees => _trees ??= [.. _plain.Where((c, i) => Package?.MayUseDotnet(i, c) != false).SelectMany(c => c.SyntaxTrees).Where(t => t.FilePath != "<usings>"), .. Documents.Select(d => d.Tree)];
    private readonly Dictionary<SyntaxTree, SemanticModel> _models = [];

    /// <summary>What requests of the editor use. For a program that uses .NET, members named for the first time appear once <see cref="Exact"/> has run.</summary>
    public CSharpCompilation Compilation
    {
        get
        {
            lock (_lock) if (_compilation != null) return _compilation;
            if (library is null && _known is { } stale && DotnetTrees.Any(DotnetBinder.IsUsed) && !DotnetCache.Has(DotnetTrees)) lock (_lock) { _dotnet = stale; if (_compilation is null) (_compilation, _references) = Create(stale); return _compilation; }
            var (c, refs, net, _) = Exact();
            lock (_lock) { if (_compilation is null) (_compilation, _references, _dotnet) = (c, refs, net); return _compilation; }
        }
    }

    /// <summary>The .NET libraries behind <see cref="Compilation"/>.</summary>
    public DotnetBindings? Dotnet { get { _ = Compilation; return _dotnet; } }

    /// <summary>The program as the compiler would see it. It may take a while: the .NET members it names have to be found.</summary>
    public (CSharpCompilation Compilation, ImmutableArray<CSharpCompilation> References, DotnetBindings? Dotnet, IReadOnlyList<Diag> Problems) Exact()
    {
        lock (_lock) if (_exact is { } known) return known;
        if (library != null) return (library, [], null, []);
        var (net, problems) = DotnetCache.Bind(DotnetTrees);
        lock (_lock)
        {
            if (net != null) _known = net;
            if (_exact is { } done) return done;
            var (c, refs) = Create(net);
            return (_exact = (c, refs, net, problems)).Value;
        }
    }

    /// <summary>Between two requests: leaves the older view of .NET once the exact one is ready.</summary>
    public void Settle()
    {
        lock (_lock)
        {
            if (_exact is not { } e || _compilation is null || ReferenceEquals(e.Compilation, _compilation)) return;
            (_compilation, _references, _dotnet) = (e.Compilation, e.References, e.Dotnet);
            _models.Clear();
        }
    }

    /// <summary>Binds the program and its dependencies. In a package the .NET declarations are apart, since all of them share one set.</summary>
    private (CSharpCompilation Compilation, ImmutableArray<CSharpCompilation> References) Create(DotnetBindings? net)
    {
        var kind = Documents.Any(d => d.HasStatements) || Package != null && Projects.IsProgram(Documents.Select(d => d.Tree)) ? OutputKind.ConsoleApplication : OutputKind.DynamicallyLinkedLibrary;
        var trees = Documents.Select(d => d.Tree);
        if (Package?.Unit is not { } unit) return (Frontend.Create("program", net is null ? trees : trees.Append(net.Tree), kind, _plain), _plain);
        if (net is null) return (Frontend.Create(unit.Name, trees, kind, _plain), _plain);
        var shared = Projects.Declarations(net);
        var bound = new Dictionary<CSharpCompilation, CSharpCompilation>();
        // Each comes after those it refers to.
        foreach (var r in _plain)
            bound[r] = r.WithReferences(r.References.Select(x => x is CompilationReference { Compilation: CSharpCompilation c } && bound.TryGetValue(c, out var with) ? with.ToMetadataReference() : x).Append(shared.ToMetadataReference()));
        ImmutableArray<CSharpCompilation> refs = [.. _plain.Select(r => bound[r])];
        return (Frontend.Create(unit.Name, trees, kind, [.. refs, shared]), refs);
    }

    public SemanticModel Model(SyntaxTree tree)
    {
        if (_models.TryGetValue(tree, out var m)) return m;
        var owner = Compilation.ContainsSyntaxTree(tree) ? Compilation : Compilation.References.OfType<CompilationReference>().Select(r => r.Compilation).FirstOrDefault(r => r.ContainsSyntaxTree(tree)) ?? Frontend.Core;
        return _models[tree] = owner.GetSemanticModel(tree);
    }

    /// <summary>Trees of the program, then those of its dependencies and of the base library.</summary>
    public IEnumerable<SyntaxTree> AllTrees => IsLibrary ? Compilation.SyntaxTrees : Documents.Select(d => d.Tree).Concat(_plain.SelectMany(r => r.SyntaxTrees).Where(t => t.FilePath != "<usings>")).Concat(Frontend.Core.SyntaxTrees);

    /// <summary>Whether a file is part of the program or of a dependency.</summary>
    public bool Contains(string path) => Documents.Any(d => Workspace.PathComparer.Equals(d.Path, path)) || _plain.Any(r => r.SyntaxTrees.Any(t => Workspace.PathComparer.Equals(t.FilePath, path)));

    public bool Matches(ImmutableArray<Document> docs, PackageView? package, ImmutableArray<CSharpCompilation> references)
        => ReferenceEquals(Package, package) && PackageFinder.Same(Documents, docs) && PackageFinder.Same(_plain, references);
}

/// <summary>The documents of the workspace and the programs they form.</summary>
public sealed class Workspace
{
    private readonly Dictionary<string, Document> _documents = new(PathComparer);
    private readonly Dictionary<string, CodeProgram> _programs = new(PathComparer);
    public List<string> Roots { get; } = [];
    private readonly PackageFinder _packages;
    public Workspace() => _packages = new(DocumentsUnder);

    public static StringComparer PathComparer => OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;
    private static readonly string s_library = Path.Combine(Frontend.Root, "lib") + Path.DirectorySeparatorChar;
    public static bool IsLibraryFile(string path) => path.StartsWith(s_library, OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);

    /// <summary>Open documents, the last one touched first.</summary>
    public IEnumerable<Document> OpenDocuments => _documents.Values.Where(d => d.IsOpen).OrderByDescending(d => d.Touched);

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
    public void Refresh(string path) { if (PackageFinder.IsManifest(path)) _packages.Clear(); else if (_documents.TryGetValue(path, out var d) && !d.IsOpen) _documents.Remove(path); }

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
        var package = Positions.IsUnsaved(path) ? null : _packages.Of(path);
        var docs = package?.Unit is { } unit ? _packages.Documents(unit) : [.. FilesOf(doc).Select(Get).OfType<Document>()];
        var references = package?.Unit is { } user ? _packages.References(user, true) : [];
        var key = package?.Unit is null ? docs[0].Path + "|" + docs.Length : package.ManifestPath;
        if (_programs.TryGetValue(key, out var p) && p.Matches(docs, package, references)) return p;
        return _programs[key] = new CodeProgram(docs, older: p, package: package, references: references);
    }

    /// <summary>The .bs files below a folder, those not saved yet included.</summary>
    private IEnumerable<Document> DocumentsUnder(string folder)
    {
        IEnumerable<string> names = Directory.Exists(folder) ? Directory.EnumerateFiles(folder, "*.bs", SearchOption.AllDirectories) : [];
        var open = _documents.Values.Where(d => d.IsOpen && d.Path.StartsWith(folder + Path.DirectorySeparatorChar, OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase)).Select(d => d.Path);
        return names.Concat(open.ToList()).Distinct(PathComparer).Order(StringComparer.Ordinal).ToList().Select(Get).OfType<Document>();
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
