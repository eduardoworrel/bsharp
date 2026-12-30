using System.Text.Json.Nodes;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace BSharp;

public static partial class Cli
{
    private const string RewriteHelp = """
        Three things can be asked for:

          --to VERSION [FILES]     move the project to a version of B#: applies every migration in between and changes `toolchain`
          --pass NAME [FILES]      one built-in rewrite; `--list` shows them
          RULES.toml [FILES]       your own rules

          --from VERSION           with --to, the version the code was written for (default: `toolchain` in bsharp.toml)
          --apply                  write the changes; without it, they are only shown
          --allow-dirty            apply even when Git has changes that were not committed
          --list                   list the built-in rewrites and the migrations
          --json                   one JSON object per file and per note
          -p, --package NAME       choose one package of a workspace

        A file of rules:

          [[rename]]                              # by meaning: other things called ReadAll stay
          from = "System.IO.File.ReadAll"
          to = "ReadText"

          [[replace]]                             # by shape: $x is any expression, $..rest any arguments
          pattern = "$s.Substring(0, $n)"
          with = "$s[..$n]"
          where = { s = "string" }

          [[note]]                                # for a person to decide; also takes `pattern`
          symbol = "System.Clock.Now"
          text = "now has nanoseconds"

          [[pass]]
          name = "file-scoped-namespace"
        """;

    private sealed record Migration(SemVersion To, string File);
    private static List<Migration> Migrations()
    {
        var dir = Path.Combine(Frontend.Root, "migrations");
        return !Directory.Exists(dir) ? [] : [.. Directory.EnumerateFiles(dir, "to-*.toml").Select(f => new Migration(SemVersion.Parse(Path.GetFileNameWithoutExtension(f)[3..]), f)).OrderBy(m => m.To)];
    }

    private static int Rewrite(string[] args)
    {
        var a = new Arguments(args, ["--apply", "--allow-dirty", "--list", "--json", "--offline", "--locked"], [.. s_targetValues, "--to", "--from", "--pass"]);
        if (a.Has("--list"))
        {
            foreach (var p in Passes.All) Console.WriteLine($"{p.Name,-24} {p.Text}");
            foreach (var m in Migrations()) Console.WriteLine($"{"--to " + m.To,-24} {Toml.Load(m.File).Text("summary")}");
            return 0;
        }
        var file = a.Positional.FirstOrDefault(p => p.EndsWith(".toml"));
        if (new[] { a.Has("--to"), a.Has("--pass"), file != null }.Count(x => x) != 1) throw new CliError("`rewrite` needs one of `--to VERSION`, `--pass NAME` or a file of rules; see `bsharp help rewrite`");
        if (a.Has("--from") && !a.Has("--to")) throw new CliError("--from goes with --to");
        if (file != null) a.Positional.Remove(file);
        var t = Select(a);

        // What to run, and what the manifest becomes.
        var rules = new List<RewriteRule>();
        string? pinFile = null, pinText = null;
        if (a.Get("--pass") is { } pass) rules.Add(Passes.Find(pass) ?? throw new CliError($"there is no rewrite `{pass}`{Suggest(pass, Passes.All.Select(p => p.Name))}"));
        else if (file != null) rules.AddRange(Rules(file));
        else
        {
            var to = SemVersion.Parse(a.Get("--to")!);
            if (to.CompareTo(SemVersion.Parse(VersionText)) > 0) throw new CliError($"this is B# {VersionText}, which does not know {to}; run `bsharp update` first");
            var root = t.Project?.Root;
            var from = a.Get("--from") is { } f ? SemVersion.Parse(f) : root?.Toolchain is { } pin ? SemVersion.Parse(pin) : throw new CliError("the project does not say which version it uses; add `--from VERSION`");
            if (from.CompareTo(to) > 0) throw new CliError($"the project already uses {from}, which is newer than {to}");
            foreach (var m in Migrations().Where(m => m.To.CompareTo(from) > 0 && m.To.CompareTo(to) <= 0)) rules.AddRange(Rules(m.File));
            if (root != null && t.Only == null)
            {
                (pinFile, pinText) = (root.Path, File.ReadAllText(root.Path));
                pinText = Toml.Edit(pinText, root.Members != null ? "workspace" : "package", "toolchain", Toml.Quote(to.ToString()));
            }
        }

        var changed = new SortedDictionary<string, (string Path, string Before, string After)>(StringComparer.Ordinal);
        var notes = new List<RewriteNote>();
        int errors = 0;
        if (t.Files is { } loose) One(loose, null);
        else foreach (var u in t.Units) if (u.Files.Count > 0) One(u.Files, u);
        if (pinFile != null && File.ReadAllText(pinFile) is var old && old != pinText) changed[Projects.Display(pinFile)] = (pinFile, old, pinText!);

        if (a.Has("--apply") && changed.Count > 0)
        {
            if (!a.Has("--allow-dirty")) RequireCleanTree(changed.Values.Select(c => c.Path), file);
            foreach (var c in changed.Values) File.WriteAllText(c.Path, c.After);
        }
        foreach (var (name, c) in changed)
        {
            if (a.Has("--json")) Console.WriteLine(new JsonObject { ["file"] = name, ["diff"] = TextDiff.Unified(name, c.Before, c.After), ["applied"] = a.Has("--apply") }.ToJsonString());
            else if (!a.Has("--apply")) Console.Write(TextDiff.Unified(name, c.Before, c.After));
        }
        foreach (var n in notes.OrderBy(n => n.File, StringComparer.Ordinal).ThenBy(n => n.Line))
            Console.WriteLine(a.Has("--json") ? new JsonObject { ["file"] = n.File, ["line"] = n.Line, ["note"] = n.Text }.ToJsonString() : $"{n.File}:{n.Line}: note: {n.Text}");
        if (a.Has("--json")) return 0;
        var files = $"{changed.Count} file{(changed.Count == 1 ? "" : "s")}";
        Console.WriteLine(changed.Count == 0 ? "nothing to change" : a.Has("--apply") ? $"changed {files}" : $"would change {files}; add --apply to write {(changed.Count == 1 ? "it" : "them")}");
        if (errors > 0) Console.WriteLine($"{errors} error{(errors == 1 ? "" : "s")} left in the {(a.Has("--apply") ? "" : "changed ")}code{(a.Has("--apply") ? "; `bsharp check` shows them" : "")}");
        return 0;

        void One(IReadOnlyList<string> sources, Unit? unit)
        {
            var chosen = sources.Where(f => t.Only is null || t.Only.Contains(Path.GetFullPath(f))).ToList();
            var texts = sources.ToDictionary(Projects.Display, File.ReadAllText);
            // The other files of the package take part in the binding, but stay as they are.
            var fixedFiles = sources.Except(chosen).Select(Projects.Display).ToHashSet();
            var others = fixedFiles.Select(f => Frontend.Parse(texts[f], f)).ToList();
            (Dotnet.DotnetBindings Bindings, CSharpCompilation Declarations)? net = null;
            var set = new RewriteSet(texts.Where(x => !fixedFiles.Contains(x.Key)).ToDictionary(), trees =>
            {
                List<SyntaxTree> all = [.. trees, .. others];
                net = unit is null ? null : Projects.Net(t.Project!, unit, all, true, []);
                var c = unit is null ? Frontend.Create("program", all) : Projects.Compile(unit, all, true, net?.Declarations);
                return Projects.IsProgram(all) ? c : c.WithOptions(c.Options.WithOutputKind(OutputKind.DynamicallyLinkedLibrary));
            });
            foreach (var r in rules) r.Run(set);
            foreach (var f in chosen)
                if (set.Texts[Projects.Display(f)] is var after && after != texts[Projects.Display(f)]) changed[Projects.Display(f)] = (f, texts[Projects.Display(f)], after);
            notes.AddRange(set.Notes);
            errors += (unit is null ? Analysis.Run(set.Bound) : Analysis.Run(set.Bound, net?.Bindings)).Diagnostics.Count;
        }
    }

