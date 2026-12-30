using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace BSharp;

/// <summary>One package ready to compile. It becomes one Roslyn compilation, so `internal` stays inside it.</summary>
public sealed class Unit(Manifest manifest, bool fetched)
{
    public Manifest Manifest { get; } = manifest;
    public string Name => Manifest.Name;
    public string Dir => Manifest.Dir;
    /// <summary>Came from a repository, not from this machine's folders: it only reaches the services the project grants.</summary>
    public bool Fetched { get; } = fetched;
    public string Checksum { get; init; } = "";
    public List<Unit> References { get; } = [];
    public List<Unit> TestReferences { get; } = [];

    public IReadOnlyList<string> Sources => _sources ??= Under("src");
    public IReadOnlyList<string> Tests => _tests ??= Under("tests");
    public IReadOnlyList<string> Benchmarks => _benchmarks ??= Under("benchmarks");
    /// <summary>Every B# file of the package.</summary>
    public IReadOnlyList<string> Files => [.. Sources, .. Tests, .. Benchmarks];
    private IReadOnlyList<string>? _sources, _tests, _benchmarks;

    private List<string> Under(string folder)
    {
        var d = Path.Combine(Dir, folder);
        return Directory.Exists(d) ? [.. Directory.EnumerateFiles(d, "*.bs", SearchOption.AllDirectories).Order(StringComparer.Ordinal)] : [];
    }

    /// <summary>The packages this one needs, dependencies first, without itself.</summary>
    public List<Unit> Closure(bool tests)
    {
        var r = new List<Unit>();
        void Add(Unit u) { if (r.Contains(u)) return; foreach (var d in u.References) Add(d); r.Add(u); }
        foreach (var d in References) Add(d);
        if (tests) foreach (var d in TestReferences) Add(d);
        r.Remove(this);
        return r;
    }
}

/// <summary>The packages a command works on, with their dependencies resolved.</summary>
public sealed class Project(Manifest root, IReadOnlyList<Unit> members)
{
    /// <summary>The workspace manifest, or the package's own when there is no workspace.</summary>
    public Manifest Root { get; } = root;
    public IReadOnlyList<Unit> Members { get; } = members;
    public string LockPath => Path.Combine(Root.Dir, Manifest.LockName);

    /// <summary>What a package may use when `root` is being built: null means everything.</summary>
    public HashSet<string>? Allowed(Unit root, Unit package)
    {
        HashSet<string>? limit = null;
        bool free = !package.Fetched;
        var granted = new HashSet<string>(Root.Grants.GetValueOrDefault(package.Name) ?? []);
        foreach (var u in root.Closure(true).Append(root).Where(u => !u.Fetched))
            foreach (var d in u.Manifest.Dependencies.Concat(u.Manifest.TestDependencies))
                if (d.Name == package.Name && d.Services != null) { granted.UnionWith(d.Services); limit = granted; }
        return limit ?? (free ? null : granted);
    }
}

public static class Projects
{
    /// <summary>The package that contains a file, resolved from the lock file without using the network. Null outside a project.</summary>
    public static Unit? ForFile(string path)
    {
        path = Path.GetFullPath(path);
        if (Manifest.Find(Path.GetDirectoryName(path)!) is not { Name.Length: > 0 } m) return null;
        var p = Open(m.Dir, new PackageOptions(Offline: true, Locked: true));
        return p?.Members.FirstOrDefault(u => u.Manifest.Path == m.Path);
    }

    /// <summary>The project around a folder. Members is every package of the workspace, or the package alone.</summary>
    public static Project? Open(string dir, PackageOptions options)
    {
        if (Manifest.Find(dir) is not { } nearest) return null;
        var (root, members) = Workspace(nearest);
        return new Resolver(root, options).Resolve(members);
    }

    /// <summary>The workspace a manifest belongs to and the manifests of its members.</summary>
    public static (Manifest Root, List<Manifest> Members) Workspace(Manifest m)
    {
        if (m.Members != null) return (m, Members(m));
        for (var d = Directory.GetParent(m.Dir); d != null; d = d.Parent)
        {
            var f = Path.Combine(d.FullName, Manifest.FileName);
            if (!File.Exists(f)) continue;
            var w = Manifest.Load(f);
            if (w.Members == null) continue;
            var all = Members(w);
            if (all.Exists(x => x.Path == m.Path)) return (w, all);
        }
        return (m, [m]);
    }

