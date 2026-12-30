using System.Security.Cryptography;
using System.Text;

namespace BSharp;

/// <summary>Offline: never use the network. Locked: fail instead of changing the lock file. Update: names to resolve again ("*" is all).</summary>
public sealed record PackageOptions(bool Offline = false, bool Locked = false, string? Update = null, bool Write = true);

public sealed record LockEntry(string Name, string Url, string Folder, string Ref, string Rev, string Checksum);

/// <summary>
/// Chooses one commit for each package. Every manifest states the oldest version it accepts and the newest of
/// those statements wins, so the result depends only on the manifests: a new release never changes a build by itself.
/// </summary>
public sealed class Resolver(Manifest root, PackageOptions options)
{
    private readonly record struct Id(string Url, string Folder) { public override string ToString() => Folder == "" ? Url : $"{Url} ({Folder})"; }
    private sealed record Want(GitSource Source, string By, bool Root);

    private readonly string _lockPath = Path.Combine(root.Dir, Manifest.LockName);
    private Dictionary<Id, LockEntry> _locked = [];
    private readonly Dictionary<Id, LockEntry> _used = [];

    public static List<LockEntry> ReadLock(string path)
    {
        if (!File.Exists(path)) return [];
        var t = Toml.Load(path);
        if (t.GetValueOrDefault("version") is not 1L) throw new CliError($"{path}: written by another version of bsharp; run `bsharp pkg lock`");
        string Need(TomlTable p, string k) => p.Text(k) ?? throw new CliError($"{path}: an entry has no `{k}`");
        return [.. t.Tables("package").Select(p =>
        {
            var e = new LockEntry(Need(p, "name"), Need(p, "git"), p.Text("folder") ?? "", Need(p, "ref"), Need(p, "rev"), Need(p, "checksum"));
            // The same checks as in a manifest: these values become arguments of git.
            var r = e.Ref.Split(' ', 2);
            if (r.Length != 2) throw new CliError($"{path}: `{e.Ref}` is not a valid ref");
            Manifest.MakeGit(e.Url, r[0], r[1], e.Folder);
            Manifest.MakeGit(e.Url, "rev", e.Rev, "");
            return e;
        })];
    }

    private static string WriteLock(IEnumerable<LockEntry> entries)
    {
        var sb = new StringBuilder("# Written by bsharp. Commit this file; do not edit it.\nversion = 1\n");
        foreach (var e in entries.OrderBy(e => e.Name, StringComparer.Ordinal))
        {
            sb.Append($"\n[[package]]\nname = {Toml.Quote(e.Name)}\ngit = {Toml.Quote(e.Url)}\n");
            if (e.Folder != "") sb.Append($"folder = {Toml.Quote(e.Folder)}\n");
            sb.Append($"ref = {Toml.Quote(e.Ref)}\nrev = {Toml.Quote(e.Rev)}\nchecksum = {Toml.Quote(e.Checksum)}\n");
        }
        return sb.ToString();
    }

    public Project Resolve(List<Manifest> members)
    {
        var old = ReadLock(_lockPath);
        _locked = old.Where(e => options.Update is null || options.Update != "*" && options.Update != e.Name).ToDictionary(e => new Id(e.Url, e.Folder));
        if (options.Update is { } name && name != "*" && !old.Exists(e => e.Name == name)) throw new CliError($"`{name}` is not in {_lockPath}");

        // Choices only grow, so this ends. Each round reads the manifests of the commits chosen so far.
        var chosen = new Dictionary<Id, GitSource>();
        while (true)
        {
            var wants = new Dictionary<Id, List<Want>>();
            Walk(members, chosen, wants);
            var next = wants.ToDictionary(w => w.Key, w => Choose(w.Key, w.Value));
            bool same = next.All(n => chosen.TryGetValue(n.Key, out var c) && c == n.Value);
            foreach (var (k, v) in next) chosen[k] = v;
            if (same) break;
        }

        var project = Build(members, chosen);
        var text = WriteLock(_used.Values);
        bool exists = File.Exists(_lockPath);
        if (options.Write && (exists ? File.ReadAllText(_lockPath).Replace("\r\n", "\n") != text : _used.Count > 0))
        {
            if (options.Locked)
            {
                // Entries that are only left over do not change the build.
                if (_used.Values.Any(u => !old.Contains(u))) throw new CliError($"{_lockPath} is out of date; run `bsharp pkg lock`");
            }
            else File.WriteAllText(_lockPath, text);
        }
        return project;
    }

