using System.Reflection;
using Microsoft.CodeAnalysis;

namespace BSharp;

/// <summary>Command line arguments split into options and the rest.</summary>
public sealed class Arguments
{
    public List<string> Positional { get; } = [];
    /// <summary>What follows `--`: arguments for the program itself.</summary>
    public List<string> Rest { get; } = [];
    private readonly Dictionary<string, List<string>> _options = [];

    /// <summary>`flags` take no value and `values` take one. Both are written with their dashes; `-o|--output` gives two names to one option.</summary>
    public Arguments(IEnumerable<string> args, string[] flags, string[] values)
    {
        string? Find(string[] names, string a) => names.FirstOrDefault(n => n.Split('|').Contains(a))?.Split('|')[^1];
        var q = new Queue<string>(args);
        while (q.TryDequeue(out var a))
        {
            if (a == "--") { Rest.AddRange(q); break; }
            if (!a.StartsWith('-') || a == "-") { Positional.Add(a); continue; }
            int eq = a.StartsWith("--") ? a.IndexOf('=') : -1;
            var name = eq > 0 ? a[..eq] : a;
            if (eq < 0 && Find(flags, name) is { } f) { _options.TryAdd(f, []); continue; }
            // A name ending in `?` may be followed by a number.
            if (Find(values, name + "?") is { } maybe)
            {
                _options[maybe[..^1]] = eq > 0 ? [a[(eq + 1)..]] : q.TryPeek(out var n) && n.Length > 0 && n.All(char.IsAsciiDigit) ? [q.Dequeue()] : [];
                continue;
            }
            if (Find(values, name) is not { } v) throw new CliError(Find(flags, name) != null ? $"`{name}` takes no value" : $"unknown option `{name}`");
            var value = eq > 0 ? a[(eq + 1)..] : q.TryDequeue(out var next) ? next : throw new CliError($"`{name}` needs a value");
            if (!_options.TryGetValue(v, out var l)) _options[v] = l = [];
            l.Add(value);
        }
    }
    public bool Has(string name) => _options.ContainsKey(name);
    public string? Get(string name) => _options.TryGetValue(name, out var l) && l.Count > 0 ? l[^1] : null;
    public List<string> All(string name) => _options.GetValueOrDefault(name) ?? [];
    public int Number(string name, int otherwise, int min = 1) => Get(name) is not { } s ? otherwise
        : int.TryParse(s, out var n) && n >= min ? n : throw new CliError($"`{name}` needs a whole number of at least {min}");
}

public static partial class Cli
{
    public static string VersionText { get; } = typeof(Cli).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "0.0.0";

    private sealed record Command(string Name, string Usage, string Summary, Func<string[], int> Run, string Help = "");

    private const string TargetHelp = """
        With no files, the command works on the project around the current folder (`bsharp.toml`).

          -p, --package NAME   choose one package of a workspace
          --release            optimise; without it, builds check for memory leaks
          --wasm               build for WebAssembly (WASI)
          --web                build a web page that runs the program; `run` serves it
          --windows            build for Windows from another system; `run` and `test` use Wine
          --cpu NAME           use everything that this processor has, for example x86-64-v3;
                               the program does not run on older ones
          --sanitize           build with Clang's address and undefined behaviour checks
          --sanitize-threads   build with Clang's data race checks
          --keep-c             keep the generated C file
          --offline            do not use the network
          --locked             fail if bsharp.lock would change
        """;

