using System.Text.RegularExpressions;

namespace BSharp;

/// <summary>Release number: major.minor.patch with an optional pre-release part.</summary>
public readonly record struct SemVersion(int Major, int Minor, int Patch, string Pre = "") : IComparable<SemVersion>
{
    private static readonly Regex s_form = new(@"^v?(0|[1-9]\d{0,8})\.(0|[1-9]\d{0,8})\.(0|[1-9]\d{0,8})(?:-([0-9A-Za-z.-]+))?(?:\+[0-9A-Za-z.-]+)?$", RegexOptions.CultureInvariant);

    public static SemVersion? TryParse(string s) => s_form.Match(s) is { Success: true } m
        ? new(int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value), int.Parse(m.Groups[3].Value), m.Groups[4].Value) : null;
    public static SemVersion Parse(string s) => TryParse(s) ?? throw new CliError($"`{s}` is not a version; write it as 1.2.3");

    public int CompareTo(SemVersion o)
    {
        int c = (Major, Minor, Patch).CompareTo((o.Major, o.Minor, o.Patch));
        if (c != 0 || Pre == o.Pre) return c;
        if (Pre == "" || o.Pre == "") return Pre == "" ? 1 : -1;
        string[] a = Pre.Split('.'), b = o.Pre.Split('.');
        for (int i = 0; i < Math.Min(a.Length, b.Length); i++)
        {
            bool na = long.TryParse(a[i], out var x), nb = long.TryParse(b[i], out var y);
            c = na && nb ? x.CompareTo(y) : na != nb ? (na ? -1 : 1) : string.CompareOrdinal(a[i], b[i]);
            if (c != 0) return c;
        }
        return a.Length.CompareTo(b.Length);
    }
    /// <summary>Same major version; before 1.0, same minor version.</summary>
    public bool CompatibleWith(SemVersion o) => Major == o.Major && (Major > 0 || Minor == o.Minor);
    public override string ToString() => $"{Major}.{Minor}.{Patch}{(Pre == "" ? "" : "-" + Pre)}";
}

public abstract record Source;
public sealed record PathSource(string Path) : Source;
/// <summary>Ref is `version 1.2.3`, `tag x`, `branch x` or `rev x`. Folder is the package's place in the repository ("" is the root).</summary>
public sealed record GitSource(string Url, string Ref, string Folder) : Source
{
    public SemVersion? Version => Ref.StartsWith("version ") ? SemVersion.Parse(Ref[8..]) : null;
}

/// <summary>Services is what the project lets the dependency use; null means it was not written.</summary>
public sealed record Dependency(string Name, Source Source, IReadOnlyList<string>? Services);

/// <summary>A `bsharp.toml` file.</summary>
public sealed class Manifest
{
    public const string FileName = "bsharp.toml", LockName = "bsharp.lock";
    private static readonly Regex s_name = new(@"^[A-Za-z_][A-Za-z0-9_-]*(\.[A-Za-z_][A-Za-z0-9_-]*)*$", RegexOptions.CultureInvariant);

    public required string Path { get; init; }
    public string Dir => System.IO.Path.GetDirectoryName(Path)!;
    public required TomlTable Root { get; init; }
    /// <summary>Empty when the file only declares a workspace.</summary>
    public string Name { get; private set; } = "";
    public SemVersion Version { get; private set; }
    public string? Description { get; private set; }
    public string? Toolchain { get; private set; }
    /// <summary>Services this package says it needs.</summary>
    public IReadOnlyList<string> Services { get; private set; } = [];
    public IReadOnlyList<Dependency> Dependencies { get; private set; } = [];
    public IReadOnlyList<Dependency> TestDependencies { get; private set; } = [];
    public IReadOnlyList<string>? Members { get; private set; }
    public IReadOnlyDictionary<string, IReadOnlyList<string>> Grants { get; private set; } = new Dictionary<string, IReadOnlyList<string>>();
    public IReadOnlyDictionary<string, string> Lint { get; private set; } = new Dictionary<string, string>();

    public static Manifest Load(string path)
    {
        path = System.IO.Path.GetFullPath(path);
        return From(Toml.Load(path), path);
    }

    public static Manifest From(TomlTable root, string path)
    {
        var m = new Manifest { Path = path, Root = root };
        CliError Bad(string text) => new($"{path}: {text}");
        void Keys(TomlTable t, string where, params string[] known)
        {
            foreach (var k in t.Keys)
                if (!known.Contains(k)) throw new CliError($"{path}:{t.Lines.GetValueOrDefault(k, 1)}: unknown key `{k}`{where}; expected one of: {string.Join(", ", known)}");
        }
        try
        {
            Keys(root, "", "package", "dependencies", "test-dependencies", "workspace", "grants", "lint");
            if (!root.ContainsKey("package") && !root.ContainsKey("workspace")) throw Bad("needs a [package] or a [workspace] table");
            if (root.ContainsKey("package"))
            {
                var p = root.Table("package");
                Keys(p, " in [package]", "name", "version", "description", "license", "repository", "toolchain", "services");
                m.Name = p.Text("name") ?? throw Bad("[package] needs a `name`");
                CheckName(m.Name);
                m.Version = SemVersion.Parse(p.Text("version") ?? "0.0.0");
                m.Description = p.Text("description");
                m.Toolchain = p.Text("toolchain");
                m.Services = p.Texts("services") ?? [];
            }
            m.Dependencies = Deps(root.Table("dependencies"));
            m.TestDependencies = Deps(root.Table("test-dependencies"));
            if (m.Dependencies.Select(d => d.Name).Intersect(m.TestDependencies.Select(d => d.Name)).FirstOrDefault() is { } twice)
                throw Bad($"`{twice}` is in both [dependencies] and [test-dependencies]");
            if (root.ContainsKey("workspace"))
            {
                var w = root.Table("workspace");
                Keys(w, " in [workspace]", "members", "toolchain");
                m.Members = w.Texts("members") ?? throw Bad("[workspace] needs `members`");
                m.Toolchain = w.Text("toolchain") ?? m.Toolchain;
            }
            if (m.Toolchain != null) SemVersion.Parse(m.Toolchain);
            var g = root.Table("grants");
            m.Grants = g.Keys.ToDictionary(k => k, k => (IReadOnlyList<string>)g.Texts(k)!);
            var l = root.Table("lint");
            m.Lint = l.Keys.ToDictionary(k => k, k => l.Text(k)!);
        }
        catch (CliError e) when (!e.Message.StartsWith(path)) { throw Bad(e.Message); }
        return m;
    }