    private void Walk(List<Manifest> members, Dictionary<Id, GitSource> chosen, Dictionary<Id, List<Want>> wants)
    {
        var seen = new HashSet<string>();
        void Visit(Manifest m, GitSource? from, bool tests)
        {
            if (!seen.Add(m.Path)) return;
            foreach (var d in tests ? m.Dependencies.Concat(m.TestDependencies) : m.Dependencies)
            {
                if (Locate(m, from, d) is GitSource g)
                {
                    var id = new Id(g.Url, g.Folder);
                    if (!wants.TryGetValue(id, out var l)) wants[id] = l = [];
                    l.Add(new(g, m.Name, from is null));
                    var pick = chosen.GetValueOrDefault(id, g);
                    if (!chosen.ContainsKey(id)) chosen[id] = pick;
                    Visit(Load(d.Name, pick), pick, false);
                }
                else Visit(LocalManifest(m, d), null, false);
            }
        }
        foreach (var m in members) Visit(m, null, true);
    }

    /// <summary>Turns a dependency into a repository address, or keeps it local. Inside a repository, `path` means another folder of it.</summary>
    private static Source Locate(Manifest m, GitSource? from, Dependency d)
    {
        if (d.Source is GitSource g)
        {
            if (from != null && g.Url.StartsWith("file://") && !from.Url.StartsWith("file://")) throw new CliError($"package `{m.Name}` depends on a repository on its author's machine ({g.Url})");
            return g;
        }
        var path = ((PathSource)d.Source).Path;
        if (from is null) return d.Source;
        var parts = new Stack<string>(from.Folder == "" ? [] : from.Folder.Split('/'));
        foreach (var p in path.Replace('\\', '/').Split('/'))
        {
            if (p is "" or ".") continue;
            if (p != "..") parts.Push(p);
            else if (!parts.TryPop(out _)) throw new CliError($"package `{m.Name}` depends on `{path}`, outside its repository");
        }
        return new GitSource(from.Url, from.Ref, string.Join('/', parts.Reverse()));
    }

    private static Manifest LocalManifest(Manifest m, Dependency d)
    {
        var f = Path.GetFullPath(Path.Combine(m.Dir, ((PathSource)d.Source).Path, Manifest.FileName));
        if (!File.Exists(f)) throw new CliError($"{m.Path}: `{d.Name}`: there is no package at {Path.GetDirectoryName(f)}");
        return Named(Manifest.Load(f), d.Name);
    }

    private static Manifest Named(Manifest m, string name) => m.Name == name ? m
        : throw new CliError(m.Name == "" ? $"{m.Path} is a workspace, not a package; name the folder of the package" : $"dependency `{name}` is a package called `{m.Name}`; use that name");

    private GitSource Choose(Id id, List<Want> wants)
    {
        var exact = wants.Where(w => w.Source.Version is null).ToList();
        if (exact.Count > 0)
        {
            // The project itself may fix a commit against what its dependencies ask for.
            var pick = exact.Find(w => w.Root) ?? exact[0];
            var other = wants.Find(w => w.Source.Ref != pick.Source.Ref && (w.Root || !pick.Root));
            return other is null ? pick.Source : throw Conflict(id, pick, other);
        }
        var max = wants.MaxBy(w => w.Source.Version!.Value)!;
        var bad = wants.Find(w => !w.Source.Version!.Value.CompatibleWith(max.Source.Version!.Value));
        return bad is null ? max.Source : throw Conflict(id, max, bad);
    }

    private static CliError Conflict(Id id, Want a, Want b) => new($"{id}: `{a.By}` asks for {a.Source.Ref} and `{b.By}` asks for {b.Source.Ref}, which cannot be used together");

