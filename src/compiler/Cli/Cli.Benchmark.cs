using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.CodeAnalysis;

namespace BSharp;

public static partial class Cli
{
    private const string BenchmarkHelp = """
          -k, --filter TEXT    only benchmarks whose name contains TEXT
          --samples N          timed samples of each benchmark (default 30)
          --sample-ms N        length of each sample in milliseconds (default 10)
          --save NAME          keep the results under NAME
          --compare NAME       compare with saved results; exit with 1 if something got worse
          --threshold N        smallest change in time that counts, in percent (default 3)
          --list               list the benchmarks
          --json               one JSON object per line
          -p, --package NAME   choose one package of a workspace

        A benchmark is a function that repeats its work while `Step` says so:

          [Benchmark] static void Sum(mut Bencher b)
          {
              var xs = Numbers(1000);                      // not timed
              while (b.Step()) Bencher.Keep(Sum(xs));      // timed
          }
        """;

    private sealed record Measured(string Name, long Iterations, double[] Times, double Allocations, double Bytes)
    {
        public double Median => Middle(Times);
        /// <summary>Median distance to the median, scaled to compare with a standard deviation.</summary>
        public double Spread => 1.4826 * Middle([.. Times.Select(t => Math.Abs(t - Median))]);
        private static double Middle(double[] v) { var s = v.Order().ToArray(); return s.Length == 0 ? 0 : (s[(s.Length - 1) / 2] + s[s.Length / 2]) / 2; }
    }

