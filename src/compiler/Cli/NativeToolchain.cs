using System.Runtime.InteropServices;
using System.Text;

namespace BSharp;

/// <summary>The C compiler: which one, with which flags, and the compiled runtime it links.</summary>
public static class NativeToolchain
{
    public static string RuntimeDir => Path.Combine(Frontend.Root, "runtime");

    private static readonly Lazy<string> s_cc = new(() =>
    {
        if (Environment.GetEnvironmentVariable("BSHARP_CC") is { Length: > 0 } cc) return Processes.Which(cc) ?? (File.Exists(cc) ? cc : throw new CliError($"BSHARP_CC is `{cc}`, which does not exist"));
        // The installer for Windows brings Clang with the libraries of MinGW-w64.
        if (OperatingSystem.IsWindows() && Path.Combine(Toolchains.Home, "llvm-mingw", "bin", "clang.exe") is var own && File.Exists(own)) return own;
        if (Processes.Which("clang") is { } found) return found;
        throw new CliError("B# needs Clang 16 or newer to build programs. " + (OperatingSystem.IsMacOS() ? "Install it with: xcode-select --install"
            : OperatingSystem.IsWindows() ? "The installer of B# brings it: https://github.com/" + Toolchains.Repository + "#install" : "Install it with your package manager, for example: sudo apt install clang lld"), 1);
    });
    public static string Compiler => s_cc.Value;

    /// <summary>Changes when the C compiler or the runtime does.</summary>
    internal static string Stamp => string.Join(';', Directory.EnumerateFiles(RuntimeDir, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal).Append(new FileInfo(Compiler).ResolveLinkTarget(true)?.FullName ?? Compiler)
        .Select(f => new FileInfo(f)).Select(f => $"{f.FullName}:{f.Length}:{f.LastWriteTimeUtc.Ticks}"));

    /// <summary>Name of the finished program for the target.</summary>
    public static string Executable(string path, BuildOptions? o = null) => o is { Wasm: true, Web: false } ? path + ".wasm" : o?.ForWindows ?? OperatingSystem.IsWindows() ? path + ".exe" : path;

    private static List<string> CompileFlags(BuildOptions o)
    {
        // Without the last one, processors that multiply and add in one step would round once instead of twice, and give another result.
        List<string> a = ["-std=gnu17", "-w", "-I" + RuntimeDir, "-fno-strict-aliasing", "-ffp-contract=off"];
        a.AddRange(o.Release ? ["-O2", "-flto", "-DNDEBUG"] : ["-O0", "-g", "-DBS_COUNT"]);
        if (o.Sanitize != null) a.AddRange(["-fsanitize=" + o.Sanitize, "-fno-sanitize-recover=all", "-fno-sanitize=pointer-overflow,function"]);
        // The sampler walks frame pointers and reads line tables.
        if (o.Measure >= Measure.Profile) a.AddRange(["-g", "-fno-omit-frame-pointer", "-mno-omit-leaf-frame-pointer", "-fno-optimize-sibling-calls"]);
        if (o.Measure != Measure.None) a.AddRange(["-Dmalloc=bs_perf_malloc", "-Dcalloc=bs_perf_calloc", "-Drealloc=bs_perf_realloc", "-Dfree=bs_perf_free", "-Dstrdup=bs_perf_strdup", "-D_Exit=bs_perf_exit"]);
        a.AddRange(Platform(o));
        if (o.Cpu != null) a.Add(CpuFlag(o));
        return a;
    }

    private static string CpuFlag(BuildOptions o) => (RuntimeInformation.OSArchitecture == Architecture.Arm64 && !(o.ForWindows && !OperatingSystem.IsWindows()) ? "-mcpu=" : "-march=") + o.Cpu;

