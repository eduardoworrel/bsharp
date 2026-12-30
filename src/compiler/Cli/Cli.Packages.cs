using System.Text.Json.Nodes;

namespace BSharp;

public static partial class Cli
{
    private const string PkgHelp = """
          add SOURCE        add a dependency: github:owner/repo[/folder][@VERSION], https://…[@VERSION] or a folder
          remove NAME       remove a dependency
          update [NAME]     move to the newest compatible versions and rewrite bsharp.lock
          lock              write bsharp.lock without changing versions
          fetch             download everything bsharp.lock names
          list              show the dependency tree
          why NAME          show which packages bring NAME in
          search [WORDS]    look for B# packages on GitHub

          --test            with `add` or `remove`: a dependency used only by tests
          --folder PATH     with `add`: folder of the package inside the repository
          --tag, --branch, --rev VALUE
                            with `add`: a fixed point instead of a version
          --services A,B    with `add`: services the package may use
          --latest          with `update`: also accept incompatible versions
          --dry-run         show what would change
          -p, --package     package of the workspace to change
          --offline, --locked
        """;

    private static int Pkg(string[] args)
    {
        var a = new Arguments(args, ["--test", "--dry-run", "--offline", "--locked", "--latest"], ["--tag", "--branch", "--rev", "--folder", "--services", "-p|--package"]);
        if (a.Positional.Count == 0) return Help("pkg");
        var what = a.Positional[0];
        var names = a.Positional[1..];
        string One() => names is [var n] ? n : throw new CliError($"usage: bsharp pkg {what} NAME");
        if (what == "search") return Search(names);

        var nearest = Manifest.Find(Environment.CurrentDirectory) ?? throw new CliError($"there is no {Manifest.FileName} here or above");
        var (root, members) = Projects.Workspace(nearest);
        var options = new PackageOptions(a.Has("--offline"), a.Has("--locked"), Write: !a.Has("--dry-run"));
        switch (what)
        {
            case "add": return Add(a, One(), Chosen(), root, options);
            case "remove": return Remove(a, One(), Chosen(), options);
            case "update": return Update(a, names.Count == 0 ? null : One(), root, members, options);
            case "lock" or "fetch":
                var p = new Resolver(root, what == "fetch" ? options with { Locked = true } : options).Resolve(members);
                var all = p.Members.SelectMany(m => m.Closure(true)).Where(u => u.Fetched).Distinct().Count();
                Console.WriteLine($"{all} package{(all == 1 ? "" : "s")} {(what == "lock" ? "locked" : "ready")}");
                return 0;
            case "list": return Tree(new Resolver(root, options).Resolve(members));
            case "why": return Why(new Resolver(root, options).Resolve(members), One());
            default: throw new CliError($"unknown command `pkg {what}`{Suggest(what, ["add", "remove", "update", "lock", "fetch", "list", "why", "search"])}");
        }

        Manifest Chosen()
        {
            if (a.Get("--package") is { } n) return members.Find(m => m.Name == n) ?? throw new CliError($"the workspace has no package `{n}`");
            return nearest.Name != "" ? nearest : throw new CliError("this folder is a workspace; choose a package with -p");
        }
    }

    /// <summary>Runs `change` on the manifest and puts the old text back if the result does not resolve.</summary>
    private static Project Rewrite(Manifest m, string text, PackageOptions o)
    {
        var old = File.ReadAllText(m.Path);
        var lockPath = Path.Combine(Projects.Workspace(m).Root.Dir, Manifest.LockName);
        var oldLock = File.Exists(lockPath) ? File.ReadAllText(lockPath) : null;
        bool done = false;
        try
        {
            File.WriteAllText(m.Path, text);
            var (root, members) = Projects.Workspace(Manifest.Load(m.Path));
            var p = new Resolver(root, o).Resolve(members);
            done = o.Write;
            return p;
        }
        finally
        {
            if (!done)
            {
                File.WriteAllText(m.Path, old);
                if (oldLock != null) File.WriteAllText(lockPath, oldLock); else File.Delete(lockPath);
            }
        }
    }

