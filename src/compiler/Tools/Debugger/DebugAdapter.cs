using System.Collections.Concurrent;
using System.Text;
using System.Text.Json.Nodes;
using static BSharp.Tools.DebugInfo;

namespace BSharp.Tools;

/// <summary>
/// The B# debugger: Debug Adapter Protocol over stdin and stdout. It builds the program, drives the native debugger underneath,
/// and shows functions, variables and values as B# instead of the C they became.
/// </summary>
public sealed class DebugAdapter
{
    private const string PanicFilter = "panic";
    private static readonly string[] s_panics = ["bs_panic", "bs_fail", "bs_unhandled"];

    private readonly MessageStream _client;
    private readonly BlockingCollection<Action> _work = [];
    private int _seq;
    private Backend? _backend;
    private DebugInfo? _info;
    private Inspector? _inspector;
    private string? _temporary;
    private bool _running = true, _ended, _pausing, _launched, _stopAtEntry, _attached;
    private string _entry = "";
    private bool _breakOnPanic = true;
    private JsonObject? _pendingLaunch;

    /// <summary>One breakpoint the user set, with what LLDB is not asked to decide.</summary>
    private sealed record Breakpoint(string? Condition, string? Hits, string? Log) { public int Count; }
    private readonly Dictionary<int, Breakpoint> _breakpoints = [];
    private readonly Dictionary<string, List<int>> _bySource = [];
    private readonly Dictionary<int, string> _functionBreakpoints = [];
    private List<string> _userFunctions = [];

    /// <summary>What a `variablesReference` opens, until the program runs again.</summary>
    private readonly List<Func<long, long, IEnumerable<(string Name, Value Value, string? Path)>>> _references = [];
    private readonly Dictionary<int, FrameView> _frames = [];
    private string? _panic;
    private readonly Dictionary<int, JsonNode> _forwarded = [];

    private DebugAdapter(MessageStream client) => _client = client;

    public static int Main(string[] args)
    {
        var output = Console.OpenStandardOutput();
        Console.SetOut(Console.Error);
        return new DebugAdapter(new MessageStream(Console.OpenStandardInput(), output)).Run();
    }

    private int Run()
    {
        new Thread(() =>
        {
            while (_client.Read() is { } m) _work.Add(() => Receive(m));
            _work.Add(() => _running = false);
        }) { IsBackground = true, Name = "client" }.Start();
        try
        {
            while (_running)
            {
                var action = _work.Take();
                try { action(); }
                catch (Exception e) { Output("stderr", "debugger: " + (e is DebugError ? e.Message : e.ToString()) + "\n"); }
            }
        }
        finally
        {
            _backend?.Dispose();
            if (_temporary != null) try { Directory.Delete(_temporary, true); } catch (IOException) { }
        }
        return 0;
    }

    // ---- messages ----

    private void Send(JsonObject m) { m["seq"] = Interlocked.Increment(ref _seq); _client.Write(m); }
    private void Event(string name, JsonNode? body = null) => Send(new JsonObject { ["type"] = "event", ["event"] = name, ["body"] = body ?? new JsonObject() });
    private void Output(string category, string text) => Event("output", new JsonObject { ["category"] = category, ["output"] = text });
    private void Reply(JsonObject request, JsonNode? body = null)
        => Send(new JsonObject { ["type"] = "response", ["request_seq"] = request.Int("seq"), ["command"] = request.Str("command"), ["success"] = true, ["body"] = body ?? new JsonObject() });
    private void Refuse(JsonObject request, string message)
        => Send(new JsonObject { ["type"] = "response", ["request_seq"] = request.Int("seq"), ["command"] = request.Str("command"), ["success"] = false, ["message"] = message,
            ["body"] = new JsonObject { ["error"] = new JsonObject { ["id"] = 1, ["format"] = message.Replace("{", "(").Replace("}", ")"), ["showUser"] = true } } });

    private void Receive(JsonObject m)
    {
        if (m.Str("type") == "response")
        {
            // The client's answer to a request LLDB made, such as runInTerminal.
            if (m.Int("request_seq") is { } id && _forwarded.Remove(id, out var original))
            {
                var r = (JsonObject)m.DeepClone();
                r["request_seq"] = original.DeepClone();
                Lldb.Respond(r);
            }
            return;
        }
        try { Request(m, m["arguments"]); }
        catch (DebugError e) { Refuse(m, e.Message); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Refuse(m, e.Message); }
    }

