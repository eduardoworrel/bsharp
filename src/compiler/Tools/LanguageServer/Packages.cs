using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using BSharp.Dotnet;

namespace BSharp.Tools;

/// <summary>Something wrong with a manifest, or with a dependency it names. Lines start at 0.</summary>
public sealed record ManifestProblem(string Path, int Line, string Code, string Message);

/// <summary>The package around a file. Without a unit, its manifest could not be read.</summary>
public sealed class PackageView
{
    public required string ManifestPath { get; init; }
    public Unit? Unit { get; init; }
    public Project? Project { get; init; }
    /// <summary>Why the dependencies could not be found.</summary>
    public string? Error { get; init; }
    private readonly Dictionary<string, DateTime> _read = [];

    public void Read(string file) => _read.TryAdd(file, File.GetLastWriteTimeUtc(file));
    /// <summary>False once a manifest or the lock file changed.</summary>
    public bool IsCurrent => _read.All(f => File.GetLastWriteTimeUtc(f.Key) == f.Value);

    /// <summary>What `bsharp check` would say about the manifest and the dependencies.</summary>
    public IEnumerable<ManifestProblem> Problems(CodeProgram program)
    {
        if (Error != null)
        {
            var m = Regex.Match(Error, @"^(.+?\.(?:toml|lock)):(?:(\d+):)? (.*)$", RegexOptions.Singleline);
            yield return m.Success && Path.IsPathRooted(m.Groups[1].Value) ? new(m.Groups[1].Value, m.Groups[2].Success ? int.Parse(m.Groups[2].Value) - 1 : 0, "BS8500", m.Groups[3].Value) : new(ManifestPath, 0, "BS8500", Error);
        }
        if (Unit is null || Project is null) yield break;
        foreach (var (unit, compilation) in Unit.Closure(true).Zip(program.Exact().References))
        {
            int line = Math.Max(0, Array.FindIndex(File.ReadAllLines(ManifestPath), l => Regex.IsMatch(l, $@"^\s*""?{Regex.Escape(unit.Name)}""?\s*=")));
            if (Verify(unit, compilation, Project.Allowed(Unit, unit)) is { } bad) yield return new(ManifestPath, line, bad.Code, bad.Message);
        }
    }

    /// <summary>Whether a dependency may use .NET. The others must not even make the editor restore what they ask for.</summary>
    public bool MayUseDotnet(int dependency, CSharpCompilation c) => Unit is null || Project is null || Unit.Closure(true) is var all && dependency < all.Count && Permissions.CheckDotnet("", c.SyntaxTrees, Project.Allowed(Unit, all[dependency])).Count == 0;

    // A dependency keeps its compilation until one of its files changes.
    private static readonly ConditionalWeakTable<CSharpCompilation, Tuple<string, (string Code, string Message)?>> s_verified = [];
    private static (string Code, string Message)? Verify(Unit u, CSharpCompilation c, HashSet<string>? allowed)
    {
        var key = allowed is null ? "*" : string.Join(',', allowed.Order(StringComparer.Ordinal));
        if (s_verified.TryGetValue(c, out var known) && known.Item1 == key) return known.Item2;
        (string, string)? r = null;
        if (Permissions.Check(u.Name, c, allowed, !u.Fetched).FirstOrDefault() is { } d) r = (d.Id, $"{d.Message}\n{Place(d.Location)}" + (d.Hint is null ? "" : "\nhelp: " + d.Hint));
        else if (c.GetDiagnostics().FirstOrDefault(x => x.Severity == DiagnosticSeverity.Error && x.Id != "CS5001") is { } e)
            r = (e.Id, $"package `{u.Name}` has errors: {e.GetMessage(System.Globalization.CultureInfo.InvariantCulture)}\n{Place(e.Location)}");
        s_verified.AddOrUpdate(c, new(key, r));
        return r;
    }
    private static string Place(Location l) => l.GetLineSpan() is var s ? $"{s.Path}:{s.StartLinePosition.Line + 1}" : "";
}