    private Manifest Load(string name, GitSource s)
    {
        var id = new Id(s.Url, s.Folder);
        var known = _locked.GetValueOrDefault(id);
        if (_used.TryGetValue(id, out var u) && u.Ref == s.Ref) known = u;
        var rev = known?.Ref == s.Ref ? known.Rev : null;
        // Folders of one repository at one version are always the same commit.
        rev ??= _used.Values.FirstOrDefault(e => e.Url == s.Url && e.Ref == s.Ref)?.Rev;
        if (rev is null)
        {
            if (options.Locked) throw new CliError($"`{name}` ({s.Ref}) is not in {_lockPath}; run `bsharp pkg lock`");
            rev = PackageCache.Find(s, options.Offline);
        }
        var dir = PackageCache.Checkout(s.Url, rev, options.Offline);
        var full = s.Folder == "" ? dir : Path.Combine(dir, s.Folder);
        if (!File.Exists(Path.Combine(full, Manifest.FileName))) throw new CliError($"`{name}`: {id} has no {Manifest.FileName} at {s.Ref}");
        var m = Named(Manifest.Load(Path.Combine(full, Manifest.FileName)), name);
        if (!_used.TryGetValue(id, out var done) || done.Rev != rev || done.Ref != s.Ref)
        {
            var sum = PackageCache.Checksum(full);
            if (known?.Ref == s.Ref && known.Rev == rev && known.Checksum != sum)
                throw new CliError($"the contents of `{name}` do not match {_lockPath}; expected {known.Checksum}, found {sum}. Delete {dir} and try again", 1);
            _used[id] = new(m.Name, s.Url, s.Folder, s.Ref, rev, sum);
        }
        return m;
    }

    private Project Build(List<Manifest> members, Dictionary<Id, GitSource> chosen)
    {
        var units = new Dictionary<string, Unit>();
        var reached = new HashSet<Id>();
        var open = new List<string>();
        Unit Get(Manifest m, GitSource? from, string checksum, bool tests)
        {
            if (open.Contains(m.Path)) throw new CliError($"packages depend on each other in a circle: {string.Join(" -> ", open.SkipWhile(p => p != m.Path).Append(m.Path).Select(p => Path.GetFileName(Path.GetDirectoryName(p))))}");
            if (!units.TryGetValue(m.Path, out var u))
            {
                if (units.Values.FirstOrDefault(x => x.Name == m.Name) is { } twin) throw new CliError($"two different packages are called `{m.Name}`: {twin.Dir} and {m.Dir}");
                units[m.Path] = u = new Unit(m, from != null) { Checksum = checksum };
                open.Add(m.Path);
                foreach (var d in m.Dependencies) u.References.Add(Resolve(m, from, d));
                open.RemoveAt(open.Count - 1);
            }
            // Dependencies of tests may point back to the package, so they do not count as circles.
            if (tests && u.TestReferences.Count == 0)
            {
                var held = open.ToList();
                open.Clear();
                foreach (var d in m.TestDependencies) u.TestReferences.Add(Resolve(m, from, d));
                open.AddRange(held);
            }
            return u;
        }
        Unit Resolve(Manifest m, GitSource? from, Dependency d)
        {
            if (Locate(m, from, d) is not GitSource g) return Get(LocalManifest(m, d), null, "", false);
            var id = new Id(g.Url, g.Folder);
            reached.Add(id);
            var x = Load(d.Name, chosen[id]);
            return Get(x, chosen[id], _used[id].Checksum, false);
        }
        var list = members.Select(m => Get(m, null, "", true)).ToList();
        foreach (var gone in _used.Keys.Where(k => !reached.Contains(k)).ToList()) _used.Remove(gone);
        return new Project(root, list);
    }
}