    private Backend Lldb => _backend ?? throw new DebugError("the program is not running");
    private Inspector Values => _inspector ?? throw new DebugError("the program is not running");

    private void Request(JsonObject m, JsonNode? a)
    {
        switch (m.Str("command"))
        {
            case "initialize":
                Reply(m, new JsonObject
                {
                    ["supportsConfigurationDoneRequest"] = true, ["supportsFunctionBreakpoints"] = true, ["supportsConditionalBreakpoints"] = true, ["supportsHitConditionalBreakpoints"] = true, ["supportsLogPoints"] = true,
                    ["supportsEvaluateForHovers"] = true, ["supportsSetVariable"] = true, ["supportsSetExpression"] = true, ["supportsExceptionInfoRequest"] = true, ["supportsTerminateRequest"] = true, ["supportTerminateDebuggee"] = true, ["supportsCompletionsRequest"] = true, ["supportsDelayedStackTraceLoading"] = false,
                    ["exceptionBreakpointFilters"] = new JsonArray(new JsonObject { ["filter"] = PanicFilter, ["label"] = "Panics", ["description"] = "Stop where the program ends with a panic: overflow, index out of range, a failed assertion", ["default"] = true }),
                });
                break;
            case "launch": Launch(m, a); break;
            case "attach": Attach(m, a); break;
            case "setBreakpoints": SetBreakpoints(m, a); break;
            case "setFunctionBreakpoints":
                _userFunctions = [.. a.At("breakpoints").Items().Select(b => b.Str("name") ?? "")];
                Reply(m, new JsonObject { ["breakpoints"] = FunctionBreakpoints().ToJson() });
                break;
            case "setExceptionBreakpoints":
                _breakOnPanic = a.At("filters").Items().Any(f => f.GetValue<string>() == PanicFilter);
                if (_backend != null) FunctionBreakpoints();
                Reply(m);
                break;
            case "configurationDone":
                Lldb.Call("configurationDone");
                Reply(m);
                break;
            case "threads": Reply(m, Threads()); break;
            case "stackTrace": Reply(m, StackTrace(a)); break;
            case "scopes": Reply(m, Scopes(a.Int("frameId") ?? 0)); break;
            case "variables": Reply(m, Variables(a)); break;
            case "evaluate": Reply(m, Evaluate(a)); break;
            case "setVariable": Reply(m, SetVariable(a)); break;
            case "setExpression": Reply(m, Assigned(View(a.Int("frameId")).Evaluate(a.Str("expression") ?? ""), a.Str("value") ?? "", View(a.Int("frameId")))); break;
            case "completions": Reply(m, Completions(a)); break;
            case "exceptionInfo": Reply(m, new JsonObject { ["exceptionId"] = "panic", ["description"] = _panic ?? "", ["breakMode"] = "always" }); break;
            case "continue": Resume("continue", a, m, new JsonObject { ["allThreadsContinued"] = true }); break;
            case "next" or "stepIn" or "stepOut": Resume(m.Str("command")!, a, m, null); break;
            case "pause": _pausing = true; Lldb.Call("pause", (JsonObject?)a?.DeepClone()); Reply(m); break;
            case "terminate": End(true); Reply(m); break;
            case "disconnect":
                End(a is JsonObject o && o.ContainsKey("terminateDebuggee") ? a.Flag("terminateDebuggee") : !_attached);
                Reply(m);
                _running = false;
                break;
            default: Refuse(m, $"`{m.Str("command")}` is not supported"); break;
        }
    }

    // ---- start and end ----