/// <summary>Finds the package of each file and binds dependencies, with the text of the editor.</summary>
public sealed class PackageFinder(Func<string, IEnumerable<Document>> documentsUnder)
{
    private readonly Dictionary<string, PackageView> _packages = new(Workspace.PathComparer);
    private readonly Dictionary<string, (ImmutableArray<Document> Documents, ImmutableArray<CSharpCompilation> References, CSharpCompilation Compilation)> _bound = new(Workspace.PathComparer);

    /// <summary>A manifest or the lock file appeared, changed or was deleted.</summary>
    public void Clear() => _packages.Clear();

    public static bool IsManifest(string path) => Path.GetFileName(path) is Manifest.FileName or Manifest.LockName;

    /// <summary>The package a file is compiled with. Null for files outside `src`, `tests` and `benchmarks`: they are on their own.</summary>
    public PackageView? Of(string path)
    {
        string? dir = Path.GetDirectoryName(path), below = null;
        while (dir != null && !File.Exists(Path.Combine(dir, Manifest.FileName))) (dir, below) = (Path.GetDirectoryName(dir), Path.GetFileName(dir));
        if (dir is null || below is not ("src" or "tests" or "benchmarks")) return null;
        var manifest = Path.Combine(dir, Manifest.FileName);
        if (_packages.TryGetValue(manifest, out var known) && known.IsCurrent) return known;
        var view = Open(manifest, known);
        if (view.Error is null && view.Unit is null) return null; // a workspace is not a package
        return _packages[manifest] = view;
    }

    private PackageView Open(string path, PackageView? older)
    {
        PackageView view;
        Manifest? own = null;
        try
        {
            own = Manifest.Load(path);
            if (own.Name.Length == 0) return new() { ManifestPath = path };
            // Never writes the lock file or uses the network: that is for commands the user runs.
            var project = Projects.Open(own.Dir, new PackageOptions(Offline: true, Locked: true));
            view = new() { ManifestPath = path, Project = project, Unit = project!.Members.First(u => u.Manifest.Path == own.Path) };
            foreach (var u in project.Members.Concat(project.Members.SelectMany(u => u.Closure(true))))
            {
                // Files of fetched packages are seen as this project sees them.
                if (u.Fetched) _packages.TryAdd(u.Manifest.Path, new() { ManifestPath = u.Manifest.Path, Project = project, Unit = u });
                else view.Read(u.Manifest.Path);
            }
            view.Read(project.Root.Path);
            view.Read(project.LockPath);
        }
        catch (Exception e) when (e is CliError or IOException or UnauthorizedAccessException)
        {
            // Half-written manifests keep the last dependencies that worked.
            view = new() { ManifestPath = path, Error = e.Message, Project = older?.Project, Unit = older?.Unit ?? (own is { Name.Length: > 0 } ? new Unit(own, false) : null) };
        }
        view.Read(path);
        return view;
    }

    public ImmutableArray<Document> Documents(Unit u) => [.. new[] { "src", "tests", "benchmarks" }.SelectMany(f => documentsUnder(Path.Combine(u.Dir, f)))];

    /// <summary>The dependencies, each bound from its sources.</summary>
    public ImmutableArray<CSharpCompilation> References(Unit u, bool tests) => [.. u.Closure(tests).Select(Bind)];

    private CSharpCompilation Bind(Unit u)
    {
        ImmutableArray<Document> docs = [.. documentsUnder(Path.Combine(u.Dir, "src"))];
        var refs = References(u, false);
        if (_bound.TryGetValue(u.Manifest.Path, out var b) && Same(b.Documents, docs) && Same(b.References, refs)) return b.Compilation;
        var c = Frontend.Create(u.Name, docs.Select(d => d.Tree), references: refs);
        _bound[u.Manifest.Path] = (docs, refs, c);
        return c;
    }

    public static bool Same<T>(ImmutableArray<T> a, ImmutableArray<T> b) where T : class => a.Length == b.Length && a.Zip(b).All(p => ReferenceEquals(p.First, p.Second));
}
