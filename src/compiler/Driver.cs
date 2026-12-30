using System.Diagnostics;
using Microsoft.CodeAnalysis;

namespace BSharp;

/// <summary>What one build produces.</summary>
public sealed record BuildOptions(string Output, bool Release = false, bool Wasm = false, bool Tests = false, bool KeepC = false, string? Sanitize = null, bool Web = false);

public static class Driver
{
    public static int Main(string[] args)
    {
        if (args is ["corlib"])
        {
            var errs = Frontend.Library.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
            foreach (var d in errs) Console.WriteLine(d);
            if (errs.Count > 0) return 1;
            var own = Analysis.CheckLibrary();
            foreach (var d in own) Console.WriteLine(Render(d));
            return own.Count == 0 ? 0 : 1;
        }
        if (args.Length < 2) { Console.Error.WriteLine("usage: bsharp <check|build|run|test> <files> [-o out] [--release] [--wasm] [--web] [--keep-c]"); return 2; }
        var files = new List<string>();
        var output = "a.out";
        var o = new BuildOptions(output);
        var rest = new List<string>();
        bool all = false;
        for (int i = 1; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "-o": output = args[++i]; break;
                case "--release": o = o with { Release = true }; break;
                case "--wasm": o = o with { Wasm = true }; break;
                case "--web": o = o with { Wasm = true, Web = true }; break;
                case "--keep-c": o = o with { KeepC = true }; break;
                case "--sanitize": o = o with { Sanitize = "address,undefined" }; break;
                case "--sanitize-threads": o = o with { Sanitize = "thread" }; break;
                case "--all": all = true; break;
                case "--": rest.AddRange(args[(i + 1)..]); i = args.Length; break;
                default:
                    if (Directory.Exists(args[i])) files.AddRange(Directory.EnumerateFiles(args[i], "*.bs", SearchOption.AllDirectories).Order(StringComparer.Ordinal));
                    else files.Add(args[i]);
                    break;
            }
        }
        bool temp = args[0] is "run" or "test" && output == "a.out";
        if (temp) output = Path.Combine(Directory.CreateTempSubdirectory("bsharp").FullName, "program");
        o = o with { Output = Path.GetFullPath(output), Tests = args[0] == "test" };
        try
        {
            if (o.Tests) return Test(files, o, rest, all);
            if (!Build(files, o, args[0] == "check", Console.Error)) return 1;
            if (args[0] != "run") return 0;
            return o.Web ? WebBundle.Serve(o.Output) : Run(o, rest);
        }
        finally { if (temp) Directory.Delete(Path.GetDirectoryName(output)!, true); }
    }

    // Node 22 sometimes crashes when an instance ends inside another one while its garbage collector works on other threads.
    private static readonly string[] s_nodeForTests = ["--single-threaded-gc"];

    private static int Run(BuildOptions o, IEnumerable<string> args)
    {
        var info = o.Wasm ? new ProcessStartInfo("node", ["--no-warnings", .. o.Tests ? s_nodeForTests : [], Path.Combine(Frontend.Root, "runtime", "run-wasm.mjs"), o.Output, .. args]) : new ProcessStartInfo(o.Output, args);
        using var p = Process.Start(info)!;
        p.WaitForExit();
        return p.ExitCode;
    }

    /// <summary>Runs the tests that something changed for; with <paramref name="all"/>, every test.</summary>
    private static int Test(IReadOnlyList<string> files, BuildOptions o, List<string> args, bool all)
    {
        TestPlan? plan = null;
        if (!Build(files, o, false, Console.Error, (c, tests) => { plan = new TestPlan(c, tests, o, args, all); return !plan.Nothing; })) return 1;
        if (plan!.Nothing) { Console.WriteLine($"0 passed, 0 failed, {plan.Unchanged} unchanged"); return 0; }
        var report = o.Output + ".passed";
        var command = $"bsharp test {string.Join(' ', files)}{(o.Wasm ? " --wasm" : "")}{(o.Release ? " --release" : "")} --";
        int code = Run(o, [.. args, "--command", command, .. plan.Arguments(report)]);
        plan.Finish(report);
        File.Delete(report);
        return code;
    }

    /// <param name="wanted">Sees the generated tests before the C compiler runs, and may say it is not needed.</param>
    public static bool Build(IReadOnlyList<string> files, BuildOptions o, bool checkOnly, TextWriter log, Func<string, IReadOnlyList<(string Row, string Entry)>, bool>? wanted = null)
    {
        var trees = files.AsParallel().AsOrdered().Select(f => Frontend.Parse(File.ReadAllText(f), f)).ToList();
        var program = Analysis.Run(trees, o.Tests);
        if (o.KeepC && program.Dotnet is { } shown) File.WriteAllText(o.Output + ".dotnet.bs", shown.Tree.ToString());
        foreach (var d in program.Diagnostics) log.WriteLine(Render(d));
        if (program.HasErrors) return false;
        if (checkOnly) return true;
        if (o.Wasm && program.Dotnet != null) { log.WriteLine("error: .NET libraries need the .NET runtime, which WebAssembly programs cannot host"); return false; }

        var gen = new CGen(program.Body, program.Late, !o.Release);
        string c;
        if (o.Tests) c = gen.Tests(program.Tests);
        else
        {
            if (program.Main is null) { log.WriteLine("error: the program has no entry point"); return false; }
            c = gen.Program(program.Main);
        }
        foreach (var d in program.Late) log.WriteLine(Render(d));
        foreach (var e in gen.Errors.Distinct()) log.WriteLine("error: " + e);
        if (gen.Errors.Count > 0 || program.Late.Count > 0) return false;

        if (wanted != null && !wanted(c, gen.TestEntries)) return true;

        if (o.Web) Directory.CreateDirectory(o.Output);
        var target = o.Web ? WebBundle.Program(o.Output) : o.Output;
        var cfile = target + ".c";
        File.WriteAllText(cfile, c);
        var rt = Path.Combine(Frontend.Root, "runtime");
        List<string> args = ["-std=gnu17", "-w", "-I" + rt, cfile, .. RuntimeFiles(rt, c), "-o", target, "-fno-strict-aliasing"];
        List<string> platform = o.Wasm ? ["--target=wasm32-wasi", "--sysroot=/usr", "-I/usr/include/wasm32-wasi"] : [];
        if (UsesVendor(c)) args.AddRange([.. Vendor.Includes(rt), .. Vendor.Objects(rt, platform), .. o.Wasm ? Array.Empty<string>() : [OperatingSystem.IsMacOS() ? "-Wl,-dead_strip" : "-Wl,--gc-sections"]]);
        args.AddRange(o.Release ? ["-O2", "-flto", "-DNDEBUG"] : ["-O0", "-g", "-DBS_COUNT"]);
        if (program.Dotnet is { } net) { args.AddRange(net.Write(o.Output)); args.AddRange(["-ldl"]); }
        if (o.Sanitize != null) args.AddRange(["-fsanitize=" + o.Sanitize, "-fno-sanitize-recover=all", "-fno-sanitize=pointer-overflow"]);
        if (o.Wasm) args.AddRange([.. platform, "-L/usr/lib/wasm32-wasi", "-Wl,-z,stack-size=1048576"]);
        else args.AddRange(["-fuse-ld=lld", "-lm", "-pthread"]);
        using var p = Process.Start(new ProcessStartInfo("clang", args) { RedirectStandardError = true })!;
        var err = p.StandardError.ReadToEnd();
        p.WaitForExit();
        if (p.ExitCode != 0) { log.WriteLine("internal error: the C compiler rejected the generated code\n" + err); return false; }
        if (!o.KeepC) { File.Delete(cfile); if (program.Dotnet != null) File.Delete(Path.Combine(o.Output + ".dotnet", "stubs.c")); }
        if (o.Web) WebBundle.WritePage(o.Output);
        return true;
    }

    private static bool UsesVendor(string c) => c.Contains("bscrypto_") || c.Contains("bstls_");

    /// <summary>
    /// runtime/bsrt.c and bstask.c, plus runtime/NAME.c for every NAME whose functions (`bs_NAME_...`) the program calls.
    /// Files called bsNAME.c or bsNAME_part.c export `bsNAME_...`; TLS builds on cryptography, and cryptography on bsio.
    /// </summary>
    private static IEnumerable<string> RuntimeFiles(string dir, string c)
    {
        bool Uses(string name) => c.Contains(name + "_") || name == "bscrypto" && UsesVendor(c) || name == "bsio" && UsesVendor(c);
        return Directory.EnumerateFiles(dir, "*.c").Order(StringComparer.Ordinal).Where(f => Path.GetFileNameWithoutExtension(f) is var n
            && (n is "bsrt" or "bstask" || (n.StartsWith("bs") ? Uses(n.Split('_')[0]) : c.Contains($"bs_{n}_"))));
    }

    public static string Render(Diag d)
    {
        var span = d.Location.GetLineSpan();
        var at = d.Location.IsInSource ? $"{span.Path}:{span.StartLinePosition.Line + 1}:{span.StartLinePosition.Character + 1}: " : "";
        var s = $"{at}error {d.Id}: {d.Message}";
        if (d.Location.IsInSource)
        {
            var line = d.Location.SourceTree!.GetText().Lines[span.StartLinePosition.Line].ToString();
            int width = span.EndLinePosition.Line == span.StartLinePosition.Line ? span.EndLinePosition.Character - span.StartLinePosition.Character : line.Length - span.StartLinePosition.Character;
            s += $"\n  {line.Replace('\t', ' ')}\n  {new string(' ', span.StartLinePosition.Character)}{new string('^', Math.Max(1, width))}";
        }
        foreach (var (l, text) in d.Notes ?? []) { var n = l.GetLineSpan(); s += $"\n  note: {n.Path}:{n.StartLinePosition.Line + 1}: {text}"; }
        if (d.Hint != null) s += "\n  help: " + d.Hint;
        return s;
    }
}