    private void Launch(JsonObject m, JsonNode? a)
    {
        var program = a.Str("program") ?? throw new DebugError("`program` is missing: give a .bs file, a folder or a program built with `bsharp build`");
        var cwd = a.Str("cwd") is { Length: > 0 } c ? c : Directory.GetCurrentDirectory();
        program = Path.GetFullPath(program, cwd);
        var test = a.Str("test");
        var environment = new JsonArray("BSHARP_FLUSH=1");
        if (program.EndsWith(".bs", StringComparison.OrdinalIgnoreCase) || Directory.Exists(program)) program = Build(program, test != null);
        if (test != null) environment.Add((JsonNode)("BSHARP_DEBUG_TEST=" + test));
        if (a.At("env") is JsonObject env) foreach (var (k, v) in env) environment.Add((JsonNode)$"{k}={v}");
        if (!File.Exists(program)) throw new DebugError($"`{program}` does not exist");
        _stopAtEntry = a.Flag("stopOnEntry");
        Start(program, a.At("justMyCode") is null || a.Flag("justMyCode"));
        _entry = _info!.Functions.Values.FirstOrDefault(f => test != null ? f.Name == "test " + Inspector.Constant(test) : f.Name == "program" || f.Name.EndsWith(".Main"))?.C ?? "";
        var launch = new JsonObject { ["program"] = program, ["args"] = a.At("args")?.DeepClone() ?? new JsonArray(), ["cwd"] = cwd, ["env"] = environment, ["stopOnEntry"] = false, ["initCommands"] = InitCommands(a) };
        if (a.Str("console") is "integratedTerminal" or "externalTerminal") launch["runInTerminal"] = true;
        Begin("launch", launch, m);
    }

    private void Attach(JsonObject m, JsonNode? a)
    {
        var program = a.Str("program") ?? throw new DebugError("`program` is missing: give the path of the running program");
        if (a.Int("pid") is not { } pid) throw new DebugError("`pid` is missing");
        _attached = true;
        Start(Path.GetFullPath(program), a.At("justMyCode") is null || a.Flag("justMyCode"));
        Begin("attach", new JsonObject { ["program"] = Path.GetFullPath(program), ["pid"] = pid, ["initCommands"] = InitCommands(a) }, m);
    }

    private string _avoid = "";
    private JsonArray InitCommands(JsonNode? a) => new([.. a.At("initCommands").Items().Select(c => c.DeepClone()), (JsonNode)("settings set target.process.thread.step-avoid-regexp " + _avoid)]);

    private void Start(string program, bool justMyCode)
    {
        var map = program + ".bsdbg";
        if (!File.Exists(map)) throw new DebugError($"`{map}` does not exist: build the program with `bsharp build`, without `--release`");
        _info = new DebugInfo(map);
        // Stepping goes over the runtime and generated helpers, and over the base library unless asked.
        _avoid = "^(bs_.*|(drop|take|show|eq|req|hash|clone|cmp|odrop|bdrop|bshow|oshow)[0-9]+|drop_closure_.*" + (justMyCode ? string.Concat(_info.Functions.Values.Where(f => f.Library).Select(f => "|" + f.C)) : "") + ")$";
        _backend = new Backend(e =>
        {
            if (e.Str("event") == "stopped") { _stops.Enqueue(e["body"]); _work.Add(AllStopped); }
            else _work.Add(() => FromLldb(e));
        }, () => _work.Add(() => End(false)));
        _inspector = new Inspector(_backend, _info);
        _backend.Call("initialize", new JsonObject { ["adapterID"] = "bsharp", ["linesStartAt1"] = true, ["columnsStartAt1"] = true, ["pathFormat"] = "path", ["supportsRunInTerminalRequest"] = true });
    }

    private void Begin(string command, JsonObject arguments, JsonObject request)
    {
        _pendingLaunch = request;
        // Some versions answer only after configurationDone, so this must not wait.
        Lldb.Send(command, arguments).ContinueWith(t => _work.Add(() =>
        {
            var r = _pendingLaunch;
            _pendingLaunch = null;
            if (r is null) return;
            if (t.IsFaulted) Refuse(r, t.Exception!.InnerException!.Message);
            else if (!t.Result.Flag("success")) Refuse(r, t.Result.At("body", "error").Str("format") ?? t.Result.Str("message") ?? "the program could not be started");
            else { _launched = true; Reply(r); }
        }));
    }

    private string Build(string path, bool tests)
    {
        // A file outside a package is a program with its neighbours, as in the editor.
        IReadOnlyList<string> files = !Directory.Exists(path) && new Workspace().ProgramOf(path) is { IsLibrary: false } p ? [.. p.Documents.Select(d => d.Path)] : [path];
        _temporary = Directory.CreateTempSubdirectory("bsharp-debug").FullName;
        var output = Path.Combine(_temporary, "program" + (OperatingSystem.IsWindows() ? ".exe" : ""));
        var log = new StringWriter();
        var error = Console.Error;
        Console.SetError(log);
        try { if (Cli.BuildForDebugger(files, output, tests)) return output; }
        catch (CliError e) { throw new DebugError(e.Message); }
        finally { Console.SetError(error); }
        Output("stderr", log.ToString());
        throw new DebugError("the program does not compile; the errors are in the debug console");
    }

