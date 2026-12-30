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
            if (!Build(files, o, args[0] == "check", Console.Error)) return 1;
            if (args[0] is not ("run" or "test")) return 0;
            if (o.Web) return WebBundle.Serve(o.Output);
            var info = o.Wasm ? new ProcessStartInfo("node", ["--no-warnings", Path.Combine(Frontend.Root, "runtime", "run-wasm.mjs"), o.Output, .. rest]) : new ProcessStartInfo(o.Output, rest);
            using var p = Process.Start(info)!;
            p.WaitForExit();
            return p.ExitCode;
        }
        finally { if (temp) Directory.Delete(Path.GetDirectoryName(output)!, true); }
    }

    public static bool Build(IReadOnlyList<string> files, BuildOptions o, bool checkOnly, TextWriter log)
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

        if (o.Web) Directory.CreateDirectory(o.Output);
        var target = o.Web ? WebBundle.Program(o.Output) : o.Output;
        var cfile = target + ".c";
        File.WriteAllText(cfile, c);
        var rt = Path.Combine(Frontend.Root, "runtime");
        List<string> args = ["-std=gnu17", "-w", "-I" + rt, cfile, .. RuntimeFiles(rt, c).SelectMany(f => OperatingSystem.IsMacOS() && !o.Wasm && Path.GetFileName(f) == "win.c" ? (string[])["-x", "objective-c", f, "-x", "none"] : [f]), "-o", target, "-fno-strict-aliasing"];
        List<string> platform = o.Wasm ? ["--target=wasm32-wasi", "--sysroot=/usr", "-I/usr/include/wasm32-wasi"] : [];
        if (UsesVendor(c)) args.AddRange([.. Vendor.Includes(rt), .. Vendor.Objects(rt, platform), .. o.Wasm ? Array.Empty<string>() : [OperatingSystem.IsMacOS() ? "-Wl,-dead_strip" : "-Wl,--gc-sections"]]);
        args.AddRange(o.Release ? ["-O2", "-flto", "-DNDEBUG"] : ["-O0", "-g", "-DBS_COUNT"]);
        if (program.Dotnet is { } net) { args.AddRange(net.Write(o.Output)); args.AddRange(["-ldl"]); }
        if (o.Sanitize != null) args.AddRange(["-fsanitize=" + o.Sanitize, "-fno-sanitize-recover=all", "-fno-sanitize=pointer-overflow"]);
        if (o.Wasm) args.AddRange([.. platform, "-L/usr/lib/wasm32-wasi", "-Wl,-z,stack-size=1048576"]);
        else args.AddRange(["-fuse-ld=lld", "-lm", "-pthread"]);
        bool fibers = o.Wasm && (c.Contains("bs_task_start(") || c.Contains("bs_scope_spawn("));
        if (fibers) args.Add("-DBS_FIBERS");
        // With -O2, clang runs wasm-opt by itself after linking, which would inline the functions that switch stacks before
        // the Asyncify pass sees them. So clang gets -O0, and its two halves get their real level.
        if (fibers && o.Release) args.AddRange(["-O0", "-Xclang", "-O2", "-Wl,-O2,--lto-O2"]);
        if (!o.Wasm && c.Contains("bs_win_"))
        {
            if (OperatingSystem.IsWindows()) args.AddRange(["-lgdi32", "-luser32", "-lshell32", "-ladvapi32"]);
            if (OperatingSystem.IsMacOS()) args.AddRange(["-framework", "Cocoa"]);
        }
        using var p = Process.Start(new ProcessStartInfo("clang", args) { RedirectStandardError = true })!;
        var err = p.StandardError.ReadToEnd();
        p.WaitForExit();
        if (p.ExitCode != 0) { log.WriteLine("internal error: the C compiler rejected the generated code\n" + err); return false; }
        if (fibers && !Asyncify(target, o.Release, log)) return false;
        if (!o.KeepC) { File.Delete(cfile); if (program.Dotnet != null) File.Delete(Path.Combine(o.Output + ".dotnet", "stubs.c")); }
        if (o.Web) WebBundle.WritePage(o.Output);
        return true;
    }

    /// <summary>Lets the program suspend a stack and resume another, which is how tasks take turns on WebAssembly.</summary>
    private static bool Asyncify(string file, bool release, TextWriter log)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo("wasm-opt", ["--asyncify", .. release ? ["-O2"] : new[] { "-g" }, "--enable-bulk-memory", "--enable-sign-ext", "--enable-mutable-globals", "--enable-nontrapping-float-to-int", file, "-o", file]) { RedirectStandardError = true })!;
            var err = p.StandardError.ReadToEnd();
            p.WaitForExit();
            if (p.ExitCode == 0) return true;
            log.WriteLine("internal error: wasm-opt failed\n" + err);
        }
        catch (System.ComponentModel.Win32Exception) { log.WriteLine("error: programs with tasks need wasm-opt to run on WebAssembly; install binaryen"); }
        return false;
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