    private static readonly Command[] s_commands =
    [
        new("new", "new PATH [--lib | --workspace]", "create a project", New, """
              --lib          a library instead of a program
              --workspace    a folder that groups packages
              --name NAME    package name; by default, the folder's name
            """),
        new("check", "check [FILES]", "find errors without building", a => Compile("check", a), TargetHelp),
        new("build", "build [FILES] [-o OUT]", "build a program", a => Compile("build", a), TargetHelp + "\n  -o, --output PATH    where to write the program (default: .bsharp/debug or .bsharp/release)"),
        new("run", "run [FILES] [-- ARGS]", "build and run a program", a => Compile("run", a), TargetHelp),
        new("test", "test [FILES] [-k TEXT]", "run `test` blocks", a => Compile("test", a), TargetHelp + "\n" + """
          -k, --filter TEXT    only tests whose name contains TEXT
          --seed N             order in which concurrent tasks run (default 0)
          --seeds N            try N orders
          --explore [N]        try every order with at most N interruptions (default 2)
          --threads            use real threads instead of the deterministic scheduler
          --all                run every test, not only those a change affects
          --trials N           cases for each property test (default 100)
          --for SECONDS        try new cases of each property test for this long
          --replay TOKEN       repeat one case, as printed when it failed
          --shrink N           runs spent on simplifying a failed case (default 4000)
          --timeout SECONDS    time one run may take (default 60)
          --list               only print the names
        """),
        new("lint", "lint [FILES] [--fix]", "find code that compiles but can be better", Lint, LintHelp),
        new("benchmark", "benchmark [FILES] [-k TEXT]", "time the `[Benchmark]` functions", Benchmark, BenchmarkHelp),
        new("profile", "profile [FILES] [-- ARGS]", "show where a program spends time or memory", Profile, ProfileHelp),
        new("pkg", "pkg COMMAND", "manage dependencies", Pkg, PkgHelp),
        new("rewrite", "rewrite [--to VERSION | --pass NAME | RULES.toml] [--apply]", "change code by rules, for example to move to a new version", Rewrite, RewriteHelp),
        new("migrate", "migrate PROJECT.csproj | FOLDER | FILES.cs | - [-o OUT]", "convert C# to B# and list what a person has to decide", Migrate, MigrateHelp),
        new("update", "update [--check]", "install the newest version of B#", Update, UpdateHelp),
        new("toolchain", "toolchain COMMAND", "manage the installed versions of B#", Toolchain, ToolchainHelp),
        new("lsp", "lsp", "language server for editors, on standard input and output", BSharp.Tools.LanguageServer.Main),
        new("dap", "dap", "debug adapter for editors, on standard input and output", BSharp.Tools.DebugAdapter.Main),
        new("corlib", "corlib", "check the base library", _ => CheckLibrary()),
    ];

    public static int Main(string[] args)
    {
        if (OperatingSystem.IsWindows()) WriteUtf8();
        try
        {
            if (Toolchains.HandOver(args) is { } code) return code;
            if (args.Length == 0 || args[0] is "help" or "--help" or "-h") return args.Length > 1 ? Help(args[1]) : Help(null);
            if (args[0] is "--version" or "-V" or "version") { Console.WriteLine($"bsharp {VersionText}"); return 0; }
            var c = s_commands.FirstOrDefault(c => c.Name == args[0]) ?? throw new CliError($"unknown command `{args[0]}`{Suggest(args[0], s_commands.Select(c => c.Name))}; run `bsharp help`");
            var own = args.TakeWhile(a => a != "--").ToArray();
            return own.Contains("--help") || own.Contains("-h") ? Help(c.Name) : c.Run(args[1..]);
        }
        catch (CliError e) { Console.Error.WriteLine("error: " + e.Message); return e.Code; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Console.Error.WriteLine("error: " + e.Message); return 1; }
        catch (Exception) when (LibraryErrors() is { Count: > 0 } broken)
        {
            // A mistake in the base library shows up as a failure anywhere in the compiler.
            Console.Error.WriteLine("error: the base library has errors");
            foreach (var d in broken) Console.Error.WriteLine(d);
            return 1;
        }
    }

    /// <summary>Windows would take the code page of the system, which has no `…` or no accents. In a window, UTF-16 leaves that setting of the window alone.</summary>
    private static void WriteUtf8()
    {
        if (!Console.IsOutputRedirected || !Console.IsErrorRedirected)
            try { Console.OutputEncoding = System.Text.Encoding.Unicode; } catch (IOException) { }
        if (Console.IsOutputRedirected) Console.SetOut(Writer(Console.OpenStandardOutput()));
        if (Console.IsErrorRedirected) Console.SetError(Writer(Console.OpenStandardError()));
        static TextWriter Writer(Stream s) => TextWriter.Synchronized(new StreamWriter(s, new System.Text.UTF8Encoding(false)) { AutoFlush = true });
    }

    private static List<Diagnostic> LibraryErrors() => Frontend.Library.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToList();