    private void End(bool terminate)
    {
        if (_ended) return;
        _ended = true;
        if (_backend != null)
        {
            try { _backend.Send("disconnect", new JsonObject { ["terminateDebuggee"] = terminate }).Wait(3000); }
            catch (Exception e) when (e is DebugError or AggregateException) { }
        }
        Event("terminated");
    }

    // ---- breakpoints ----

    private void SetBreakpoints(JsonObject m, JsonNode? a)
    {
        var path = a.At("source").Str("path") ?? throw new DebugError("the source has no path");
        var wanted = a.At("breakpoints").Items().ToList();
        foreach (int old in _bySource.GetValueOrDefault(path) ?? []) _breakpoints.Remove(old);
        var body = Lldb.Call("setBreakpoints", new JsonObject { ["source"] = new JsonObject { ["name"] = Path.GetFileName(path), ["path"] = path }, ["breakpoints"] = wanted.Select(b => (JsonNode)new JsonObject { ["line"] = b.Int("line") }).ToJson() });
        var ids = new List<int>();
        var result = new JsonArray();
        foreach (var (want, got) in wanted.Zip(body.At("breakpoints").Items()))
        {
            var o = Plain(got);
            if (got.Int("id") is { } id)
            {
                ids.Add(id);
                _breakpoints[id] = new Breakpoint(Text(want, "condition"), Text(want, "hitCondition"), Text(want, "logMessage"));
            }
            if (!got.Flag("verified")) o["message"] = "No code was generated for this line. Functions that nothing calls are left out of the program.";
            result.Add((JsonNode)o);
        }
        _bySource[path] = ids;
        Lldb.StopOncePerLine(ids);
        Reply(m, new JsonObject { ["breakpoints"] = result });
        static string? Text(JsonNode n, string key) => n.Str(key) is { } s && s.Trim().Length > 0 ? s.Trim() : null;
    }

    private static JsonObject Plain(JsonNode got)
    {
        var o = new JsonObject { ["verified"] = got.Flag("verified") };
        foreach (var k in (string[])["id", "line", "source"]) if (got[k] is { } v) o[k] = v.DeepClone();
        return o;
    }

    /// <summary>Installs the function breakpoints: the user's, those for panics, and the entry point.</summary>
    private List<JsonNode?> FunctionBreakpoints()
    {
        var names = new List<(string C, int User)>();
        foreach (var (i, name) in _userFunctions.Index())
            foreach (var f in _info!.Functions.Values.Where(f => f.Name == name || f.Name.Split('.')[^1] == name)) names.Add((f.C, i));
        if (_breakOnPanic) names.AddRange(s_panics.Select(p => (p, -1)));
        if (_stopAtEntry && _entry.Length > 0) names.Add((_entry, -2));
        var body = Lldb.Call("setFunctionBreakpoints", new JsonObject { ["breakpoints"] = names.Select(n => (JsonNode)new JsonObject { ["name"] = n.C }).ToJson() });
        _functionBreakpoints.Clear();
        var answers = new JsonNode?[_userFunctions.Count];
        foreach (var (n, got) in names.Zip(body.At("breakpoints").Items()))
        {
            if (got.Int("id") is { } id) _functionBreakpoints[id] = n.C;
            if (n.User >= 0) answers[n.User] ??= Plain(got);
        }
        return [.. answers.Select(x => x ?? new JsonObject { ["verified"] = false, ["message"] = "The program has no function with this name." })];
    }

    // ---- running ----

    private void Resume(string command, JsonNode? a, JsonObject? request, JsonObject? body)
    {
        Forget();
        // Answer first: the stop can arrive at once.
        if (request != null) Reply(request, body);
        Lldb.Call(command, new JsonObject { ["threadId"] = a.Int("threadId") });
    }

    private void Forget() { _backend?.Invalidate(); _references.Clear(); _frames.Clear(); _panic = null; }

