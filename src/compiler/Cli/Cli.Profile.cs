using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace BSharp;

public static partial class Cli
{
    private const string ProfileHelp = """
          --alloc              show where memory is allocated instead of where time goes
          --live               with --alloc, only what was still allocated at the end
          --lines              count by source line, not by function
          --callers TEXT       show who calls the functions whose name contains TEXT
          --asm TEXT           show the machine code of those functions
          --folded FILE        write folded stacks, for flame graph viewers
          --rate N             samples per second (default 1000)
          --top N              rows to show (default 25)
          -p, --package NAME   choose one package of a workspace

        The program is optimised as with --release. Its output stays on the screen.
        """;

    /// <summary>One place in the program: a function and the line being run in it.</summary>
    private sealed record Frame(string Function, string File, int Line, string Symbol);
    /// <summary>A call stack, innermost first, and how much it weighs.</summary>
    private sealed record Stack(List<Frame> Frames, long Weight, long Count);

    private static int Profile(string[] args)
    {
        var a = new Arguments(args, ["--alloc", "--live", "--lines", "--offline", "--locked"], [.. s_targetValues, "--callers", "--asm", "--folded", "--rate", "--top"]);
        if (a.Has("--live") && !a.Has("--alloc")) throw new CliError("--live goes with --alloc");
        var t = Select(a);
        Analysis? program;
        if (t.Files is { } files)
        {
            program = Analysis.Run(Projects.Trees(files), false);
            foreach (var d in program.Diagnostics) Console.Error.WriteLine(Driver.Render(d));
            if (program.HasErrors) return 1;
        }
        else
        {
            var programs = t.Units.Where(u => u.Sources.Count > 0 && Projects.IsProgram(Projects.Trees(u.Sources))).ToList();
            if (programs.Count > 1) throw new CliError("the workspace has more than one program; choose one with -p");
            if (programs is not [var unit]) throw new CliError("there is no program to profile");
            program = Check(t.Project!, unit, unit.Sources, false);
            if (program is null) return 1;
        }
        if (program.Main is null) throw new CliError("there is no program to profile: no file has top-level statements or a `Main`");

        var dir = Directory.CreateTempSubdirectory("bsharp").FullName;
        try
        {
            var o = new BuildOptions(NativeToolchain.Executable(Path.Combine(dir, "program")), Release: true, Measure: a.Has("--alloc") ? Measure.Allocations : Measure.Profile);
            if (!Driver.Emit(program, o, Console.Error)) return 1;
            var names = File.ReadAllLines(o.Output + ".names").Select(l => l.Split('\t')).ToDictionary(p => p[0], p => p[1]);
            if (a.Get("--asm") is { } wanted) return Assembly(o.Output, names, wanted);

            var data = Path.Combine(dir, "profile.txt");
            int code = Launch(o.Output, o, a.Rest, new Dictionary<string, string> { ["BSHARP_PROFILE"] = a.Has("--alloc") ? "alloc" : a.Number("--rate", 1000).ToString(), ["BSHARP_PROFILE_OUT"] = data });
            if (!File.Exists(data)) throw new CliError($"the program ended with code {code} before it could write its profile", 1);
            var stacks = ReadStacks(data, o.Output, names, a.Has("--live"));
            if (a.Get("--folded") is { } folded)
                File.WriteAllLines(folded, stacks.GroupBy(s => string.Join(';', s.Frames.AsEnumerable().Reverse().Select(f => f.Function.Replace(';', ',')))).Select(g => $"{g.Key} {g.Sum(s => s.Weight)}"));
            Report(stacks, a);
            if (code != 0) Console.WriteLine($"the program ended with code {code}");
            return 0;
        }
        finally { Directory.Delete(dir, true); }
    }