    private static List<RewriteRule> Rules(string file)
    {
        var t = Toml.Load(file);
        var r = new List<RewriteRule>();
        void Keys(TomlTable x, string where, params string[] known)
        {
            foreach (var k in x.Keys) if (!known.Contains(k)) throw new CliError($"{file}:{x.Lines.GetValueOrDefault(k, 1)}: unknown key `{k}`{where}; expected one of: {string.Join(", ", known)}");
        }
        string Need(TomlTable x, string key, string where) => x.Text(key) ?? throw new CliError($"{file}: [[{where}]] needs `{key}`");
        Keys(t, "", "summary", "rename", "replace", "note", "pass");
        // In this order: passes give the code its new form, and patterns are written with the new names.
        foreach (var x in t.Tables("pass"))
        {
            Keys(x, " in [[pass]]", "name");
            r.Add(Passes.Find(Need(x, "name", "pass")) ?? throw new CliError($"{file}: there is no pass `{x.Text("name")}`"));
        }
        foreach (var x in t.Tables("rename"))
        {
            Keys(x, " in [[rename]]", "from", "to", "kind");
            var kind = x.Text("kind");
            if (kind is not (null or "type" or "member")) throw new CliError($"{file}: `kind` is \"type\" or \"member\"");
            r.Add(new RenameRule(Need(x, "from", "rename"), Need(x, "to", "rename"), kind is null ? null : kind == "member"));
        }
        foreach (var x in t.Tables("replace"))
        {
            Keys(x, " in [[replace]]", "pattern", "with", "where");
            var types = x.Table("where");
            r.Add(new ReplaceRule(Need(x, "pattern", "replace"), Need(x, "with", "replace"), null, types.Keys.ToDictionary(k => k, k => types.Text(k)!)));
        }
        foreach (var x in t.Tables("note"))
        {
            Keys(x, " in [[note]]", "symbol", "pattern", "text", "where");
            if (x.ContainsKey("symbol") == x.ContainsKey("pattern")) throw new CliError($"{file}: [[note]] needs either `symbol` or `pattern`");
            var types = x.Table("where");
            r.Add(x.Text("symbol") is { } s ? new NoteRule(s, Need(x, "text", "note")) : new ReplaceRule(x.Text("pattern")!, null, Need(x, "text", "note"), types.Keys.ToDictionary(k => k, k => types.Text(k)!)));
        }
        return r;
    }

    /// <summary>With everything committed, Git can undo the rewrite and show it apart from other work.</summary>
    private static void RequireCleanTree(IEnumerable<string> files, string? rules)
    {
        foreach (var dir in files.Select(f => Path.GetDirectoryName(Path.GetFullPath(f))!).Distinct())
        {
            var (code, output, _) = Processes.Capture("git", ["-C", dir, "status", "--porcelain", "--no-renames", "-z"]);
            if (code != 0) throw new CliError($"{Projects.Display(dir)} is not in a Git repository, so this could not be undone; use --allow-dirty to go ahead");
            var dirty = output.Split('\0', StringSplitOptions.RemoveEmptyEntries).Select(l => l[3..]).Where(f => rules is null || Path.GetFileName(f) != Path.GetFileName(rules)).ToList();
            if (dirty.Count > 0) throw new CliError($"Git has changes that were not committed ({dirty[0]}{(dirty.Count > 1 ? $" and {dirty.Count - 1} more" : "")}); commit them first, or use --allow-dirty");
        }
    }
}
