using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace BSharp.Tools;

/// <summary>A request the debugger could not answer.</summary>
public sealed class DebugError(string message) : Exception(message);

/// <summary>
/// The native debugger underneath: `lldb-dap`, which LLVM and Xcode ship for every platform B# targets.
/// Only requests that every version since 18 understands are sent.
/// </summary>
internal sealed partial class Backend : IDisposable
{
    private readonly Process _process;
    private readonly MessageStream _stream;
    private readonly ConcurrentDictionary<int, TaskCompletionSource<JsonObject>> _waiting = new();
    private int _seq;
    private volatile bool _closed;

    /// <param name="incoming">Receives events and reverse requests, from a reader thread.</param>
    public Backend(Action<JsonObject> incoming, Action closed)
    {
        var info = new ProcessStartInfo(Find()) { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = System.Text.Encoding.UTF8, StandardErrorEncoding = System.Text.Encoding.UTF8 };
        _process = Process.Start(info)!;
        _process.ErrorDataReceived += (_, _) => { };
        _process.BeginErrorReadLine();
        _stream = new MessageStream(_process.StandardOutput.BaseStream, _process.StandardInput.BaseStream);
        new Thread(() =>
        {
            try
            {
                while (_stream.Read() is { } m)
                {
                    if (m.Str("type") == "response" && m.Int("request_seq") is { } id) { if (_waiting.TryRemove(id, out var t)) t.TrySetResult(m); }
                    else incoming(m);
                }
            }
            catch (IOException) { }
            _closed = true;
            foreach (var t in _waiting.Values) t.TrySetException(new DebugError("the debugger stopped"));
            closed();
        }) { IsBackground = true, Name = "lldb" }.Start();
    }