    private static int Add(Arguments a, string source, Manifest m, Manifest root, PackageOptions o)
    {
        if (o.Locked) throw new CliError("`pkg add` changes bsharp.lock, so it cannot run with --locked");
        string value, name, shown;
        var services = a.Get("--services")?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var grant = services is null ? "" : $", services = [{string.Join(", ", services.Select(Toml.Quote))}]";
        var fixedAt = new[] { "tag", "branch", "rev" }.Where(k => a.Has("--" + k)).ToList();
        if (fixedAt.Count > 1) throw new CliError("choose one of --tag, --branch and --rev");
        bool local = !source.StartsWith("github:") && !source.Contains("://");
        if (local)
        {
            var f = Path.GetFullPath(Path.Combine(source, Manifest.FileName));
            if (!File.Exists(f)) throw new CliError($"there is no {Manifest.FileName} in {source}; to use a repository, write github:owner/repo or its https:// address");
            if (fixedAt.Count > 0 || a.Has("--folder")) throw new CliError("--tag, --branch, --rev and --folder are for repositories");
            name = Manifest.Load(f).Name;
            var path = Path.GetRelativePath(m.Dir, Path.GetDirectoryName(f)!).Replace('\\', '/');
            value = $"{{ path = {Toml.Quote(path)}{grant} }}";
            shown = path;
        }
        else
        {
            var g = Manifest.ParseGit(source) ?? Manifest.ParseGit(source + "@branch-placeholder") ?? throw new CliError($"`{source}` is not a source");
            bool open = Manifest.ParseGit(source) is null;
            if (fixedAt is [var kind])
            {
                if (!open) throw new CliError($"`{source}` already names a version; remove it or --{kind}");
                g = Manifest.MakeGit(g.Url, kind, a.Get("--" + kind)!, g.Folder);
            }
            else if (open)
            {
                if (o.Offline) throw new CliError("write the version when using --offline, for example @1.2.3");
                var newest = PackageCache.Versions(g.Url).Where(v => v.Pre == "").Cast<SemVersion?>().FirstOrDefault()
                    ?? throw new CliError($"{g.Url} has no released version (a tag such as v1.0.0); choose a --branch or a --rev", 1);
                g = Manifest.MakeGit(g.Url, "version", newest.ToString()!, g.Folder);
            }
            if (a.Get("--folder") is { } folder) g = Manifest.MakeGit(g.Url, g.Ref.Split(' ')[0], g.Ref.Split(' ', 2)[1], folder);
            var dir = PackageCache.Checkout(g.Url, PackageCache.Find(g, o.Offline), o.Offline);
            var f = Path.Combine(dir, g.Folder, Manifest.FileName);
            if (!File.Exists(f)) throw new CliError($"{g.Url} has no {Manifest.FileName}{(g.Folder == "" ? "; choose the package with --folder" : " in " + g.Folder)}", 1);
            name = Manifest.Load(f).Name;
            if (name == "") throw new CliError($"{g.Url} is a workspace; choose the package with --folder", 1);
            var at = g.Ref.Split(' ', 2);
            value = $"{{ git = {Toml.Quote(g.Url)}, {at[0]} = {Toml.Quote(at[1])}{(g.Folder == "" ? "" : $", folder = {Toml.Quote(g.Folder)}")}{grant} }}";
            shown = $"{g.Url} {g.Ref}";
        }
        if (name == m.Name) throw new CliError($"`{name}` cannot depend on itself");
        var (table, other) = a.Has("--test") ? ("test-dependencies", "dependencies") : ("dependencies", "test-dependencies");
        var text = Toml.Edit(Toml.Edit(File.ReadAllText(m.Path), other, name, null), table, name, value);
        var project = Rewrite(m, text, o);
        Console.WriteLine($"{(o.Write ? "added" : "would add")} `{name}` ({shown}) to {Projects.Display(m.Path)}");

        // Say now what the compiler would refuse later.
        var unit = project.Members.First(u => u.Manifest.Path == m.Path);
        foreach (var d in unit.Closure(true).Where(d => d.Fetched))
        {
            var missing = d.Manifest.Services.Except(project.Allowed(unit, d) ?? [.. d.Manifest.Services]).ToList();
            if (missing.Count > 0)
                Console.WriteLine($"`{d.Name}` says it needs {string.Join(", ", missing)}. If you trust it, {(unit.Manifest.Dependencies.Concat(unit.Manifest.TestDependencies).Any(x => x.Name == d.Name) ? $"add services = [{string.Join(", ", missing.Select(Toml.Quote))}] to its entry" : $"add {d.Name} = [{string.Join(", ", missing.Select(Toml.Quote))}] to [grants] in {Projects.Display(root.Path)}")}.");
        }
        return 0;
    }

    private static int Remove(Arguments a, string name, Manifest m, PackageOptions o)
    {
        var old = File.ReadAllText(m.Path);
        var text = old;
        if (!a.Has("--test")) text = Toml.Edit(text, "dependencies", name, null);
        text = Toml.Edit(text, "test-dependencies", name, null);
        if (text == old) throw new CliError($"{Projects.Display(m.Path)} has no dependency `{name}`");
        if (m.Grants.ContainsKey(name)) text = Toml.Edit(text, "grants", name, null);
        Rewrite(m, text, o);
        Console.WriteLine($"{(o.Write ? "removed" : "would remove")} `{name}` from {Projects.Display(m.Path)}");
        return 0;
    }