    private static List<Stack> ReadStacks(string data, string program, Dictionary<string, string> names, bool live)
    {
        var raw = new List<(string[] Pcs, long Weight, long Count)>();
        foreach (var line in File.ReadLines(data))
        {
            var p = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (p[0] == "sample") raw.Add((p[1..], 1, 1));
            else if (p[0] == "site") { long bytes = long.Parse(p[live ? 4 : 2]), count = long.Parse(p[live ? 3 : 1]); if (count > 0) raw.Add((p[5..], bytes, count)); }
            else if (p[0] == "lost" && p[1] != "0") Console.WriteLine($"the program ran for so long that {p[1]} samples were dropped; use a smaller --rate");
        }
        var frames = Symbolize(program, [.. raw.SelectMany(r => r.Pcs).Where(p => p[0] != '@').Distinct()], names);
        return [.. raw.GroupBy(r => string.Join(' ', r.Pcs)).Select(g =>
        {
            var list = g.First().Pcs.SelectMany(p => p[0] == '@' ? [new Frame(p[1..], "", 0, p[1..])] : frames[p]).ToList();
            if (list.Count == 0) list.Add(new("?", "", 0, "?"));
            // The allocator's own frames say nothing about who asked for the memory.
            while (list.Count > 1 && (list[0].Symbol.StartsWith("bs_perf_") || list[0].Symbol is "note" or "find_site" or "bs_alloc" or "bs_alloc_raw" or "bs_realloc" or "bs_array")) list.RemoveAt(0);
            return new Stack(list, g.Sum(x => x.Weight), g.Sum(x => x.Count));
        })];
    }
    private static bool IsRuntime(Frame f) => f.Symbol.StartsWith("bs_") || f.File == "";

    private static Dictionary<string, List<Frame>> Symbolize(string program, List<string> addresses, Dictionary<string, string> names)
    {
        var r = addresses.ToDictionary(a => a, _ => new List<Frame>());
        if (addresses.Count == 0) return r;
        var list = Path.Combine(Path.GetDirectoryName(program)!, "addresses.txt");
        Frame Make(string symbol, string file, int line)
        {
            symbol = symbol.TrimStart('_') is var s && names.ContainsKey(s) ? s : symbol;
            // The compiler may clone a function and add a suffix.
            var known = names.GetValueOrDefault(symbol) ?? names.GetValueOrDefault(symbol.Split('.')[0]) ?? symbol;
            return new(known, file is "??" or "" ? "" : Projects.Display(Path.GetFullPath(file)), line, symbol);
        }
        if ((Processes.Which("llvm-symbolizer") ?? Beside("llvm-symbolizer")) is { } llvm)
        {
            File.WriteAllLines(list, addresses.Select(a => "0x" + a));
            var (code, text, error) = Processes.Capture(llvm, ["--obj=" + program, "--functions=linkage", "--inlines", "--output-style=LLVM", .. OperatingSystem.IsWindows() ? ["--relative-address"] : Array.Empty<string>(), "@" + list]);
            if (code != 0) throw new CliError($"llvm-symbolizer failed: {error.Trim()}", 1);
            // For each address: pairs of lines (function, file:line:column), then an empty line.
            int at = 0;
            foreach (var block in text.Replace("\r\n", "\n").Split("\n\n", StringSplitOptions.RemoveEmptyEntries))
            {
                if (at == addresses.Count) break;
                var lines = block.Split('\n', StringSplitOptions.RemoveEmptyEntries);
                for (int i = 0; i + 1 < lines.Length; i += 2)
                    if (Regex.Match(lines[i + 1], @"^(.*):(\d+):(\d+)$") is { Success: true } m) r[addresses[at]].Add(Make(lines[i], m.Groups[1].Value, int.Parse(m.Groups[2].Value)));
                at++;
            }
        }
        else if (OperatingSystem.IsMacOS())
        {
            File.WriteAllLines(list, addresses.Select(a => "0x" + a));
            var (_, text, _) = Processes.Capture("atos", ["-o", program, "-i", "-f", list]);
            int at = 0;
            foreach (var block in text.Split("\n\n", StringSplitOptions.RemoveEmptyEntries))
            {
                if (at == addresses.Count) break;
                foreach (var l in block.Split('\n', StringSplitOptions.RemoveEmptyEntries))
                    r[addresses[at]].Add(Regex.Match(l, @"^(\S+) \(in [^)]*\)(?: \((.*):(\d+)\))?") is { Success: true } m ? Make(m.Groups[1].Value, m.Groups[2].Value, m.Groups[3].Success ? int.Parse(m.Groups[3].Value) : 0) : Make(l, "", 0));
                at++;
            }
        }
        else if (Processes.Which("addr2line") is { } gnu)
        {
            File.WriteAllLines(list, addresses.Select(a => "0x" + a));
            var (_, text, _) = Processes.Capture(gnu, ["-a", "-f", "-i", "-e", program, "@" + list]);
            List<Frame>? to = null;
            string? function = null;
            foreach (var l in text.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                if (Regex.IsMatch(l, "^0x[0-9a-f]+$")) { to = r.GetValueOrDefault(l[2..].TrimStart('0')); function = null; }
                else if (function is null) function = l;
                else { var m = Regex.Match(l, @"^(.*):(\d+|\?)"); to?.Add(Make(function, m.Groups[1].Value, int.TryParse(m.Groups[2].Value, out var n) ? n : 0)); function = null; }
            }
        }
        else throw new CliError("`bsharp profile` needs llvm-symbolizer or addr2line to read function names; install the llvm or binutils package", 1);
        foreach (var f in r.Values) if (f.Count == 0) f.Add(new("?", "", 0, "?"));
        return r;
    }