    private void FromLldb(JsonObject m)
    {
        if (m.Str("type") == "request")
        {
            var copy = (JsonObject)m.DeepClone();
            int seq = Interlocked.Increment(ref _seq);
            _forwarded[seq] = m["seq"]!.DeepClone();
            copy["seq"] = seq;
            _client.Write(copy);
            return;
        }
        var body = m["body"];
        switch (m.Str("event"))
        {
            case "initialized":
                if (_breakOnPanic || _stopAtEntry) FunctionBreakpoints();
                Event("initialized");
                break;
            case "output":
                // LLDB's own chatter is not the program's.
                if (body.Str("category") is "stdout" or "stderr" or null && (_launched || _pendingLaunch != null)) Output(body.Str("category") ?? "console", (body.Str("output") ?? "").Replace("\r\n", "\n")); // a terminal is in between
                break;
            case "exited": Event("exited", body?.DeepClone()); break;
            case "terminated": End(false); break;
            case "thread" or "process" or "continued": Event(m.Str("event")!, body?.DeepClone()); break;
        }
    }

    /// <summary>Stops not handled yet. LLDB reports one for each thread that has a reason, all at once.</summary>
    private readonly ConcurrentQueue<JsonNode?> _stops = [];

    private void AllStopped()
    {
        if (_stops.IsEmpty) return;
        Forget();
        // By the time this is answered, the stops of the other threads have arrived.
        Lldb.Call("threads");
        var decided = new List<(JsonObject? Event, string Command, int Thread)>();
        while (_stops.TryDequeue(out var stop)) decided.Add(Stopped(stop));
        _pausing = false;
        if (decided.FirstOrDefault(d => d.Event != null).Event is { } e) Event("stopped", e);
        else
        {
            var (_, command, thread) = decided.OrderBy(d => d.Command == "continue").First();
            Resume(command, new JsonObject { ["threadId"] = thread }, null, null);
        }
    }

    /// <summary>What one thread's stop means: something to tell the client, or how to go on.</summary>
    private (JsonObject? Event, string Command, int Thread) Stopped(JsonNode? body)
    {
        int thread = body.Int("threadId") ?? 0;
        var reason = body.Str("reason");
        var hit = body.At("hitBreakpointIds").Items().Select(i => i.GetValue<int>()).ToList();
        var o = new JsonObject { ["threadId"] = thread, ["allThreadsStopped"] = true, ["reason"] = reason };
        if (hit.Select(i => _functionBreakpoints.GetValueOrDefault(i)).FirstOrDefault(n => n != null) is { } function)
        {
            if (s_panics.Contains(function))
            {
                _panic = PanicMessage(thread);
                (o["reason"], o["description"], o["text"]) = ("exception", "Panic", _panic);
            }
            else if (function == _entry && _stopAtEntry && !_userFunctions.Any(u => _info!.Functions[function].Name.EndsWith(u)))
            {
                _stopAtEntry = false;
                FunctionBreakpoints();
                o["reason"] = "entry";
            }
            else o["reason"] = "function breakpoint";
        }
        else if (_pausing && reason != "breakpoint") o["reason"] = "pause";
        else if (reason == "breakpoint" && hit.Any(_breakpoints.ContainsKey))
        {
            var ids = hit.Where(_breakpoints.ContainsKey).ToList();
            // Every breakpoint is asked, so that each counts its hits and writes its message.
            if (ids.Count(i => ShouldStop(_breakpoints[i], thread)) == 0) return (null, "continue", thread);
            o["hitBreakpointIds"] = ids.Select(i => (JsonNode)i).ToJson();
        }
        else if (reason == "step" && Frames(thread) is var frames && (frames.Count == 0 || frames[0].Int("index") != 0))
        {
            // The step ended in code nobody wrote: finish it, or let the program go on if there is nothing left to return to.
            return (null, frames.Count == 0 ? "continue" : "stepOut", thread);
        }
        else if (body.Str("description") is { } d) o["description"] = d;
        return (o, "", thread);
    }