    private static string Find()
    {
        if (Environment.GetEnvironmentVariable("BSHARP_LLDB_DAP") is { Length: > 0 } set) return set;
        var exe = OperatingSystem.IsWindows() ? ".exe" : "";
        var dirs = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries).ToList();
        if (OperatingSystem.IsWindows()) dirs.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "LLVM", "bin"));
        if (OperatingSystem.IsMacOS()) dirs.AddRange(["/Library/Developer/CommandLineTools/usr/bin", "/Applications/Xcode.app/Contents/Developer/usr/bin", "/opt/homebrew/opt/llvm/bin"]);
        string[] names = ["lldb-dap", .. Enumerable.Range(18, 13).Reverse().Select(v => "lldb-dap-" + v)];
        foreach (var n in names) foreach (var d in dirs) if (File.Exists(Path.Combine(d, n + exe))) return Path.Combine(d, n + exe);
        if (Directory.Exists("/usr/lib"))
            foreach (var d in Directory.EnumerateDirectories("/usr/lib", "llvm-*").OrderDescending()) if (File.Exists(Path.Combine(d, "bin", "lldb-dap"))) return Path.Combine(d, "bin", "lldb-dap");
        throw new DebugError("lldb-dap was not found. Install LLDB 18 or newer (Ubuntu: `apt install lldb`; macOS: `xcode-select --install`; Windows: the LLVM installer) or set BSHARP_LLDB_DAP.");
    }

    public Task<JsonObject> Send(string command, JsonObject? arguments = null)
    {
        var done = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        int id = Interlocked.Increment(ref _seq);
        _waiting[id] = done;
        if (_closed) throw new DebugError("the debugger stopped");
        try { _stream.Write(new JsonObject { ["seq"] = id, ["type"] = "request", ["command"] = command, ["arguments"] = arguments ?? [] }); }
        catch (IOException) { throw new DebugError("the debugger stopped"); }
        return done.Task;
    }

    /// <summary>Sends a request and waits for the body of its answer.</summary>
    public JsonNode? Call(string command, JsonObject? arguments = null)
    {
        var task = Send(command, arguments);
        if (!task.Wait(TimeSpan.FromSeconds(30))) throw new DebugError($"the debugger did not answer `{command}`");
        var r = task.Result;
        if (!r.Flag("success")) throw new DebugError(r.At("body", "error").Str("format") ?? r.Str("message") ?? $"`{command}` failed");
        return r["body"];
    }

    /// <summary>Answers a reverse request, such as runInTerminal.</summary>
    public void Respond(JsonObject response) { response["seq"] = Interlocked.Increment(ref _seq); _stream.Write(response); }

    /// <summary>Output of an LLDB command, run in a frame when one is given.</summary>
    public string Command(string command, int? frame = null)
    {
        if (frame is { } f) Select(f);
        var text = Call("evaluate", new JsonObject { ["expression"] = "`" + command, ["context"] = "repl" }).Str("result") ?? "";
        // The first line may echo the command.
        return text.StartsWith("(lldb)") ? text[(text.IndexOf('\n') + 1)..] : text;
    }

    private readonly Dictionary<int, (long Thread, int Index)> _frames = [];
    private int? _selected;

    /// <summary>The frames of a stopped thread, innermost first.</summary>
    public List<JsonNode> Stack(int thread)
    {
        var frames = Call("stackTrace", new JsonObject { ["threadId"] = thread, ["startFrame"] = 0, ["levels"] = 1000 }).At("stackFrames").Items().ToList();
        foreach (var (i, f) in frames.Index()) if (f.Int("id") is { } id) _frames[id] = (thread, i);
        return frames;
    }

    /// <summary>Makes LLDB's commands work on a frame: the adapter only does that for its own requests.</summary>
    private void Select(int frame)
    {
        if (_selected == frame || !_frames.TryGetValue(frame, out var at)) return;
        // LLDB numbers threads itself; `tid` is the id used in the protocol.
        foreach (Match m in ThreadLine().Matches(Command("thread list")))
            if ((long)(ulong.TryParse(m.Groups[2].ValueSpan, NumberStyles.HexNumber, null, out var hex) ? hex : 0) == at.Thread || long.TryParse(m.Groups[2].ValueSpan, out var tid) && tid == at.Thread)
                Command("thread select " + m.Groups[1].Value);
        Command("frame select " + at.Index);
        _selected = frame;
    }
    [GeneratedRegex(@"thread #(\d+): tid = (?:0x)?([0-9a-fA-F]+)")] private static partial Regex ThreadLine();

    /// <summary>
    /// Leaves each breakpoint one address per function, the first. The code of one line can be several blocks,
    /// and stopping in each would stop many times on the same line.
    /// </summary>
    public void StopOncePerLine(IEnumerable<int> breakpoints)
    {
        var ids = string.Join(' ', breakpoints);
        if (ids.Length == 0) return;
        var locations = new List<(string Id, string Function, ulong Address)>();
        string id = "", function = "";
        foreach (var line in Command("breakpoint list --verbose " + ids).Split('\n', StringSplitOptions.TrimEntries))
        {
            if (LocationId().Match(line) is { Success: true } m) (id, function) = (m.Groups[1].Value, "");
            else if (line.StartsWith("function = ")) function = line;
            else if (line.StartsWith("address = ") && id.Length > 0 && ulong.TryParse(line[(line.LastIndexOf("0x") + 2)..].TrimEnd(']'), NumberStyles.HexNumber, null, out var at)) locations.Add((id, id.Split('.')[0] + function, at));
        }
        var extra = locations.GroupBy(l => l.Function).SelectMany(g => g.OrderBy(l => l.Address).Skip(1)).Select(l => l.Id).ToList();
        if (extra.Count > 0) Command("breakpoint disable " + string.Join(' ', extra));
    }
    [GeneratedRegex(@"^(\d+\.\d+):")] private static partial Regex LocationId();

    // ---- memory ----

    private readonly Dictionary<(ulong, int), byte[]> _memory = [];
    private readonly Dictionary<ulong, string> _symbols = [];
    private readonly Dictionary<string, ulong> _addresses = [];

    /// <summary>Forgets what was read: the program ran.</summary>
    public void Invalidate() { _memory.Clear(); _frames.Clear(); _selected = null; }

    public byte[] Read(ulong address, int count)
    {
        if (count <= 0) return [];
        if (_memory.TryGetValue((address, count), out var known)) return known;
        if (address < 4096) throw new DebugError("the address is not valid");
        var text = Command($"memory read --size 1 --format x --count {count} --num-per-line 32 --force 0x{address:x}");
        var bytes = new byte[count];
        int n = 0;
        foreach (var line in text.Split('\n'))
        {
            int colon = line.IndexOf(": ", StringComparison.Ordinal);
            if (!line.StartsWith("0x") || colon < 0) continue;
            foreach (var part in line[(colon + 2)..].Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                if (n == count || !part.StartsWith("0x") || !byte.TryParse(part.AsSpan(2), NumberStyles.HexNumber, null, out var b)) break;
                bytes[n++] = b;
            }
        }
        if (n < count) throw new DebugError($"cannot read memory at 0x{address:x}");
        return _memory[(address, count)] = bytes;
    }

    public void Write(ulong address, byte[] bytes)
    {
        var r = Command($"memory write --size 1 0x{address:x} {string.Join(' ', bytes.Select(b => "0x" + b.ToString("x2")))}");
        if (r.Contains("error:")) throw new DebugError(r.Trim());
        _memory.Clear();
    }

    public ulong Pointer(ulong address) => BitConverter.ToUInt64(Read(address, 8));

    /// <summary>Name of the function or global at an address.</summary>
    public string Symbol(ulong address)
    {
        if (_symbols.TryGetValue(address, out var s)) return s;
        var m = Summary().Match(Command($"image lookup --address 0x{address:x}"));
        return _symbols[address] = m.Success ? m.Groups[1].Value : "";
    }
    [GeneratedRegex(@"Summary: .*?`([\w$]+)")] private static partial Regex Summary();

    /// <summary>Addresses of a frame's variables.</summary>
    public Dictionary<string, ulong> Locals(int frame, IReadOnlyCollection<string> names)
    {
        var r = new Dictionary<string, ulong>();
        if (names.Count == 0) return r;
        foreach (Match m in Location().Matches(Command("frame variable --location " + string.Join(' ', names), frame)))
            r.TryAdd(m.Groups[2].Value, ulong.Parse(m.Groups[1].ValueSpan, NumberStyles.HexNumber));
        return r;
    }
    [GeneratedRegex(@"^0x([0-9a-fA-F]+): \(.*?\) ([\w>-]+) =", RegexOptions.Multiline)] private static partial Regex Location();

    public ulong AddressOf(string global)
    {
        if (_addresses.TryGetValue(global, out var a)) return a;
        var m = Location().Match(Command("target variable --location " + global));
        if (!m.Success) throw new DebugError($"`{global}` has no address");
        return _addresses[global] = ulong.Parse(m.Groups[1].ValueSpan, NumberStyles.HexNumber);
    }

    public void Dispose()
    {
        try { if (!_process.HasExited) _process.Kill(true); } catch (InvalidOperationException) { }
        _process.Dispose();
    }
}