    /// <summary>A tool in the same folder as the C compiler.</summary>
    private static string? Beside(string tool)
    {
        var cc = new FileInfo(NativeToolchain.Compiler);
        var dir = Path.GetDirectoryName((cc.ResolveLinkTarget(true) ?? cc).FullName)!;
        var f = Path.Combine(dir, OperatingSystem.IsWindows() ? tool + ".exe" : tool);
        return File.Exists(f) ? f : null;
    }

    private static void Report(List<Stack> stacks, Arguments a)
    {
        bool alloc = a.Has("--alloc"), lines = a.Has("--lines");
        long total = stacks.Sum(s => s.Weight), count = stacks.Sum(s => s.Count);
        int top = a.Number("--top", 25);
        Console.WriteLine();
        if (count == 0) { Console.WriteLine(alloc ? "nothing was allocated" : "the program ended before the first sample; give it more work or raise --rate"); return; }
        Console.WriteLine(alloc ? $"{count} allocations, {Bytes(total)}{(a.Has("--live") ? " still allocated at the end" : "")}" : $"{count} samples");

        // With --lines, runtime frames count for the line of B# that called them.
        string Key(Frame f) => lines ? $"{f.File}:{f.Line}" : f.Function;
        if (a.Get("--callers") is { } text)
        {
            var hits = new Dictionary<string, (long Weight, long Count)>();
            long all = 0;
            foreach (var s in stacks)
            {
                int i = s.Frames.FindLastIndex(f => f.Function.Contains(text, StringComparison.OrdinalIgnoreCase));
                if (i < 0) continue;
                all += s.Weight;
                var key = $"{s.Frames[i].Function} <- {string.Join(" <- ", s.Frames.Skip(i + 1).Take(3).Select(f => f.Line > 0 ? $"{f.Function}:{f.Line}" : f.Function))}";
                var h = hits.GetValueOrDefault(key);
                hits[key] = (h.Weight + s.Weight, h.Count + s.Count);
            }
            if (hits.Count == 0) throw new CliError($"no function with `{text}` in its name was {(alloc ? "allocating" : "running")}", 1);
            Console.WriteLine($"{Percent(all, total)} in functions that match `{text}`\n");
            foreach (var (k, h) in hits.OrderByDescending(h => h.Value.Weight).Take(top)) Console.WriteLine($"{Percent(h.Weight, total),7}  {k}");
            return;
        }

        var own = new Dictionary<string, (long Weight, long Count, Frame At)>();
        var with = new Dictionary<string, long>();
        foreach (var s in stacks)
        {
            var leaf = lines ? s.Frames.Find(f => !IsRuntime(f) && f.File.EndsWith(".bs")) ?? s.Frames[0] : s.Frames[0];
            var o = own.GetValueOrDefault(Key(leaf));
            own[Key(leaf)] = (o.Weight + s.Weight, o.Count + s.Count, o.At ?? leaf);
            // Recursion counts once for each stack.
            foreach (var k in s.Frames.Select(Key).Distinct()) with[k] = with.GetValueOrDefault(k) + s.Weight;
        }
        var rows = with.Select(w => (w.Key, Own: own.GetValueOrDefault(w.Key), With: w.Value)).Where(r => r.Key is not ("main" or ":0" or "mainCRTStartup" or "__tmainCRTStartup") && !r.Key.StartsWith("libc_start") && !r.Key.StartsWith("__libc_start"))
            .Where(r => !lines || r.Own.At != null).OrderByDescending(r => r.Own.Weight).ThenByDescending(r => r.With).Take(top).ToList();
        Console.WriteLine(alloc ? $"\n{"own",7} {"total",7} {"count",10} {"bytes",10}  {(lines ? "line" : "function")}" : $"\n{"own",7} {"total",7}  {(lines ? "line" : "function")}");
        var texts = new Dictionary<string, string[]>();
        foreach (var r in rows)
        {
            var label = r.Key;
            if (lines && r.Own.At is { File.Length: > 0 } f)
            {
                if (!texts.TryGetValue(f.File, out var src)) texts[f.File] = src = File.Exists(f.File) ? File.ReadAllLines(f.File) : [];
                if (f.Line > 0 && f.Line <= src.Length) label += "  " + src[f.Line - 1].Trim();
            }
            Console.WriteLine($"{Percent(r.Own.Weight, total),7} {Percent(r.With, total),7}{(alloc ? $" {r.Own.Count,10} {Bytes(r.Own.Weight),10}" : "")}  {label}");
        }
    }

