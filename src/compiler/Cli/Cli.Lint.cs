using System.Text.Json.Nodes;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;

namespace BSharp;

public static partial class Cli
{
    private const string LintHelp = """
          --fix                rewrite what can be corrected without a decision
          --dry-run            with --fix, print the changes instead of writing them
          --deny-warnings      exit with 1 when there is any finding
          --json               one JSON object per line
          --list               list the rules
          -p, --package NAME   choose one package of a workspace

        Choose a level for a rule in bsharp.toml ("off", "warn" or "error"):

          [lint]
          naming = "off"

        A comment `// lint: allow RULE` accepts one finding.
        """;

    private static int Lint(string[] args)
    {
        var a = new Arguments(args, ["--fix", "--dry-run", "--deny-warnings", "--json", "--list", "--offline", "--locked"], s_targetValues);
        if (a.Has("--list"))
        {
            foreach (var r in Linter.Rules) Console.WriteLine($"{r.Name,-22} {(r.Fixes ? "fix" : "   ")}  {r.Text}");
            return 0;
        }
        if (a.Has("--dry-run") && !a.Has("--fix")) throw new CliError("--dry-run goes with --fix");
        var t = Select(a);
        int errors = 0, warnings = 0, fixedCount = 0;
        if (t.Files is { } files) { if (!One(files, null, null)) return 1; }
        else
            foreach (var u in t.Units)
                if (u.Files.Count > 0 && !One(u.Files, t.Project, u)) return 1;

        if (!a.Has("--json"))
        {
            if (fixedCount > 0) Console.WriteLine($"{(a.Has("--dry-run") ? "would fix" : "fixed")} {fixedCount} finding{(fixedCount == 1 ? "" : "s")}");
            Console.WriteLine(errors + warnings == 0 ? "no findings" : $"{errors + warnings} finding{(errors + warnings == 1 ? "" : "s")}");
        }
        return errors > 0 || warnings > 0 && a.Has("--deny-warnings") ? 1 : 0;

        bool One(IReadOnlyList<string> sources, Project? project, Unit? unit)
        {
            var levels = new Dictionary<string, string>(unit is null ? new Dictionary<string, string>() : project!.Root.Lint);
            foreach (var (k, v) in unit?.Manifest.Lint ?? new Dictionary<string, string>()) levels[k] = v;
            foreach (var (k, v) in levels)
            {
                if (!Linter.Rules.Any(r => r.Name == k)) throw new CliError($"[lint]: unknown rule `{k}`{Suggest(k, Linter.Rules.Select(r => r.Name))}");
                if (v is not ("off" or "warn" or "error")) throw new CliError($"[lint]: `{k}` must be \"off\", \"warn\" or \"error\"");
            }
            string Level(Finding f) => levels.GetValueOrDefault(f.Rule, "warn");

            if (Bind(sources.ToDictionary(f => f, File.ReadAllText), true) is not { } now) return false;
            var found = Wanted(now);
            if (a.Has("--fix"))
            {
                var texts = sources.ToDictionary(f => f, File.ReadAllText);
                var original = texts.ToDictionary();
                // One fix can reveal another: an unused `using` after a removed call, for example.
                for (int round = 0; round < 5 && found.Exists(f => f.Fix.Count > 0); round++)
                {
                    var next = Fixed(texts, found, out int n);
                    var bound = Bind(next, false);
                    if (bound is null)
                    {
                        // Some fix broke the program: try them one at a time and keep the good ones.
                        n = 0;
                        next = texts;
                        foreach (var f in found.Where(f => f.Fix.Count > 0).OrderByDescending(f => f.At.SourceSpan.Start))
                        {
                            var one = Fixed(next, [f], out _);
                            if (Bind(one, false) is { } good) { next = one; bound = good; n++; }
                        }
                        if (n == 0) break;
                        // Positions moved; look again at the result.
                    }
                    texts = next;
                    fixedCount += n;
                    now = bound!.Value;
                    found = Wanted(now);
                }
                foreach (var f in sources)
                {
                    if (texts[f] == original[f]) continue;
                    if (a.Has("--dry-run")) Console.Write(TextDiff.Unified(Projects.Display(f), original[f], texts[f]));
                    else File.WriteAllText(f, texts[f]);
                }
            }
            foreach (var f in found)
            {
                bool error = Level(f) == "error";
                if (error) errors++; else warnings++;
                var at = f.At.GetLineSpan();
                if (a.Has("--json"))
                    Console.WriteLine(new JsonObject { ["rule"] = f.Rule, ["level"] = Level(f), ["file"] = at.Path, ["line"] = at.StartLinePosition.Line + 1, ["column"] = at.StartLinePosition.Character + 1, ["message"] = f.Message, ["fixable"] = f.Fix.Count > 0 }.ToJsonString());
                else Console.WriteLine($"{at.Path}:{at.StartLinePosition.Line + 1}:{at.StartLinePosition.Character + 1}: {(error ? "error" : "warning")} {f.Rule}: {f.Message}");
            }
            return true;

            List<Finding> Wanted((CSharpCompilation C, Analysis P) x) => [.. Linter.Run(x.C, x.P).Where(f => Level(f) != "off" && (t.Only is null || t.Only.Contains(Path.GetFullPath(f.At.SourceTree!.FilePath))))];

            Dictionary<string, string> Fixed(Dictionary<string, string> from, List<Finding> list, out int n)
            {
                int total = 0;
                var r = from.ToDictionary(kv => kv.Key, kv =>
                {
                    var text = Linter.Apply(SourceText.From(kv.Value), list.Where(f => f.At.SourceTree!.FilePath == Projects.Display(kv.Key)), out int k).ToString();
                    total += k;
                    return text;
                });
                n = total;
                return r;
            }
            (CSharpCompilation, Analysis)? Bind(Dictionary<string, string> texts, bool print)
            {
                var trees = sources.Select(f => Frontend.Parse(texts[f], Projects.Display(f))).ToList();
                var problems = new List<Diag>();
                var net = unit is null ? null : Projects.Net(project!, unit, trees, true, problems);
                if (problems.Count > 0)
                {
                    if (print) foreach (var d in problems) Console.Error.WriteLine(Driver.Render(d));
                    return null;
                }
                var c = unit is null ? Frontend.Create("program", trees) : Projects.Compile(unit, trees, true, net?.Declarations);
                if (!Projects.IsProgram(trees)) c = c.WithOptions(c.Options.WithOutputKind(Microsoft.CodeAnalysis.OutputKind.DynamicallyLinkedLibrary));
                var p = unit is null ? Analysis.Run(c) : Analysis.Run(c, net?.Bindings);
                if (print) foreach (var d in p.Diagnostics) Console.Error.WriteLine(Driver.Render(d));
                return p.HasErrors ? null : (p.Compilation, p);
            }
        }
    }
}