    private static int Help(string? name)
    {
        if (name is null)
        {
            Console.WriteLine($"bsharp {VersionText}\n\nusage: bsharp COMMAND [OPTIONS]\n");
            foreach (var x in s_commands) Console.WriteLine($"  {x.Name,-10} {x.Summary}");
            Console.WriteLine("\nRun `bsharp help COMMAND` for its options.");
            return 0;
        }
        var c = s_commands.FirstOrDefault(c => c.Name == name) ?? throw new CliError($"unknown command `{name}`{Suggest(name, s_commands.Select(c => c.Name))}");
        Console.WriteLine($"usage: bsharp {c.Usage}\n\n{char.ToUpperInvariant(c.Summary[0])}{c.Summary[1..]}.{(c.Help == "" ? "" : "\n\n" + c.Help)}");
        return 0;
    }

    /// <summary>Closest known name, for typing mistakes.</summary>
    internal static string Suggest(string given, IEnumerable<string> known)
    {
        static int Distance(string a, string b)
        {
            var d = Enumerable.Range(0, b.Length + 1).ToArray();
            for (int i = 1; i <= a.Length; i++)
                for (int j = 1, up = d[0]++, left; j <= b.Length; j++, up = left)
                    d[j] = Math.Min(Math.Min((left = d[j]) + 1, d[j - 1] + 1), up + (a[i - 1] == b[j - 1] ? 0 : 1));
            return d[^1];
        }
        var best = known.Select(k => (k, Distance(given, k))).OrderBy(x => x.Item2).FirstOrDefault();
        return best.k != null && best.Item2 <= Math.Max(2, given.Length / 3) ? $", did you mean `{best.k}`?" : "";
    }

    private static int CheckLibrary()
    {
        var errs = LibraryErrors();
        foreach (var d in errs) Console.WriteLine(d);
        if (errs.Count > 0) return 1;
        var own = Analysis.CheckLibrary();
        foreach (var d in own) Console.WriteLine(Driver.Render(d));
        return own.Count == 0 ? 0 : 1;
    }

    // ---- what a command works on ----

    private static readonly string[] s_targetFlags = ["--release", "--wasm", "--web", "--windows", "--sanitize", "--sanitize-threads", "--keep-c", "--offline", "--locked"];
    private static readonly string[] s_targetValues = ["-p|--package", "--cpu"];

    /// <summary>Loose files compiled as one program, or packages of a project. Only names the files the user pointed at inside a package.</summary>
    internal sealed record Target(List<string>? Files, Project? Project, List<Unit> Units, HashSet<string>? Only);

    internal static Target Select(Arguments a)
    {
        // The parser goes on after a mistake, so a broken file of the library would only lose some of its members.
        var broken = Frontend.Core.SyntaxTrees.AsParallel().AsOrdered().SelectMany(t => t.GetDiagnostics()).Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
        if (broken.Count > 0) throw new CliError("the base library has errors\n" + string.Join("\n", broken), 1);
        var options = new PackageOptions(a.Has("--offline"), a.Has("--locked"));
        if (a.Positional.Count == 0) return FromProject(Environment.CurrentDirectory, null);

        foreach (var p in a.Positional) if (!File.Exists(p) && !Directory.Exists(p)) throw new CliError($"`{p}` does not exist");
        if (a.Positional is [var dir] && File.Exists(Path.Combine(dir, Manifest.FileName))) return FromProject(dir, null);
        var files = a.Positional.SelectMany(p => Directory.Exists(p) ? Directory.EnumerateFiles(p, "*.bs", SearchOption.AllDirectories).Order(StringComparer.Ordinal) : (IEnumerable<string>)[p]).Distinct().ToList();
        if (files.Count == 0) throw new CliError("no .bs files there");
        // Files of a package are compiled with the whole package.
        var full = files.Select(Path.GetFullPath).ToHashSet();
        if (Manifest.Find(Path.GetDirectoryName(full.First())!) is { Name.Length: > 0 } m
            && full.All(f => new[] { "src", "tests", "benchmarks" }.Any(d => f.StartsWith(Path.Combine(m.Dir, d) + Path.DirectorySeparatorChar))))
            return FromProject(m.Dir, full);
        return new(files, null, [], null);

        Target FromProject(string folder, HashSet<string>? only)
        {
            var project = Projects.Open(folder, options) ?? throw new CliError($"there is no {Manifest.FileName} here or above; name the files to compile, or create a project with `bsharp new`");
            var units = project.Members.ToList();
            if (a.Get("--package") is { } name)
                units = [units.Find(u => u.Name == name) ?? throw new CliError($"the workspace has no package `{name}`{Suggest(name, units.Select(u => u.Name))}")];
            else if (Manifest.Find(folder) is { Members: null } near) units = [units.Find(u => u.Manifest.Path == near.Path)!];
            return new(null, project, units, only);
        }
    }