    /// <summary>Stops when the C compiler does not know the processor.</summary>
    internal static void CheckCpu(BuildOptions o)
    {
        if (o.Wasm) throw new CliError("--cpu does not go with --wasm or --web");
        if (o.Cpu!.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_' or '.' or '+')) || Processes.Capture(Compiler, [.. Platform(o), CpuFlag(o), "-fsyntax-only", "-x", "c", Path.Combine(RuntimeDir, "bsmodule.c")]).Code != 0)
            throw new CliError($"the C compiler does not know the processor `{o.Cpu}`; x86-64-v3 is any x64 processor with AVX2, and `native` is this machine");
    }

    private static List<string> LinkFlags(BuildOptions o)
    {
        if (o.Wasm) return ["-Wl,--gc-sections", "-Wl,-z,stack-size=1048576"];
        // Windows gives 1 MiB of stack unless the program says otherwise. Without libraries of MinGW beside it, the program runs anywhere.
        if (o.ForWindows) return ["-fuse-ld=lld", "-static", "-Wl,--gc-sections", "-Wl,--stack,8388608"];
        if (OperatingSystem.IsMacOS()) return ["-Wl,-dead_strip"];
        List<string> a = ["-lm", "-pthread", "-Wl,--gc-sections"];
        // Link-time optimisation needs a linker that reads LLVM's format; without lld, GNU ld uses its plugin.
        if (Processes.Which("ld.lld") != null) a.Add("-fuse-ld=lld");
        return a;
    }

    /// <summary>The flags that choose a platform other than this one.</summary>
    private static List<string> Platform(BuildOptions o) => o.Wasm ? Wasi() : o.ForWindows ? MinGW(o) : [];

    // The same headers and libraries on every system: those of MinGW-w64, which need no Visual Studio.
    private static List<string> MinGW(BuildOptions o)
    {
        var arch = OperatingSystem.IsWindows() && RuntimeInformation.OSArchitecture == Architecture.Arm64 ? "aarch64" : "x86_64";
        if (!OperatingSystem.IsWindows() && Processes.Which(arch + "-w64-mingw32-gcc") == null && !Directory.Exists($"/usr/{arch}-w64-mingw32"))
            throw new CliError("builds for Windows need MinGW-w64: " + (OperatingSystem.IsMacOS() ? "brew install mingw-w64" : "on Debian and Ubuntu, sudo apt install mingw-w64 lld"), 1);
        if (o.Sanitize != null && !OperatingSystem.IsWindows()) throw new CliError("the sanitizers cannot check a Windows program from another system");
        return [$"--target={arch}-w64-mingw32"];
    }

    private static List<string> Wasi()
    {
        if (Environment.GetEnvironmentVariable("WASI_SDK_PATH") is { Length: > 0 } sdk) return ["--target=wasm32-wasi", "--sysroot=" + Path.Combine(sdk, "share", "wasi-sysroot")];
        if (Directory.Exists("/usr/include/wasm32-wasi")) return ["--target=wasm32-wasi", "--sysroot=/usr", "-I/usr/include/wasm32-wasi", "-L/usr/lib/wasm32-wasi"];
        throw new CliError("WebAssembly builds need the WASI SDK: set WASI_SDK_PATH, or on Debian and Ubuntu install wasi-libc, libclang-rt-18-dev-wasm32 and binaryen", 1);
    }

    /// <summary>Compiles and links; `more` are C files of this program alone. Returns what the compiler printed when it fails.</summary>
    public static string? Compile(string cfile, string output, BuildOptions o, List<string>? more = null)
    {
        Clean();
        var flags = CompileFlags(o);
        // The runtime rarely changes, so its objects are kept between builds.
        var c = File.ReadAllText(cfile);
        bool fibers = o.Wasm && (c.Contains("bs_task_start(") || c.Contains("bs_scope_spawn("));
        // With -O2, clang runs wasm-opt by itself after linking, which would inline the functions that switch stacks before
        // the Asyncify pass sees them. So clang gets -O0, and its two halves get their real level.
        if (fibers) flags.AddRange(["-DBS_FIBERS", .. o.Release ? ["-O0", "-Xclang", "-O2"] : Array.Empty<string>()]);
        var vendor = c.Contains("bscrypto_") || c.Contains("bstls_");
        if (vendor) flags.AddRange(Vendor.Includes(RuntimeDir));
        var sqlite = c.Contains("bsql_");
        if (sqlite) flags.Add("-I" + Path.Combine(RuntimeDir, "vendor", "sqlite"));
        var sources = Directory.EnumerateFiles(RuntimeDir, "*.c").Where(f => Used(Path.GetFileNameWithoutExtension(f))).Order(StringComparer.Ordinal).ToList();
        var (objects, error) = Objects(flags, [.. sources.Select(f => (f, (string?)null))]);
        if (error != null) return error;
        // Without optimisation the program is compiled in parts, and only those that changed.
        List<string> parts = [cfile];
        if (!o.Release && !o.KeepC)
        {
            (parts, error) = Objects(flags, [.. Shards.Split(c).Select(t => ("part", (string?)t))]);
            if (error != null) return error;
        }
        if (vendor) objects.AddRange(Vendor.Objects(RuntimeDir, Platform(o)));

        if (sqlite) objects.AddRange(Vendor.Sqlite(RuntimeDir, Platform(o)));

        // bsrt.c and bstask.c always; NAME.c when the program calls its functions: `bs_NAME_...`, or `bsNAME_...` for files that begin with bs.
        // TLS builds on cryptography; that and SQLite build on bsio.
        bool Used(string name) => name is "bsrt" or "bstask" || name == "perf" && o.Measure != Measure.None || c.Contains(name.StartsWith("bs") ? name.Split('_')[0] + "_" : $"bs_{name}_") || vendor && name.Split('_')[0] is ("bscrypto" or "bsio") || sqlite && name == "bsio";

        var (code, _, err) = Processes.Capture(Compiler, [.. flags, .. parts, .. more ?? [], .. objects, "-o", output, .. LinkFlags(o), .. fibers && o.Release ? ["-Wl,-O2,--lto-O2"] : o is { Wasm: true, Release: true, Measure: Measure.None } ? ["-Wl,--strip-debug"] : Array.Empty<string>(), .. Libraries()]);
        return code != 0 ? err : fibers ? Asyncify(output, o.Release) : null;

        IEnumerable<string> Libraries()
        {
            if (o.ForWindows) foreach (var l in new[] { "ws2_32", "bcrypt", "userenv", "shell32", "advapi32", "user32", "gdi32", "ole32", "oleaut32" }) yield return "-l" + l;
            if (more != null && OperatingSystem.IsLinux()) yield return "-ldl";
            if (o.Wasm || o.ForWindows || !c.Contains("bs_win_")) yield break;
            if (OperatingSystem.IsMacOS()) { yield return "-framework"; yield return "Cocoa"; }
        }
    }

    /// <summary>Lets the program suspend a stack and resume another, which is how tasks take turns on WebAssembly.</summary>
    private static string? Asyncify(string file, bool release)
    {
        var tool = Processes.Which("wasm-opt") ?? throw new CliError("programs with tasks need wasm-opt to run on WebAssembly: install binaryen", 1);
        var (code, _, err) = Processes.Capture(tool, ["--asyncify", .. release ? new[] { "-O2", "--strip-debug" } : ["-g"], "--enable-bulk-memory", "--enable-sign-ext", "--enable-mutable-globals", "--enable-nontrapping-float-to-int", file, "-o", file]);
        return code == 0 ? null : err;
    }

    /// <summary>Compiles C files, or C texts, to objects that later builds find in the cache.</summary>
    private static (List<string> Objects, string? Error) Objects(List<string> flags, List<(string Name, string? Text)> sources)
    {
        var h = new Sha256();
        var cc = new FileInfo(Compiler);
        h.AppendData(Encoding.UTF8.GetBytes(string.Join('\0', flags) + $"\0{cc.FullName}\0{(cc.ResolveLinkTarget(true) ?? cc).LastWriteTimeUtc.Ticks}"));
        foreach (var f in Directory.EnumerateFiles(RuntimeDir, "*", SearchOption.AllDirectories).Where(f => Path.GetRelativePath(RuntimeDir, f).Replace('\\', '/') is var r && !r.StartsWith("vendor/") && !r.StartsWith("dotnet/") && (r.Contains('/') || !r.EndsWith(".c"))).Order(StringComparer.Ordinal)) h.AppendData(File.ReadAllBytes(f));
        var common = h.Finish();
        var runtime = Folder("runtime");
        var program = Folder("objects");
        var errors = new string?[sources.Count];
        var objects = new string[sources.Count];
        Parallel.For(0, sources.Count, i =>
        {
            var (source, text) = sources[i];
            var key = Convert.ToHexStringLower(Sha256.HashData([.. common, .. text is null ? File.ReadAllBytes(source) : Encoding.UTF8.GetBytes(text)]))[..24];
            objects[i] = Path.Combine(text is null ? runtime : program, $"{Path.GetFileNameWithoutExtension(source)}-{key}.o");
            if (File.Exists(objects[i])) { if (text != null) Touch(objects[i]); return; }
            var temp = objects[i] + "." + Guid.NewGuid().ToString("N")[..8];
            if (text != null) File.WriteAllText(source = temp + ".c", text);
            var cocoa = OperatingSystem.IsMacOS() && !flags.Any(f => f.StartsWith("--target=")) && Path.GetFileName(source) == "win.c";
            // The fonts come in through assembly, which only finds its files in this step, and not when the linker optimises.
            var now = Path.GetFileName(source) == "gfx.c" && flags.Contains("-flto") ? ["-fno-lto"] : Array.Empty<string>();
            var (code, _, err) = Processes.Capture(Compiler, [.. flags, .. now, "-ffunction-sections", .. cocoa ? ["-x", "objective-c"] : Array.Empty<string>(), "-c", source, "-o", temp]);
            if (text != null) File.Delete(source);
            if (code != 0) { errors[i] = err; return; }
            File.Move(temp, objects[i], true);
        });
        return ([.. objects], errors.FirstOrDefault(e => e != null));

        static string Folder(string name) => Directory.CreateDirectory(Path.Combine(PackageCache.Root, name)).FullName;
        // Objects that no build has used for two weeks are deleted; see Clean.
        static void Touch(string file) { try { if (File.GetLastWriteTimeUtc(file) < DateTime.UtcNow.AddDays(-1)) File.SetLastWriteTimeUtc(file, DateTime.UtcNow); } catch (IOException) { } }
    }

    /// <summary>Once a day, removes what no build has used for two weeks from the parts of the cache that every change adds to.</summary>
    internal static void Clean()
    {
        var mark = Path.Combine(PackageCache.Root, "cleaned");
        if (File.Exists(mark) && File.GetLastWriteTimeUtc(mark) > DateTime.UtcNow.AddDays(-1)) return;
        try
        {
            Directory.CreateDirectory(PackageCache.Root);
            File.WriteAllText(mark, "");
            foreach (var part in new[] { "objects", "programs" })
                if (Path.Combine(PackageCache.Root, part) is var dir && Directory.Exists(dir))
                    foreach (var f in Directory.EnumerateFiles(dir)) if (File.GetLastWriteTimeUtc(f) < DateTime.UtcNow.AddDays(-14)) File.Delete(f);
        }
        catch (Exception x) when (x is IOException or UnauthorizedAccessException) { }
    }
}