    private static int Update(Arguments a, string? name, Manifest root, List<Manifest> members, PackageOptions o)
    {
        if (o.Offline || o.Locked) throw new CliError("`pkg update` needs the network and changes bsharp.lock");
        if (name != null && !Resolver.ReadLock(Path.Combine(root.Dir, Manifest.LockName)).Exists(e => e.Name == name) && !members.Exists(m => m.Dependencies.Concat(m.TestDependencies).Any(d => d.Name == name)))
            throw new CliError($"no package depends on `{name}`");
        int changes = 0;
        var before = members.ToDictionary(m => m.Path, m => File.ReadAllText(m.Path));
        var lockPath = Path.Combine(root.Dir, Manifest.LockName);
        var oldLock = Resolver.ReadLock(lockPath);
        bool done = false;
        try
        {
            foreach (var m in members)
                foreach (var (table, deps) in new[] { ("dependencies", m.Dependencies), ("test-dependencies", m.TestDependencies) })
                    foreach (var d in deps)
                    {
                        if (name != null && d.Name != name || d.Source is not GitSource { Version: { } now } g) continue;
                        var next = PackageCache.Versions(g.Url).Where(v => v.CompareTo(now) > 0 && (v.Pre == "" || now.Pre != "") && (a.Has("--latest") || v.CompatibleWith(now))).Cast<SemVersion?>().FirstOrDefault();
                        if (next is null) continue;
                        // Only the number changes, so the rest of the entry stays as the author wrote it.
                        var text = File.ReadAllText(m.Path);
                        var line = text.Split('\n').FirstOrDefault(l => l.Split('=')[0].Trim().Trim('"') == d.Name && l.Contains(now.ToString()))
                            ?? throw new CliError($"{m.Path}: cannot find the version of `{d.Name}` on its line");
                        File.WriteAllText(m.Path, text.Replace(line, line.Replace($"\"{now}\"", $"\"{next}\"").Replace($"\"v{now}\"", $"\"{next}\"").Replace($"@{now}\"", $"@{next}\"").Replace($"@v{now}\"", $"@{next}\"")));
                        Console.WriteLine($"{d.Name}: {now} -> {next}");
                        changes++;
                    }
            new Resolver(root, o with { Update = oldLock.Count == 0 ? null : name != null && oldLock.Exists(e => e.Name == name) ? name : name is null ? "*" : null }).Resolve([.. members.Select(m => Manifest.Load(m.Path))]);
            done = o.Write;
        }
        finally { if (!done) foreach (var (f, text) in before) File.WriteAllText(f, text); }
        foreach (var e in Resolver.ReadLock(lockPath))
            if (oldLock.Find(x => x.Name == e.Name) is { } was && was.Ref == e.Ref && was.Rev != e.Rev) { Console.WriteLine($"{e.Name}: {e.Ref} moved from {was.Rev[..12]} to {e.Rev[..12]}"); changes++; }
        if (changes == 0) Console.WriteLine("everything is up to date");
        return 0;
    }

    private static string Describe(Unit u, Project p) => u.Fetched
        ? $"{u.Name} {(Resolver.ReadLock(p.LockPath).Find(e => e.Name == u.Name) is { } e ? e.Ref.StartsWith("version ") ? e.Ref[8..] : $"{e.Ref} ({e.Rev[..12]})" : "")}"
        : $"{u.Name} {u.Manifest.Version} ({Projects.Display(u.Dir)})";

    private static int Tree(Project p)
    {
        var shown = new HashSet<Unit>();
        void Show(Unit u, string indent, string note)
        {
            bool again = !shown.Add(u) && u.References.Count > 0;
            Console.WriteLine($"{indent}{Describe(u, p)}{note}{(again ? " (shown above)" : "")}");
            if (again) return;
            foreach (var d in u.References) Show(d, indent + "  ", "");
            foreach (var d in u.TestReferences) Show(d, indent + "  ", " [tests]");
        }
        foreach (var m in p.Members) Show(m, "", "");
        return 0;
    }

    private static int Why(Project p, string name)
    {
        bool found = false;
        void Follow(Unit u, List<string> path)
        {
            path = [.. path, u.Name];
            if (u.Name == name && path.Count > 1) { Console.WriteLine(string.Join(" -> ", path)); found = true; return; }
            foreach (var d in u.References.Concat(u.TestReferences)) if (!path.Contains(d.Name)) Follow(d, path);
        }
        foreach (var m in p.Members) Follow(m, []);
        return found ? 0 : throw new CliError($"nothing depends on `{name}`", 1);
    }

    private static int Search(List<string> words)
    {
        var q = Uri.EscapeDataString(string.Join(' ', [.. words, "topic:bsharp-package"]));
        var found = Http.Json($"{Http.Api}/search/repositories?q={q}&per_page=30");
        var items = found["items"]?.AsArray() ?? [];
        foreach (var i in items) Console.WriteLine($"github:{(string?)i!["full_name"]}  {(string?)i["description"]}");
        if (items.Count == 0) Console.WriteLine("no package found; authors list theirs by adding the topic `bsharp-package` to the GitHub repository");
        return 0;
    }
}
