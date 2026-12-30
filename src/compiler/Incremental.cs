using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace BSharp;

/// <summary>
/// What the last successful check of a compilation learnt, kept in the cache. While the declarations stay the same, a function that did not
/// change is right as long as the borrow summaries of the functions it calls did not change either.
/// </summary>
internal sealed class Incremental
{
    private sealed record Entry(string Body, Checker.Summary? Summary, ImmutableArray<string> Uses);

    private readonly string _file;
    private readonly string _declarations;
    private readonly Dictionary<string, Entry> _old = [];
    private readonly Dictionary<IMethodSymbol, (string Key, string Body)> _now = new(SymbolEqualityComparer.Default);
    /// <summary>Functions to check, or null for all.</summary>
    public HashSet<IMethodSymbol>? Dirty { get; private set; }

    private static string Hash(string s) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(s)))[..32];

    public static readonly Lazy<string> Tool = new(() => Hash(string.Join(';',
        Directory.EnumerateFiles(AppContext.BaseDirectory, "*").Concat(Directory.EnumerateFiles(Path.Combine(Frontend.Root, "lib"), "*.bs", SearchOption.AllDirectories))
            .Order(StringComparer.Ordinal).Select(f => new FileInfo(f)).Select(f => $"{f.FullName}:{f.Length}:{f.LastWriteTimeUtc.Ticks}"))));

    public Incremental(CSharpCompilation c, List<IMethodSymbol> methods, IEnumerable<INamedTypeSymbol> types)
    {
        var trees = string.Join('\n', c.SyntaxTrees.Select(t => t.FilePath));
        _file = Path.Combine(PackageCache.Root, "checks", Hash($"{Tool.Value}\n{c.Assembly.Name}\n{trees}"));
        var bodies = c.SyntaxTrees.ToDictionary(t => t, _ => new List<Microsoft.CodeAnalysis.Text.TextSpan>());
        foreach (var m in methods)
        {
            var spans = Body(m).ToList();
            var text = new StringBuilder();
            foreach (var n in spans) { bodies[n.SyntaxTree].Add(n.Span); text.Append(n.ToString()).Append('\0'); }
            _now[m] = (Stamps.Key(m), Hash(text.ToString()));
        }
        // Everything outside the bodies, and the few facts about bodies that others can see.
        var rest = new StringBuilder();
        foreach (var t in c.SyntaxTrees)
        {
            int at = 0;
            var text = t.GetText().ToString();
            foreach (var s in bodies[t].OrderBy(s => s.Start)) { if (s.Start < at) continue; rest.Append(text, at, s.Start - at).Append('\u0001'); at = s.End; }
            rest.Append(text, at, text.Length - at).Append('\0');
        }
        foreach (var m in methods) if (m.IsIterator() || m.MethodKind == MethodKind.PropertyGet && Getters.GivesOwned(m)) rest.Append(_now[m].Key).Append('\0');
        foreach (var t in types) foreach (var p in Ty.CapturedPrimaryParameters(t)) rest.Append(Stamps.Key(t)).Append('.').Append(p.Name).Append('\0');
        foreach (var r in References(c)) foreach (var t in r.SyntaxTrees) rest.Append(t.GetText().ToString()).Append('\0');
        _declarations = Hash(rest.ToString());

        try { if (File.Exists(_file)) Read(File.ReadAllLines(_file)); }
        catch (Exception e) when (e is IOException or FormatException or IndexOutOfRangeException) { _old.Clear(); }
        if (_old.Count > 0) Dirty = new(methods.Where(m => !_old.TryGetValue(_now[m].Key, out var e) || e.Body != _now[m].Body), SymbolEqualityComparer.Default);
    }

    private static IEnumerable<CSharpCompilation> References(CSharpCompilation c)
        => c.References.OfType<CompilationReference>().Select(r => r.Compilation).OfType<CSharpCompilation>().Where(r => r != Frontend.Core).SelectMany(r => References(r).Prepend(r)).Distinct();

    /// <summary>The parts of a function that only it sees.</summary>
    private static IEnumerable<SyntaxNode> Body(IMethodSymbol m)
    {
        if (m.ContainingType.IsRefinement()) return [];
        var n = m.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax();
        SyntaxNode? body = n switch
        {
            BaseMethodDeclarationSyntax b => (SyntaxNode?)b.Body ?? b.ExpressionBody,
            // With `field`, the body also declares.
            AccessorDeclarationSyntax a when !a.DescendantTokens().Any(t => t.Text == "field") => (SyntaxNode?)a.Body ?? a.ExpressionBody,
            ArrowExpressionClauseSyntax a => a.DescendantTokens().Any(t => t.Text == "field") ? null : a,
            _ => null,
        };
        return n is CompilationUnitSyntax unit ? unit.Members.OfType<GlobalStatementSyntax>() : body is null ? [] : [body];
    }

    private void Read(string[] lines)
    {
        if (lines.Length == 0 || lines[0] != _declarations) return;
        foreach (var l in lines.Skip(1))
        {
            var p = l.Split('\t');
            _old[p[0]] = new(p[1], p[2] == "-" ? null : Checker.Summary.Parse(p[2]), [.. p.Skip(3)]);
        }
    }

    /// <summary>
    /// Adds to the functions to check those that call one whose summary changed, until there are none, and returns the summaries for the rest.
    /// </summary>
    public Checker.Summaries Settle(Func<IMethodSymbol, MirBody?> bodies)
    {
        if (Dirty is null) return new(bodies);
        var byKey = _now.ToDictionary(p => p.Value.Key, p => p.Key);
        var users = _old.SelectMany(o => o.Value.Uses.Select(u => (u, o.Key))).ToLookup(x => x.u, x => x.Key);
        while (true)
        {
            var s = new Checker.Summaries(bodies);
            foreach (var (m, (key, _)) in _now) if (!Dirty.Contains(m) && _old[key].Summary is { } known) s.Learn(m, known);
            var more = new List<IMethodSymbol>();
            foreach (var m in Dirty)
                if (_old.TryGetValue(_now[m].Key, out var e) && e.Summary is { } before && (s.Find(m) is not { } after || !after.Same(before)))
                    foreach (var u in users[_now[m].Key]) if (byKey.TryGetValue(u, out var user) && !Dirty.Contains(user)) more.Add(user);
            if (more.Count == 0) return s;
            Dirty.UnionWith(more);
        }
    }

    /// <summary>Remembers a check that found nothing wrong.</summary>
    public void Save(Checker.Summaries summaries)
    {
        if (Dirty is { Count: 0 }) return;
        var sb = new StringBuilder(_declarations).Append('\n');
        foreach (var (m, (key, body)) in _now)
        {
            var uses = Dirty is null || Dirty.Contains(m) ? summaries.Uses(m).Select(Stamps.Key) : _old[key].Uses;
            sb.Append(key).Append('\t').Append(body).Append('\t').Append(summaries.Done(m)?.ToString() ?? "-");
            foreach (var u in uses) sb.Append('\t').Append(u);
            sb.Append('\n');
        }
        Write(_file, sb.ToString());
    }

    internal static void Write(string file, string text)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            var temp = $"{file}.{Guid.NewGuid().ToString("N")[..8]}";
            File.WriteAllText(temp, text);
            File.Move(temp, file, true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    // ---- the library ----

    /// <summary>
    /// Summaries of library functions. They depend on the program only through its types that extend a type of the library and hold borrows,
    /// so programs with the same ones share a file.
    /// </summary>
    internal sealed class Library
    {
        private readonly string _file;
        private readonly Dictionary<string, Checker.Summary> _known = [];
        private readonly HashSet<string> _fresh = [];

        public Library(IEnumerable<INamedTypeSymbol> types)
        {
            var seen = new SortedSet<string>(StringComparer.Ordinal);
            foreach (var t in types)
            {
                var bases = t.AllInterfaces.ToList();
                for (var b = t.BaseType; b != null; b = b.BaseType) bases.Add(b);
                bases.RemoveAll(b => !Stamps.InLibrary(b) || b.SpecialType == SpecialType.System_Object);
                if (bases.Count > 0 && Ty.Of(t).ShowsBorrow) foreach (var b in bases) seen.Add(Stamps.Key(b));
            }
            _file = Path.Combine(PackageCache.Root, "checks", "library-" + Hash(Tool.Value + "\n" + string.Join('\n', seen)));
            try
            {
                if (File.Exists(_file)) foreach (var l in File.ReadLines(_file)) if (l.Split('\t') is [var k, var s]) _known[k] = Checker.Summary.Parse(s);
            }
            catch (Exception e) when (e is IOException or FormatException or IndexOutOfRangeException) { _known.Clear(); }
        }

        public Checker.Summary? Find(IMethodSymbol m) { lock (_known) return _known.GetValueOrDefault(Stamps.Key(m)); }
        public void Add(IMethodSymbol m, Checker.Summary s) { lock (_known) if (_known.TryAdd(Stamps.Key(m), s)) _fresh.Add(Stamps.Key(m)); }
        public void Save()
        {
            lock (_known) if (_fresh.Count > 0) Write(_file, string.Concat(_known.OrderBy(k => k.Key, StringComparer.Ordinal).Select(k => $"{k.Key}\t{k.Value}\n")));
        }
    }
}