    private bool ShouldStop(Breakpoint b, int thread)
    {
        FrameView? view = null;
        FrameView Top() => view ??= Frames(thread) is [var f, ..] ? View(f.Int("id")) : throw new DebugError("there is no frame here");
        if (b.Condition != null)
        {
            try { if (Values.Scalar(Top().Evaluate(b.Condition)) is not true) return false; }
            catch (DebugError e) { Output("console", $"The breakpoint's condition `{b.Condition}` failed: {e.Message}\n"); return true; }
        }
        b.Count++;
        if (b.Hits != null && !Reached(b.Hits, b.Count)) return false;
        if (b.Log is null) return true;
        Output("console", Interpolate(b.Log, e => { try { var v = Top().Evaluate(e); return IsText(v) && Values.Text(v) is { } s ? s : Values.Show(v); } catch (DebugError x) { return $"<{x.Message}>"; } }) + "\n");
        return false;
    }

    private bool IsText(Value v) => v.IsConstant ? v.Constant is string : Values.Bare(v).Type!.Kind == "string";

    private static bool Reached(string condition, int count)
    {
        var digits = new string([.. condition.Where(char.IsDigit)]);
        if (!int.TryParse(digits, out int n)) return true;
        return condition[..condition.IndexOf(digits[0])].Trim() switch { ">" => count > n, ">=" => count >= n, "<" => count < n, "<=" => count <= n, "%" => n > 0 && count % n == 0, _ => count == n };
    }