    /// <summary>Checks a package and everything it depends on. Null when there are errors, which are already printed.</summary>
    internal static Analysis? Check(Project project, Unit unit, IReadOnlyList<string> files, bool tests, List<SyntaxTree>? extra = null)
    {
        if (files.Count == 0) throw new CliError($"package `{unit.Name}` has no .bs files under src");
        List<SyntaxTree> trees = [.. Projects.Trees(files), .. extra ?? []];
        var problems = new List<Diag>();
        var net = Projects.Net(project, unit, trees, tests, problems);
        if (problems.Count > 0) return Failed(problems);
        foreach (var d in unit.Closure(tests))
        {
            var allowed = project.Allowed(unit, d);
            var compiled = Projects.Compile(d, net?.Declarations);
            var bad = Permissions.Check(d.Name, compiled, allowed, !d.Fetched);
            if (bad.Count == 0 && !CheckedBefore(d)) bad = Analysis.Run(compiled, net?.Bindings).Diagnostics;
            if (bad.Count > 0) return Failed(bad);
            Remember(d);
        }
        var c = Projects.Compile(unit, trees, tests, net?.Declarations);
        if (!Projects.IsProgram(c.SyntaxTrees)) c = c.WithOptions(c.Options.WithOutputKind(OutputKind.DynamicallyLinkedLibrary));
        var program = Analysis.Run(c, net?.Bindings);
        foreach (var x in program.Diagnostics) Console.Error.WriteLine(Driver.Render(x));
        return program.HasErrors ? null : program;

        static Analysis? Failed(List<Diag> bad)
        {
            foreach (var x in bad) Console.Error.WriteLine(Driver.Render(x));
            return null;
        }
    }

    // A fetched package cannot change, so one successful check per compiler is enough.
    private static string? Stamp(Unit u)
    {
        // What .NET has may change without any change in the package.
        if (!u.Fetched || u.Closure(false).Append(u).Any(Projects.UsesDotnet)) return null;
        var text = string.Join('\n', u.Closure(false).Append(u).Select(x => x.Fetched ? x.Checksum : null).Append(ToolStamp.Value));
        return u.Closure(false).Any(x => !x.Fetched) ? null : Path.Combine(PackageCache.Root, "checked", Convert.ToHexStringLower(Sha256.HashData(System.Text.Encoding.UTF8.GetBytes(text)))[..32]);
    }
    private static readonly Lazy<string> ToolStamp = new(() => string.Join(';',
        Directory.EnumerateFiles(AppContext.BaseDirectory, "*").Concat(Directory.EnumerateFiles(Path.Combine(Frontend.Root, "lib"), "*.bs", SearchOption.AllDirectories))
            .Order(StringComparer.Ordinal).Select(f => new FileInfo(f)).Select(f => $"{f.FullName}:{f.Length}:{f.LastWriteTimeUtc.Ticks}")));
    private static bool CheckedBefore(Unit u) => Stamp(u) is { } s && File.Exists(s);
    private static void Remember(Unit u)
    {
        if (Stamp(u) is not { } s || File.Exists(s)) return;
        Directory.CreateDirectory(Path.GetDirectoryName(s)!);
        File.WriteAllText(s, "");
    }

    // ---- check, build, run, test ----