/// <summary>Repositories and package folders kept on this machine.</summary>
public static class PackageCache
{
    public static string Root { get; } = Environment.GetEnvironmentVariable("BSHARP_CACHE") is { Length: > 0 } c ? Path.GetFullPath(c)
        : OperatingSystem.IsWindows() ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "bsharp", "cache")
        : Path.Combine(Environment.GetEnvironmentVariable("XDG_CACHE_HOME") is { Length: > 0 } x ? x : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cache"), "bsharp");

    private static string Key(string url) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(url)))[..16];
    private static string Repo(string url) => Path.Combine(Root, "git", Key(url));

    /// <summary>The commit a version, tag or branch names now.</summary>
    public static string Find(GitSource s, bool offline)
    {
        var parts = s.Ref.Split(' ', 2);
        if (parts[0] == "rev") return parts[1];
        if (offline) throw new CliError($"{s.Url} {s.Ref} is not in the lock file and --offline forbids asking the repository");
        string[] names = parts[0] switch { "branch" => ["refs/heads/" + parts[1]], "tag" => ["refs/tags/" + parts[1]], _ => ["refs/tags/v" + parts[1], "refs/tags/" + parts[1]] };
        var refs = Refs(s.Url);
        foreach (var n in names)
            // `^{}` is the commit behind an annotated tag.
            if (refs.TryGetValue(n + "^{}", out var rev) || refs.TryGetValue(n, out rev)) return rev;
        throw new CliError($"{s.Url} has no {s.Ref}", 1);
    }

    private static readonly Dictionary<string, Dictionary<string, string>> s_refs = [];
    public static Dictionary<string, string> Refs(string url)
    {
        if (s_refs.TryGetValue(url, out var known)) return known;
        var r = new Dictionary<string, string>();
        foreach (var line in Git(null, "ls-remote", "--heads", "--tags", "--", url).Split('\n'))
            if (line.Split('\t') is [var rev, var name]) r[name.Trim()] = rev;
        return s_refs[url] = r;
    }

    /// <summary>Released versions of a repository, newest first.</summary>
    public static List<SemVersion> Versions(string url) => [.. Refs(url).Keys.Where(k => k.StartsWith("refs/tags/") && !k.EndsWith("^{}")).Select(k => SemVersion.TryParse(k[10..])).OfType<SemVersion>().Distinct().OrderDescending()];

    /// <summary>Folder with the files of a commit.</summary>
    public static string Checkout(string url, string rev, bool offline)
    {
        var dir = Path.Combine(Root, "src", $"{Key(url)}-{rev[..Math.Min(rev.Length, 40)]}");
        if (Directory.Exists(dir)) return dir;
        var repo = Repo(url);
        if (!Directory.Exists(repo))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(repo)!);
            var fresh = repo + "." + Guid.NewGuid().ToString("N")[..8];
            Git(null, "init", "-q", "--bare", rev.Length == 64 ? "--object-format=sha256" : "--object-format=sha1", fresh);
            Settle(fresh, repo);
        }
        if (!Has(repo, rev))
        {
            if (offline) throw new CliError($"{url} at {rev} is not on this machine and --offline forbids downloading it", 1);
            Console.Error.WriteLine($"fetching {url} {rev[..12]}");
            try { Git(repo, "fetch", "-q", "--depth", "1", "--no-tags", "--", url, rev); }
            // Some servers only give commits that a branch or a tag points to.
            catch (CliError) { Git(repo, "fetch", "-q", "--tags", "--", url, "+refs/heads/*:refs/heads/*"); }
            if (!Has(repo, rev)) throw new CliError($"{url} has no commit {rev}", 1);
        }
        var temp = dir + "." + Guid.NewGuid().ToString("N")[..8];
        Directory.CreateDirectory(temp);
        var index = Path.Combine(temp, ".index");
        GitWith(repo, new() { ["GIT_INDEX_FILE"] = index, ["GIT_LFS_SKIP_SMUDGE"] = "1" }, "-c", "core.symlinks=false", "-c", "core.autocrlf=false", "--work-tree=" + temp, "checkout", "-q", "-f", rev, "--", ".");
        File.Delete(index);
        Settle(temp, dir);
        return dir;
    }

    private static bool Has(string repo, string rev) { try { Git(repo, "cat-file", "-e", rev + "^{commit}"); return true; } catch (CliError) { return false; } }

    // Another bsharp may have finished the same folder first.
    private static void Settle(string from, string to)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(to)!);
        try { Directory.Move(from, to); }
        catch (IOException) when (Directory.Exists(to)) { Directory.Delete(from, true); }
    }

    /// <summary>Digest of the names and contents of a package's files.</summary>
    public static string Checksum(string dir)
    {
        using var h = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(dir, f).Replace('\\', '/')).Order(StringComparer.Ordinal))
        {
            h.AppendData(Encoding.UTF8.GetBytes(f + "\0"));
            h.AppendData(SHA256.HashData(File.ReadAllBytes(Path.Combine(dir, f))));
        }
        return "sha256:" + Convert.ToHexStringLower(h.GetHashAndReset());
    }

    private static string Git(string? repo, params string[] args) => GitWith(repo, [], args);
    private static string GitWith(string? repo, Dictionary<string, string> env, params string[] args)
    {
        env["GIT_TERMINAL_PROMPT"] = "0";
        var (code, output, error) = Processes.Capture("git", repo is null ? args : ["--git-dir=" + repo, .. args], env);
        return code == 0 ? output : throw new CliError($"git {args.First(a => !a.StartsWith('-') && !a.Contains('='))} failed: {error.Trim()}", 1);
    }
}