    private static int Benchmark(string[] args)
    {
        var a = new Arguments(args, ["--list", "--json", "--offline", "--locked"], [.. s_targetValues, "-k|--filter", "--samples", "--sample-ms", "--save", "--compare", "--threshold"]);
        var t = Select(a);
        foreach (var n in new[] { a.Get("--save"), a.Get("--compare") }.OfType<string>())
            if (n is "" or "." or ".." || !n.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.')) throw new CliError($"`{n}` is not a valid name for results");
        var env = new Dictionary<string, string> { ["BSHARP_BENCH_SAMPLES"] = a.Number("--samples", 30, 3).ToString(), ["BSHARP_BENCH_SAMPLE_NS"] = (a.Number("--sample-ms", 10) * 1_000_000L).ToString() };

        var results = new List<Measured>();
        var baseline = a.Get("--compare") is { } saved ? Read(Store(saved)) : [];
        int failed = 0, worse = 0, seen = 0;
        if (!a.Has("--list") && !a.Has("--json")) Console.WriteLine($"{"benchmark",-40} {"time",12} {"spread",8} {"allocations",12} {"bytes",12}{(baseline.Count > 0 ? "  change" : "")}");
        foreach (var u in t.Units.Count > 0 ? t.Units.ToList<Unit?>() : [null])
        {
            var files = u is null ? t.Files! : [.. u.Sources, .. u.Benchmarks];
            if (files.Count == 0) continue;
            failed |= One(u, files);
        }
        if (seen == 0) throw new CliError(a.Get("--filter") != null ? "no benchmark has that text in its name" : "there are no functions marked [Benchmark]", 1);
        if (a.Get("--save") is { } name)
        {
            // Keep saved benchmarks that this run left out.
            var all = File.Exists(Store(name)) ? Read(Store(name)) : [];
            foreach (var r in results) all[r.Name] = r;
            Directory.CreateDirectory(Path.GetDirectoryName(Store(name))!);
            File.WriteAllLines(Store(name), all.Values.Select(r => Json(r).ToJsonString()));
        }
        if (worse > 0 && !a.Has("--json")) Console.WriteLine($"{worse} benchmark{(worse == 1 ? "" : "s")} got worse");
        return failed != 0 || worse > 0 ? 1 : 0;

        string Store(string n) => Path.Combine(t.Project?.Root.Dir ?? Environment.CurrentDirectory, ".bsharp", "benchmarks", n + ".jsonl");

        int One(Unit? u, IReadOnlyList<string> files)
        {
            var trees = Projects.Trees(files);
            // Problems with .NET are reported by the check below; here they only leave names unresolved.
            var c = u is null ? Frontend.Create("program", trees) : Projects.Compile(u, trees, true, Projects.Net(t.Project!, u, trees, true, [])?.Declarations);
            var found = Find(c, out var problem);
            if (problem != null) { Console.Error.WriteLine(Driver.Render(problem)); return 1; }
            found = [.. found.Where(m => a.Get("--filter") is not { } k || Name(m).Contains(k, StringComparison.OrdinalIgnoreCase))];
            if (found.Count == 0) return 0;
            seen += found.Count;
            if (a.Has("--list")) { foreach (var m in found) Console.WriteLine(Name(m)); return 0; }

            // The program's own entry point stays unused: this file has the one that runs.
            var runner = new StringBuilder("internal static class __Benchmarks { internal static void Run() {\n");
            for (int i = 0; i < found.Count; i++)
                runner.Append($"if (global::System.Bencher.Chosen({i})) {{ var b = new global::System.Bencher({i}); while (b.Round()) {(found[i].ContainingType.Name == "Globals" && found[i].ContainingType.ContainingNamespace.IsGlobalNamespace ? found[i].Name : found[i].ToDisplayString(s_callFormat))}(mut b); }}\n");
            var extra = Frontend.Parse(runner.Append("} }").ToString(), "<benchmarks>");
            Analysis? program;
            if (u is null)
            {
                program = Analysis.Run(Frontend.Create("program", [.. trees, extra]));
                foreach (var d in program.Diagnostics) Console.Error.WriteLine(Driver.Render(d));
            }
            else program = Check(t.Project!, u, files, true, [extra]);
            if (program is null || program.HasErrors) return 1;
            program.StartAt("__Benchmarks", "Run");

            var dir = Directory.CreateTempSubdirectory("bsharp").FullName;
            try
            {
                var o = new BuildOptions(NativeToolchain.Executable(Path.Combine(dir, "benchmarks")), Release: true, Measure: Measure.Benchmark);
                if (!Driver.Emit(program, o, Console.Error)) return 1;
                int bad = 0;
                for (int i = 0; i < found.Count; i++)
                {
                    // One process each: a crash or a dirty heap does not touch the others.
                    var file = Path.Combine(dir, $"{i}.txt");
                    if (Launch(o.Output, o, [], new Dictionary<string, string>(env) { ["BSHARP_BENCH"] = i.ToString(), ["BSHARP_BENCH_OUT"] = file }) != 0 || !File.Exists(file)) { Console.WriteLine($"{Name(found[i]),-40} failed"); bad = 1; continue; }
                    var r = Parse(Name(found[i]), File.ReadAllLines(file));
                    results.Add(r);
                    Print(r);
                }
                return bad;
            }
            finally { Directory.Delete(dir, true); }
        }

        void Print(Measured r)
        {
            var was = baseline.GetValueOrDefault(r.Name);
            string change = "";
            double percent = 0;
            bool slower = false, more = false;
            if (was != null)
            {
                percent = (r.Median / was.Median - 1) * 100;
                // The change must be larger than what each run varies by itself.
                bool real = Math.Abs(percent) >= a.Number("--threshold", 3) && Math.Abs(r.Median - was.Median) > 2 * Math.Sqrt(r.Spread * r.Spread + was.Spread * was.Spread);
                slower = real && percent > 0;
                more = r.Allocations > was.Allocations * 1.001 + 0.001;
                if (slower || more) worse++;
                change = string.Create(CultureInfo.InvariantCulture, $"  {percent:+0.0;-0.0}%{(slower ? " slower" : real ? " faster" : "")}{(more ? $", allocations rose from {was.Allocations:0.##}" : "")}");
            }
            else if (baseline.Count > 0) change = "  new";
            if (a.Has("--json"))
            {
                var j = Json(r);
                if (was != null) { j["change_percent"] = percent; j["slower"] = slower; j["more_allocations"] = more; }
                Console.WriteLine(j.ToJsonString());
            }
            else Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{r.Name,-40} {Time(r.Median),12} {(r.Median > 0 ? r.Spread / r.Median * 100 : 0),7:0.0}% {r.Allocations,12:0.##} {r.Bytes,12:0.##}{change}"));
        }
    }

    private static readonly SymbolDisplayFormat s_callFormat = new(SymbolDisplayGlobalNamespaceStyle.Included, SymbolDisplayTypeQualificationStyle.NameAndContainingTypesAndNamespaces, memberOptions: SymbolDisplayMemberOptions.IncludeContainingType, miscellaneousOptions: SymbolDisplayMiscellaneousOptions.EscapeKeywordIdentifiers);

    private static string Name(IMethodSymbol m) => m.ContainingType.Name == "Globals" ? m.Name : $"{m.ContainingType.Name}.{m.Name}";

    /// <summary>Functions marked [Benchmark], in source order.</summary>
    private static List<IMethodSymbol> Find(Microsoft.CodeAnalysis.CSharp.CSharpCompilation c, out Diag? problem)
    {
        problem = null;
        Models.Register(Frontend.Core);
        var r = new List<IMethodSymbol>();
        foreach (var m in Analysis.Methods(c))
        {
            if (!m.HasAttribute("BenchmarkAttribute")) continue;
            var why = !m.IsStatic || m.TypeParameters.Length > 0 || m.ContainingType.TypeParameters.Length > 0 ? "must be static and not generic"
                : m.Parameters is not [{ RefKind: RefKind.Ref, Type.Name: "Bencher" }] ? "must take one parameter, `mut Bencher b`"
                : SymbolFacts.Syntax(m) is Microsoft.CodeAnalysis.CSharp.Syntax.MethodDeclarationSyntax { ConstraintClauses.Count: > 0 } ? "cannot have `needs` or `fails`; use `provide` and handle errors inside it"
                : m.DeclaredAccessibility == Accessibility.Private && m.ContainingType.Name != "Globals" ? "cannot be private" : null;
            if (why != null) { problem = new Diag("BS8503", m.Locations[0], $"benchmark `{m.Name}` {why}"); return r; }
            r.Add(m);
        }
        return r;
    }

    private static Measured Parse(string name, string[] lines)
    {
        var times = new List<double>();
        long size = 0;
        double allocations = 0, bytes = 0;
        foreach (var p in lines.Select(l => l.Split(' ')))
        {
            size = long.Parse(p[2]);
            if (p[0] == "sample") times.Add(long.Parse(p[3]) / (double)size);
            else { allocations = long.Parse(p[3]) / (double)size; bytes = long.Parse(p[4]) / (double)size; }
        }
        return new(name, size, [.. times], allocations, bytes);
    }

    private static JsonObject Json(Measured r) => new() { ["name"] = r.Name, ["iterations"] = r.Iterations, ["median_ns"] = r.Median, ["spread_ns"] = r.Spread, ["allocations"] = r.Allocations, ["bytes"] = r.Bytes, ["times_ns"] = new JsonArray([.. r.Times.Select(t => (JsonNode)t)]) };
    private static Dictionary<string, Measured> Read(string file)
    {
        if (!File.Exists(file)) throw new CliError($"there are no saved results called `{Path.GetFileNameWithoutExtension(file)}`; save them with --save");
        return File.ReadAllLines(file).Select(l => JsonNode.Parse(l)!).Select(j => new Measured((string)j["name"]!, (long)j["iterations"]!, [.. j["times_ns"]!.AsArray().Select(x => (double)x!)], (double)j["allocations"]!, (double)j["bytes"]!)).ToDictionary(r => r.Name);
    }

    private static string Time(double ns) => string.Create(CultureInfo.InvariantCulture, $"{(ns < 1e3 ? ns : ns < 1e6 ? ns / 1e3 : ns < 1e9 ? ns / 1e6 : ns / 1e9):0.00} {(ns < 1e3 ? "ns" : ns < 1e6 ? "us" : ns < 1e9 ? "ms" : "s")}");
}