    private static int Compile(string command, string[] args)
    {
        var a = new Arguments(args, command == "test" ? [.. s_targetFlags, "--threads", "--all", "--list"] : s_targetFlags, [.. s_targetValues, "-o|--output", .. command == "test" ? ["-k|--filter", "--seed", "--seeds?", "--explore?", "--trials", "--for", "--replay", "--shrink", "--timeout"] : Array.Empty<string>()]);
        var o = new BuildOptions("", a.Has("--release"), a.Has("--wasm") || a.Has("--web"), command == "test", a.Has("--keep-c"), a.Has("--sanitize") ? "address,undefined" : a.Has("--sanitize-threads") ? "thread" : null, Web: a.Has("--web"), Windows: a.Has("--windows"), Cpu: a.Get("--cpu"));
        if (o.Cpu != null) NativeToolchain.CheckCpu(o);
        if (o.Windows && o.Wasm) throw new CliError("--windows does not go with --wasm or --web");
        o = o with { DebugMap = command == "build" && !o.Release && !o.Wasm };
        if (o.Web && command == "test") throw new CliError("`test` has no --web; use --wasm");
        Analysis.Keep = true;
        var t = Select(a);
        var rest = a.Rest;
        if (command == "test")
        {
            rest = a.Get("--filter") is { } k ? [k] : [];
            foreach (var n in new[] { "--seed", "--seeds", "--explore", "--threads", "--trials", "--for", "--replay", "--shrink", "--timeout", "--list" })
                if (a.Has(n)) rest.AddRange(a.Get(n) is { } v ? [n, v] : [n]);
            rest.AddRange(a.Rest);
        }
        var tests = new TestRun(o, rest, a.Has("--all"), RepeatCommand(a));
        if (t.Files is { } files) return Loose(command, files, a.Get("--output"), o, rest, tests);

        var project = t.Project!;
        int failed = 0, programs = 0;
        string? launch = null;
        foreach (var u in t.Units)
        {
            if (command == "test")
            {
                if (u.Sources.Count + u.Tests.Count == 0) continue;
                if (Check(project, u, [.. u.Sources, .. u.Tests], true) is not { } p) { failed = 1; continue; }
                if (t.Only != null) p.Tests.RemoveAll(x => !t.Only.Contains(Path.GetFullPath(x.Method.Locations[0].SourceTree!.FilePath)));
                if (t.Units.Count > 1) Console.WriteLine($"{u.Name}:");
                var output = OutputPath(project, u, o, "-tests");
                failed |= tests.Run(u.Name, output, wanted => Driver.Emit(p, o with { Output = output }, Console.Error, wanted));
                continue;
            }
            var key = Key(project, u, command == "check" ? "check" : "", o, command == "check" ? u.Files : u.Sources);
            if (command == "check" && Reuse.Checked(key)) continue;
            var ready = command == "check" ? null : OutputPath(project, u, o, "");
            Analysis? program = null;
            if (ready is null || !Reuse.Find(key, ready))
            {
                ready = null;
                program = Check(project, u, command == "check" ? u.Files : u.Sources, command == "check");
                if (program is null) { failed = 1; continue; }
                if (command == "check") { Reuse.Keep(key, null); continue; }
                if (program.Main is null) continue;
            }
            programs++;
            if (command == "run" && programs > 1) throw new CliError($"the workspace has more than one program; choose one with -p");
            var to = a.Get("--output") is { } path ? programs == 1 ? Path.GetFullPath(path) : throw new CliError("-o names one file but there is more than one program; choose one with -p") : OutputPath(project, u, o, "");
            if (ready != null) { if (ready != to) Reuse.Find(key, to); }
            else if (!Driver.Emit(program!, o with { Output = to }, Console.Error)) { failed = 1; continue; }
            else Reuse.Keep(key, to);
            if (command == "build") Console.WriteLine($"built {Projects.Display(to)}");
            else launch = to;
        }
        if (command != "run" || failed != 0) return failed;
        return launch != null ? Launch(launch, o, rest) : throw new CliError("there is no program to run: no file has top-level statements or a `Main`");
    }

    /// <summary>
    /// Builds what an editor asked to debug: a file, a folder or a package. Files of a package are built with the
    /// whole package, as every command does. Null when there are errors, which are already printed.
    /// </summary>
    internal static bool BuildForDebugger(IReadOnlyList<string> paths, string output, bool tests)
    {
        var a = new Arguments(paths, s_targetFlags, s_targetValues);
        var o = new BuildOptions(output, Tests: tests, DebugMap: true);
        var t = Select(a);
        if (t.Files is { } files) return Driver.Build(files, o, false, Console.Error);
        var units = t.Units.Where(u => tests ? u.Sources.Count + u.Tests.Count > 0 : u.Sources.Count > 0 && Projects.IsProgram(Projects.Trees(u.Sources))).ToList();
        if (units.Count != 1) throw new CliError(units.Count == 0 ? tests ? "there are no tests to debug" : "there is no program to debug: no file under src has top-level statements or a `Main`"
            : $"the workspace has more than one package to debug ({string.Join(", ", units.Select(u => u.Name))}); name the folder of one");
        var u = units[0];
        return Check(t.Project!, u, tests ? [.. u.Sources, .. u.Tests] : u.Sources, tests) is { } program && Driver.Emit(program, o, Console.Error);
    }