    /// <summary>Replaces each `{expression}`; braces inside it are matched.</summary>
    private static string Interpolate(string text, Func<string, string> value)
    {
        var sb = new StringBuilder();
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] != '{') { sb.Append(text[i]); continue; }
            int depth = 1, j = i + 1;
            for (; j < text.Length && depth > 0; j++) depth += text[j] == '{' ? 1 : text[j] == '}' ? -1 : 0;
            if (depth > 0) { sb.Append(text[i..]); break; }
            sb.Append(value(text[(i + 1)..(j - 1)]));
            i = j - 1;
        }
        return sb.ToString();
    }

    private string PanicMessage(int thread)
    {
        try
        {
            var frame = Lldb.Stack(thread).First();
            var name = frame.Str("name")!.Split('(')[0];
            var argument = name == "bs_unhandled" ? "e" : "m";
            ulong at = Lldb.Locals(frame.Int("id")!.Value, [argument]).GetValueOrDefault(argument);
            if (name == "bs_fail")
            {
                ulong p = Lldb.Pointer(at);
                var bytes = new List<byte>();
                for (ulong i = 0; i < 512; i++) { byte b = Lldb.Read(p + i, 1)[0]; if (b == 0) break; bytes.Add(b); }
                return Encoding.UTF8.GetString([.. bytes]);
            }
            var text = Encoding.UTF8.GetString(Lldb.Read(Lldb.Pointer(at), BitConverter.ToInt32(Lldb.Read(at + 8, 4))));
            return name == "bs_unhandled" ? "unhandled error: " + text : text;
        }
        catch (Exception e) when (e is DebugError or InvalidOperationException) { return "panic"; }
    }

    // ---- frames ----

    /// <summary>The frames that are B# functions, with their real position in the stack.</summary>
    private List<JsonObject> Frames(int thread)
    {
        var r = new List<JsonObject>();
        foreach (var (i, f) in Lldb.Stack(thread).Index())
        {
            var c = (f.Str("name") ?? "").Split('(')[0].Split('`')[^1];
            if (!_info!.Functions.TryGetValue(c, out var function)) continue;
            // An instruction the C compiler made up has no line: the function is still known.
            var path = f.At("source").Str("path") ?? function.File;
            if (path is null || path.EndsWith("<generated>")) continue;
            bool placed = f.At("source").Str("path") != null && f.Int("line") > 0;
            int id = f.Int("id")!.Value;
            _frames[id] = new FrameView(this, id, function, placed ? f.Int("line")!.Value : 0);
            var o = new JsonObject { ["id"] = id, ["index"] = i, ["name"] = function.Name, ["line"] = placed ? f.Int("line") : function.Line, ["column"] = 0, ["source"] = new JsonObject { ["name"] = Path.GetFileName(path), ["path"] = path } };
            if (function.Library) { o["presentationHint"] = "subtle"; o["source"]!["presentationHint"] = "deemphasize"; }
            r.Add(o);
        }
        return r;
    }

    private JsonNode StackTrace(JsonNode? a)
    {
        var all = Frames(a.Int("threadId") ?? 0);
        foreach (var f in all) f.Remove("index");
        int start = a.Int("startFrame") ?? 0, levels = a.Int("levels") is > 0 and var n ? n : int.MaxValue;
        return new JsonObject { ["stackFrames"] = all.Skip(start).Take(levels).Select(f => (JsonNode)f).ToJson(), ["totalFrames"] = all.Count };
    }

    private JsonNode Threads()
    {
        var threads = Lldb.Call("threads").At("threads").Items().ToList();
        var r = new JsonArray();
        foreach (var (i, t) in threads.Index())
        {
            string name = i == 0 ? "main" : $"task {i}";
            // While the program runs there are no frames to ask for. A thread between two tasks has none either.
            if (i > 0) try { name = Frames(t.Int("id")!.Value) is { Count: > 0 } f ? $"{name}: {(f.LastOrDefault(x => x.At("source").Str("presentationHint") is null) ?? f[^1]).Str("name")}" : $"idle {i}"; } catch (DebugError) { }
            r.Add((JsonNode)new JsonObject { ["id"] = t.Int("id"), ["name"] = name });
        }
        return new JsonObject { ["threads"] = r };
    }

    private FrameView View(int? id) => id is { } i && _frames.TryGetValue(i, out var f) ? f : throw new DebugError("this needs a stopped B# function");

    /// <summary>The variables one frame can see.</summary>
    private sealed class FrameView(DebugAdapter owner, int id, FunctionInfo function, int line)
    {
        private List<(string Name, string Kind, Value Value)>? _variables;

        public List<(string Name, string Kind, Value Value)> Variables => _variables ??= Load();

        private List<(string, string, Value)> Load()
        {
            var visible = function.Locals.Where(v => line == 0 || line >= v.From && line <= v.To).ToList();
            var at = owner.Lldb.Locals(id, [.. visible.Select(v => v.C!), .. function.Captures.Count > 0 ? ["l1"] : Array.Empty<string>()]);
            var r = new List<(string Name, string Kind, Value Value)>();
            if (function.Captures.Count > 0 && at.TryGetValue("l1", out ulong self))
            {
                ulong env = owner.Lldb.Pointer(self);
                foreach (var c in function.Captures) r.Add((c.Name, c.Kind, new Value(c.Type, env + (ulong)c.Offset, c.Nullable)));
            }
            foreach (var v in visible)
            {
                if (!at.TryGetValue(v.C!, out ulong address)) continue;
                // An inner variable hides an outer one of the same name.
                r.RemoveAll(x => x.Name == v.Name);
                r.Add((v.Name, v.Kind, new Value(v.Type, address, v.Nullable, Fresh: v.From == line)));
            }
            return r;
        }

        public Value Evaluate(string expression) => new Evaluator(owner.Values, Lookup).Evaluate(expression);

        private Value? Lookup(string name)
        {
            foreach (var v in Variables) if (v.Name == name) return v.Value;
            foreach (var s in owner._info!.Statics)
                if (s.Name == name || s.Name.Split('.')[^1] == name && function.Name.StartsWith(s.Name.Split('.')[0] + ".")) return new Value(s.Type, owner.Lldb.AddressOf(s.C));
            return null;
        }
    }

    // ---- values ----

    private int Reference(Func<long, long, IEnumerable<(string, Value, string?)>> children) { _references.Add(children); return _references.Count; }

    private JsonNode Scopes(int frame)
    {
        var view = View(frame);
        IEnumerable<(string, Value, string?)> Of(bool services) => view.Variables.Where(v => v.Kind == "service" == services).Select(v => (v.Name, v.Value, (string?)v.Name));
        var scopes = new JsonArray(new JsonObject { ["name"] = "Locals", ["presentationHint"] = "locals", ["variablesReference"] = Reference((_, _) => Of(false)), ["expensive"] = false });
        if (view.Variables.Any(v => v.Kind == "service")) scopes.Add((JsonNode)new JsonObject { ["name"] = "Services", ["variablesReference"] = Reference((_, _) => Of(true)), ["expensive"] = false });
        return new JsonObject { ["scopes"] = scopes };
    }

    private JsonNode Variables(JsonNode? a)
    {
        int id = a.Int("variablesReference") ?? 0;
        if (id < 1 || id > _references.Count) throw new DebugError("these values are gone: the program moved on");
        return new JsonObject { ["variables"] = _references[id - 1](a.Int("start") ?? 0, a.Int("count") ?? 0).ToList().Select(v => (JsonNode)Describe(v.Name, v.Value, v.Path)).ToJson() };
    }

    private JsonObject Describe(string? name, Value v, string? path)
    {
        var o = new JsonObject { [name is null ? "result" : "value"] = Values.Show(v), ["type"] = Values.TypeName(v) };
        if (name != null) o["name"] = name;
        if (path != null && name != null) o["evaluateName"] = path;
        int reference = 0;
        if (Values.HasChildren(v))
        {
            reference = Reference((start, count) => Values.Children(v, start, count).Select(c => (c.Name, c.Value, path is null ? null : c.Name[0] == '[' ? path + c.Name : path + "." + c.Name)));
            if ((Values.Sequence(v)?.Count ?? Values.Entries(v)?.Keys.Count) is { } n) o["indexedVariables"] = n;
        }
        o["variablesReference"] = reference;
        return o;
    }

    private JsonNode Evaluate(JsonNode? a)
    {
        var expression = (a.Str("expression") ?? "").Trim();
        if (a.Str("context") == "repl" && expression.StartsWith('`')) return new JsonObject { ["result"] = Lldb.Command(expression[1..], a.Int("frameId")).TrimEnd(), ["variablesReference"] = 0 };
        var v = View(a.Int("frameId")).Evaluate(expression);
        var o = Describe(null, v, expression);
        if (a.Str("context") == "clipboard" && IsText(v)) o["result"] = Values.Text(v) ?? "null";
        return o;
    }

    private JsonNode SetVariable(JsonNode? a)
    {
        int id = a.Int("variablesReference") ?? 0;
        if (id < 1 || id > _references.Count) throw new DebugError("these values are gone: the program moved on");
        var name = a.Str("name");
        // The value may use the names of the frame being shown: the innermost one that was opened.
        foreach (var (n, value, _) in _references[id - 1](0, 0)) if (n == name) return Assigned(value, a.Str("value") ?? "", _frames.Values.FirstOrDefault());
        throw new DebugError($"there is no `{name}` here");
    }

    private JsonNode Assigned(Value target, string text, FrameView? frame)
    {
        var enumType = target.IsConstant ? null : Values.Bare(target).Type;
        object? value;
        if (enumType?.Kind == "enum" && enumType.Values.FirstOrDefault(v => v.Value == text.Split('.')[^1]) is { Key: { } key }) value = long.Parse(key);
        else value = Values.Scalar(frame?.Evaluate(text) ?? new Evaluator(Values, _ => null).Evaluate(text)) ?? throw new DebugError("only numbers, bool, char and simple enums can be changed");
        Values.Assign(target, value);
        return new JsonObject { ["value"] = Values.Show(target), ["type"] = Values.TypeName(target), ["variablesReference"] = 0 };
    }

    private JsonNode Completions(JsonNode? a)
    {
        var text = (a.Str("text") ?? "")[..Math.Min((a.Str("text") ?? "").Length, Math.Max(0, (a.Int("column") ?? 1) - 1))];
        int from = text.Length;
        while (from > 0 && (char.IsLetterOrDigit(text[from - 1]) || text[from - 1] == '_')) from--;
        IEnumerable<string> names = [];
        try
        {
            var view = View(a.Int("frameId"));
            if (from > 0 && text[from - 1] == '.')
            {
                int start = from - 1;
                while (start > 0 && (char.IsLetterOrDigit(text[start - 1]) || text[start - 1] is '_' or '.' or '[' or ']')) start--;
                var v = Values.Bare(view.Evaluate(text[start..(from - 1)]));
                if (v.Type!.IsObject) v = Values.Object(v) ?? v;
                names = v.Type!.Kind is "string" or "array" ? ["Length"] : v.Type.Fields.Select(f => f.Name).Concat(v.Type.Getters.Keys);
            }
            else names = view.Variables.Select(v => v.Name);
        }
        catch (DebugError) { }
        return new JsonObject { ["targets"] = names.Where(n => n.StartsWith(text[from..], StringComparison.OrdinalIgnoreCase)).Distinct().Select(n => (JsonNode)new JsonObject { ["label"] = n, ["start"] = from, ["length"] = text.Length - from }).ToJson() };
    }
}
