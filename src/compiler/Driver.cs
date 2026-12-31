using Microsoft.CodeAnalysis;

namespace BSharp;

/// <summary>What one build produces.</summary>
public sealed record BuildOptions(string Output, bool Release = false, bool Wasm = false, bool Tests = false, bool KeepC = false, string? Sanitize = null, Measure Measure = Measure.None, bool Web = false, bool Windows = false, bool DebugMap = false, string? Cpu = null)
{
    /// <summary>Whether the program is for Windows, built there or from another system.</summary>
    public bool ForWindows => Windows || OperatingSystem.IsWindows() && !Wasm;
}

/// <summary>Extra support compiled into the program.</summary>
public enum Measure { None, Benchmark, Profile, Allocations }

public static class Driver
{
    private static readonly bool s_times = Environment.GetEnvironmentVariable("BSHARP_TIMES") == "1";
    private static readonly System.Diagnostics.Stopwatch s_clock = System.Diagnostics.Stopwatch.StartNew();
    /// <summary>With BSHARP_TIMES=1, says how long each step took.</summary>
    internal static void Step(string name)
    {
        if (!s_times) return;
        Console.Error.WriteLine($"{(DateTime.Now - System.Diagnostics.Process.GetCurrentProcess().StartTime).TotalMilliseconds,6:0} ms at the end of `{name}`: {s_clock.ElapsedMilliseconds} ms");
        s_clock.Restart();
    }

    public static bool Build(IReadOnlyList<string> files, BuildOptions o, bool checkOnly, TextWriter log, Func<string, IReadOnlyList<(string Row, string Entry)>, bool>? wanted = null)
    {
        var trees = files.AsParallel().AsOrdered().Select(f => Frontend.Parse(File.ReadAllText(f), f)).ToList();
        Step("parse");
        var program = Analysis.Run(trees, o.Tests);
        if (o.KeepC && program.Dotnet is { } shown) File.WriteAllText(o.Output + ".dotnet.bs", shown.Tree.ToString());
        foreach (var d in program.Diagnostics) log.WriteLine(Render(d));
        if (program.HasErrors) return false;
        return checkOnly || Emit(program, o, log, wanted);
    }

    /// <summary>Generates C for a checked program and compiles it.</summary>
    /// <param name="wanted">Sees the generated tests before the C compiler runs, and may say it is not needed.</param>
    public static bool Emit(Analysis program, BuildOptions o, TextWriter log, Func<string, IReadOnlyList<(string Row, string Entry)>, bool>? wanted = null)
    {
        if (o.Windows && !OperatingSystem.IsWindows() && program.Dotnet != null) { log.WriteLine("error: programs that use .NET libraries can be built for Windows only on Windows"); return false; }
        if (o.Wasm && program.Dotnet != null) { log.WriteLine("error: .NET libraries need the .NET runtime, which WebAssembly programs cannot host"); return false; }
        var gen = new CGen(program.Body, program.Late, !o.Release || o.Measure >= Measure.Profile);
        string c;
        if (o.Tests) c = gen.Tests(program.Tests);
        else
        {
            if (program.Main is null) { log.WriteLine("error: the program has no entry point"); return false; }
            c = gen.Program(program.Main);
        }
        Step("generate");
        foreach (var d in program.Late) log.WriteLine(Render(d));
        foreach (var e in gen.Errors.Distinct()) log.WriteLine("error: " + e);
        if (gen.Errors.Count > 0 || program.Late.Count > 0) return false;

        if (wanted != null && !wanted(c, gen.TestEntries)) return true;

        if (o.DebugMap)
        {
            c += gen.LayoutChecks();
            File.WriteAllText(o.Output + ".bsdbg", gen.DebugMap());
        }
        if (o.Web) Directory.CreateDirectory(o.Output);
        var target = o.Web ? WebBundle.Program(o.Output) : o.Output;
        var cfile = target + ".c";
        File.WriteAllText(cfile, c);
        if (NativeToolchain.Compile(cfile, target, o, program.Dotnet?.Write(o.Output)) is { } err) { log.WriteLine("internal error: the C compiler rejected the generated code\n" + err); return false; }
        Step("C compiler");
        if (o.Measure >= Measure.Profile) File.WriteAllLines(o.Output + ".names", gen.FunctionNames.Select(n => $"{n.C}\t{n.Name}"));
        if (!o.KeepC) { File.Delete(cfile); if (program.Dotnet != null) File.Delete(Path.Combine(o.Output + ".dotnet", "stubs.c")); }
        if (o.Web) WebBundle.WritePage(o.Output);
        return true;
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