    private static string Percent(long part, long all) => string.Create(CultureInfo.InvariantCulture, $"{(all == 0 ? 0 : 100.0 * part / all):0.0}%");
    private static string Bytes(long n) => string.Create(CultureInfo.InvariantCulture, $"{(n < 10_000 ? n : n < 10_000_000 ? n / 1024.0 : n / 1048576.0):0.#} {(n < 10_000 ? "B" : n < 10_000_000 ? "KiB" : "MiB")}");

    private static int Assembly(string program, Dictionary<string, string> names, string wanted)
    {
        var chosen = names.Where(n => n.Value.Contains(wanted, StringComparison.OrdinalIgnoreCase)).ToList();
        if (chosen.Count == 0) throw new CliError($"no function has `{wanted}` in its name", 1);
        var tool = Processes.Which("llvm-objdump") ?? Beside("llvm-objdump") ?? Processes.Which("objdump") ?? throw new CliError("`--asm` needs llvm-objdump or objdump", 1);
        var (code, text, error) = Processes.Capture(tool, ["-d", "--no-show-raw-insn", "-l", program]);
        if (code != 0) throw new CliError($"objdump failed: {error.Trim()}", 1);
        bool show = false, any = false;
        foreach (var l in text.Split('\n'))
        {
            if (Regex.Match(l, @"^[0-9a-f]+ <_?([^>]+)>:") is { Success: true } m)
            {
                var symbol = m.Groups[1].Value.Split('.')[0];
                show = chosen.Exists(c => c.Key == symbol);
                if (show) Console.WriteLine($"{(any ? "\n" : "")}{names[symbol]}:");
                any |= show;
            }
            else if (show && l.Trim() != "") Console.WriteLine(l.StartsWith(';') && l.EndsWith("():") ? "" : l);
        }
        if (!any) Console.WriteLine("those functions were inlined into their callers, so they have no code of their own");
        return 0;
    }
}