    private static List<Manifest> Members(Manifest w)
    {
        var r = new List<Manifest>();
        if (w.Name != "") r.Add(w);
        foreach (var pattern in w.Members!)
        {
            if (Path.IsPathRooted(pattern) || pattern.Split('/').Contains("..")) throw new CliError($"{w.Path}: member `{pattern}` must be inside the workspace");
            IEnumerable<string> dirs = pattern.EndsWith("/*") || pattern == "*"
                ? Directory.Exists(Path.Combine(w.Dir, pattern[..^1])) ? Directory.EnumerateDirectories(Path.Combine(w.Dir, pattern[..^1])).Where(d => File.Exists(Path.Combine(d, Manifest.FileName))).Order(StringComparer.Ordinal) : []
                : [Path.Combine(w.Dir, pattern)];
            foreach (var d in dirs)
            {
                var f = Path.Combine(d, Manifest.FileName);
                if (!File.Exists(f)) throw new CliError($"{w.Path}: member `{pattern}` has no {Manifest.FileName}");
                var m = Manifest.Load(f);
                if (m.Name == "") throw new CliError($"{m.Path}: a workspace member needs a [package] table");
                if (r.Exists(x => x.Path == m.Path)) continue;
                if (r.Find(x => x.Name == m.Name) is { } same) throw new CliError($"{m.Path}: package `{m.Name}` is also defined in {same.Path}");
                r.Add(m);
            }
        }
        return r;
    }

    private static readonly Dictionary<Unit, List<SyntaxTree>> s_trees = [];
    private static List<SyntaxTree> Trees(Unit u) { lock (s_trees) return s_trees.TryGetValue(u, out var t) ? t : s_trees[u] = Trees(u.Sources); }

    public static bool UsesDotnet(Unit u) => Trees(u).Any(BSharp.Dotnet.DotnetBinder.IsUsed);

    /// <summary>
    /// The .NET members that a program and its packages use, declared once for all of them, so that a .NET object can go from one package to another.
    /// Null when nothing uses .NET, or when `problems` says why it cannot be used.
    /// </summary>
    public static (Dotnet.DotnetBindings Bindings, CSharpCompilation Declarations)? Net(Project project, Unit u, IReadOnlyList<SyntaxTree> own, bool tests, List<Diag> problems)
    {
        var packages = u.Closure(tests);
        foreach (var d in packages) problems.AddRange(Permissions.CheckDotnet(d.Name, Trees(d), project.Allowed(u, d)));
        if (problems.Count > 0) return null;
        return BSharp.Dotnet.DotnetBinder.Bind([.. packages.SelectMany(Trees), .. own], problems) is { } net ? (net, Declarations(net)) : null;
    }
    public static CSharpCompilation Declarations(Dotnet.DotnetBindings net) => Frontend.Create("dotnet", [net.Tree], OutputKind.DynamicallyLinkedLibrary);

    private static readonly Dictionary<(Unit, CSharpCompilation?), CSharpCompilation> s_compiled = [];

    /// <summary>Binds the sources of a package, as its dependents see it.</summary>
    public static CSharpCompilation Compile(Unit u, CSharpCompilation? net = null)
    {
        lock (s_compiled) if (s_compiled.TryGetValue((u, net), out var c)) return c;
        var r = Compile(u, Trees(u), false, net);
        lock (s_compiled) return s_compiled[(u, net)] = r;
    }

    /// <summary>Binds chosen files of a package: its sources with tests or benchmarks.</summary>
    public static CSharpCompilation Compile(Unit u, IReadOnlyList<SyntaxTree> trees, bool tests, CSharpCompilation? net = null)
        => Frontend.Create(u.Name, trees, references: [.. u.Closure(tests).Select(d => Compile(d, net)), .. net is null ? Array.Empty<CSharpCompilation>() : [net]]);

    public static List<SyntaxTree> Trees(IReadOnlyList<string> files) => [.. files.AsParallel().AsOrdered().Select(f => Frontend.Parse(File.ReadAllText(f), Display(f)))];

    /// <summary>Path as shown in messages: relative when the file is under the current folder.</summary>
    public static string Display(string file)
    {
        var r = Path.GetRelativePath(Environment.CurrentDirectory, file);
        return r.StartsWith("..") ? file : r;
    }

    /// <summary>True when some file has top-level statements or a `Main`.</summary>
    public static bool IsProgram(IEnumerable<SyntaxTree> trees) => trees.Any(t =>
    {
        var root = t.GetCompilationUnitRoot();
        return root.Members.Any(m => m is GlobalStatementSyntax)
            || root.DescendantNodes(n => n is CompilationUnitSyntax or BaseNamespaceDeclarationSyntax or TypeDeclarationSyntax).Any(n => n is MethodDeclarationSyntax { Identifier.ValueText: "Main" } m && m.Modifiers.Any(SyntaxKind.StaticKeyword));
    });
}