    /// <summary>What the result for a package depends on: its files, those of the packages it uses, and what the project says about them.</summary>
    private static string? Key(Project p, Unit u, string command, BuildOptions o, IEnumerable<string> files)
        => Reuse.Key($"{command}\0{u.Name}", o, [.. files, u.Manifest.Path, .. u.Closure(true).SelectMany(d => d.Sources.Append(d.Manifest.Path)), .. new[] { p.Root.Path, Path.Combine(p.Root.Dir, "bsharp.lock") }.Where(File.Exists)]);

    private static string OutputPath(Project p, Unit u, BuildOptions o, string suffix)
    {
        var dir = Path.Combine(p.Root.Dir, ".bsharp", o.Release ? "release" : "debug");
        Directory.CreateDirectory(dir);
        return o.Web ? Path.Combine(dir, u.Name + "-web") : NativeToolchain.Executable(Path.Combine(dir, u.Name + suffix), o);
    }

    private static int Loose(string command, List<string> files, string? output, BuildOptions o, IReadOnlyList<string> rest, TestRun tests)
    {
        string? temp = null;
        if (output is null) output = command == "build" ? o.Web ? Path.GetFileNameWithoutExtension(files[0]) + "-web" : NativeToolchain.Executable(Path.GetFileNameWithoutExtension(files[0]), o)
            : NativeToolchain.Executable(Path.Combine(temp = Directory.CreateTempSubdirectory("bsharp").FullName, "program"), o);
        o = o with { Output = Path.GetFullPath(output) };
        try
        {
            if (command == "test") return tests.Run("", o.Output, wanted => Driver.Build(files, o, false, Console.Error, wanted));
            bool check = command == "check";
            var key = Reuse.Key(check ? "check" : "", o, files);
            if (!(check ? Reuse.Checked(key) : Reuse.Find(key, o.Output)))
            {
                if (!Driver.Build(files, o, check, Console.Error)) return 1;
                Reuse.Keep(key, check ? null : o.Output);
            }
            return command == "run" ? Launch(o.Output, o, rest) : 0;
        }
        finally { if (temp != null) Directory.Delete(temp, true); }
    }

    /// <summary>Runs the tests that something changed for.</summary>
    private sealed record TestRun(BuildOptions Options, IReadOnlyList<string> Args, bool All, string Repeat)
    {
        public int Run(string package, string program, Func<Func<string, IReadOnlyList<(string Row, string Entry)>, bool>, bool> build)
        {
            TestPlan? plan = null;
            if (!build((c, tests) => { plan = new TestPlan(package, c, tests, Options, Args, All); return !plan.Nothing; })) return 1;
            if (plan!.Nothing) { Console.WriteLine($"0 passed, 0 failed, {plan.Unchanged} unchanged"); return 0; }
            var report = program + ".passed";
            int code = Launch(program, Options, [.. Args, "--command", Repeat, .. plan.Arguments(report)]);
            plan.Finish(report);
            File.Delete(report);
            return code;
        }
    }

    /// <summary>The start of a command that runs one test again; its name follows.</summary>
    private static string RepeatCommand(Arguments a) => string.Join(' ', [.. new[] { "bsharp", "test" }, .. a.Positional,
        .. a.Get("--package") is { } p ? new[] { "-p", p } : [], .. new[] { "--release", "--wasm", "--windows", "--sanitize", "--sanitize-threads" }.Where(a.Has), "-k"]);

    internal static int Launch(string program, BuildOptions o, IReadOnlyList<string> args, IReadOnlyDictionary<string, string>? env = null) => o.Web ? WebBundle.Serve(program) : o.Wasm
        ? Processes.Run("node", ["--no-warnings", Path.Combine(Frontend.Root, "runtime", "run-wasm.mjs"), program, .. args], env)
        // Some builds of Wine crash when TMPDIR is set; Windows programs read TEMP. Its own messages stay out unless asked for.
        : o.Windows && !OperatingSystem.IsWindows() ? Processes.Run("env", ["-u", "TMPDIR", "WINEDEBUG=" + (Environment.GetEnvironmentVariable("WINEDEBUG") ?? "-all"), "wine", program, .. args], env)
        : Processes.Run(program, args, env);
}