    public static void CheckName(string name)
    {
        if (name.Length > 128 || !s_name.IsMatch(name)) throw new CliError($"`{name}` is not a package name: use letters, digits, `_` and `-`, starting with a letter");
    }

    private static List<Dependency> Deps(TomlTable t) => [.. t.Select(kv => ParseDependency(kv.Key, kv.Value))];

    public static Dependency ParseDependency(string name, object value)
    {
        CheckName(name);
        if (value is string s) return new(name, ParseGit(s) ?? throw new CliError($"`{name}`: `{s}` is not a source; write \"github:owner/repo@1.2.3\" or a table with `path` or `git`"), null);
        if (value is not TomlTable t) throw new CliError($"`{name}` must be a string or a table");
        foreach (var k in t.Keys)
            if (k is not ("path" or "git" or "version" or "tag" or "branch" or "rev" or "folder" or "services")) throw new CliError($"`{name}`: unknown key `{k}`");
        var services = t.Texts("services");
        var refs = new[] { "version", "tag", "branch", "rev" }.Where(t.ContainsKey).ToList();
        if (t.Text("git") is { } url)
        {
            if (t.ContainsKey("path")) throw new CliError($"`{name}` has both `path` and `git`; use `folder` for a folder inside the repository");
            if (refs.Count != 1) throw new CliError($"`{name}` needs exactly one of `version`, `tag`, `branch` or `rev`");
            return new(name, MakeGit(url, refs[0], t.Text(refs[0])!, t.Text("folder") ?? ""), services);
        }
        if (t.Text("path") is not { } path) throw new CliError($"`{name}` needs a `path` or a `git` address");
        if (refs.Count > 0 || t.ContainsKey("folder")) throw new CliError($"`{name}`: a `path` dependency takes only `services`");
        return new(name, new PathSource(path), services);
    }

    /// <summary>Reads `github:owner/repo[/folder]@ref` and `https://…@ref`. Null when the text is neither.</summary>
    public static GitSource? ParseGit(string s)
    {
        int at = s.LastIndexOf('@');
        if (at <= 0 || at < s.LastIndexOf('/')) return null;
        string where = s[..at], r = s[(at + 1)..], folder = "";
        if (where.StartsWith("github:"))
        {
            var parts = where[7..].Split('/');
            if (parts.Length < 2 || parts.Any(p => p.Length == 0)) return null;
            where = $"https://github.com/{parts[0]}/{parts[1]}";
            folder = string.Join('/', parts[2..]);
        }
        else if (!where.Contains("://")) return null;
        var kind = SemVersion.TryParse(r) != null ? "version" : Regex.IsMatch(r, "^([0-9a-f]{40}|[0-9a-f]{64})$") ? "rev" : "tag";
        return MakeGit(where, kind, r, folder);
    }

    public static GitSource MakeGit(string url, string kind, string value, string folder)
    {
        if (!Regex.IsMatch(url, @"^(https|ssh|file)://[^\s\x00-\x1f]+$")) throw new CliError($"`{url}` is not a repository address; use https://, ssh:// or file://");
        if (Regex.IsMatch(url, @"^https://[^/]*@")) throw new CliError("do not write credentials in a repository address; configure a Git credential helper");
        if (kind == "version") value = SemVersion.Parse(value).ToString();
        else if (kind == "rev" ? !Regex.IsMatch(value, "^([0-9a-f]{40}|[0-9a-f]{64})$") : !Regex.IsMatch(value, @"^[A-Za-z0-9_][A-Za-z0-9_./+-]*$") || value.Contains(".."))
            throw new CliError($"`{value}` is not a valid {kind}{(kind == "rev" ? "; write the full commit id" : "")}");
        folder = folder.Replace('\\', '/').Trim('/');
        if (folder.Split('/').Any(p => p is ".." or ".")) throw new CliError($"`{folder}` must be a folder inside the repository");
        return new(url.TrimEnd('/') is var u && u.EndsWith(".git") ? u[..^4] : u, $"{kind} {value}", folder);
    }

    /// <summary>The manifest that governs a folder: the nearest `bsharp.toml` going up.</summary>
    public static Manifest? Find(string dir)
    {
        for (var d = new DirectoryInfo(System.IO.Path.GetFullPath(dir)); d != null; d = d.Parent)
            if (File.Exists(System.IO.Path.Combine(d.FullName, FileName))) return Load(System.IO.Path.Combine(d.FullName, FileName));
        return null;
    }
}
