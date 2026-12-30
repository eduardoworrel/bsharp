using System.Text.Json.Nodes;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;

namespace BSharp.Tools;

/// <summary>What the full analysis found, detached from the compiler's tables.</summary>
public sealed class AnalysisResult
{
    public required IReadOnlyList<Diag> Diagnostics { get; init; }
    /// <summary>Declarations by `var` that borrow instead of owning, by file and position of the name.</summary>
    public required HashSet<(string Path, int Position)> Borrowed { get; init; }

    public static AnalysisResult Run(CodeProgram program)
    {
        Analysis.Mark();
        try
        {
            var (compilation, _, net, problems) = program.Exact();
            if (problems.Count > 0) return new AnalysisResult { Diagnostics = problems, Borrowed = [] };
            var a = Analysis.Run(compilation, net);
            var borrowed = new HashSet<(string, int)>();
            void Collect(MirBody b)
            {
                foreach (var l in b.Locals)
                    if (l.Kind == LocalKind.Var && l.Ty.Kind == TyKind.View && l.Symbol is ILocalSymbol { Locations: [{ IsInSource: true } at, ..] }) borrowed.Add((at.SourceTree!.FilePath, at.SourceSpan.Start));
                foreach (var c in b.Closures) Collect(c);
            }
            foreach (var b in a.Bodies) Collect(b);
            return new AnalysisResult { Diagnostics = a.Diagnostics, Borrowed = borrowed };
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            // Half-written code can reach states the later phases do not expect; name errors are still useful.
            var own = program.Exact().Compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error && d.Id != "CS5001")
                .Select(d => new Diag(d.Id, d.Location, d.GetMessage(System.Globalization.CultureInfo.InvariantCulture))).ToList();
            if (own.Count == 0) own.Add(new Diag("BS9002", program.Documents[0].Root.GetFirstToken().GetLocation(), "the analysis of this program failed: " + e.Message));
            return new AnalysisResult { Diagnostics = own, Borrowed = [] };
        }
        finally { Analysis.Release(); }
    }
}

/// <summary>Runs the full analysis in the background, always on the newest text, and publishes what it finds.</summary>
internal sealed class DiagnosticsWorker
{
    private static readonly TimeSpan s_quiet = TimeSpan.FromMilliseconds(150);
    private readonly Action<string, JsonNode?> _notify;
    private readonly Action _refresh;
    private readonly Lock _lock = new();
    private readonly AutoResetEvent _signal = new(false);
    private List<CodeProgram> _pending = [];
    private bool _stop;
    private readonly Dictionary<string, AnalysisResult> _results = new(Workspace.PathComparer);
    private readonly Dictionary<CodeProgram, HashSet<string>> _published = [];

    public DiagnosticsWorker(Action<string, JsonNode?> notify, Action refresh)
    {
        _notify = notify;
        _refresh = refresh;
        new Thread(Loop, 64 << 20) { IsBackground = true, Name = "analysis" }.Start();
    }

    public void Post(List<CodeProgram> programs) { lock (_lock) _pending = programs; _signal.Set(); }
    public void Stop() { _stop = true; _signal.Set(); }

    /// <summary>Newest result that covers a file.</summary>
    public AnalysisResult? ResultFor(string path) { lock (_lock) return _results.GetValueOrDefault(path); }

    private void Loop()
    {
        while (true)
        {
            _signal.WaitOne();
            while (_signal.WaitOne(s_quiet)) { }
            if (_stop) return;
            List<CodeProgram> programs;
            lock (_lock) programs = _pending;
            foreach (var (old, files) in _published.ToList())
            {
                if (programs.Contains(old)) continue;
                _published.Remove(old);
                foreach (var f in files.Where(f => !programs.Any(p => p.Package?.ManifestPath == f || p.Documents.Any(d => d.Path == f)))) Publish(f, null, []);
            }
            foreach (var p in programs)
            {
                if (_published.ContainsKey(p)) continue;
                lock (_lock) if (!ReferenceEquals(programs, _pending)) break; // newer text is waiting
                try { Analyse(p); }
                catch (Exception e) { _notify("window/logMessage", new JsonObject { ["type"] = 1, ["message"] = "analysis: " + e }); }
            }
        }
    }

    private void Analyse(CodeProgram p)
    {
        var r = AnalysisResult.Run(p);
        var problems = p.Package?.Problems(p).ToList() ?? [];
        lock (_lock) foreach (var d in p.Documents) _results[d.Path] = r;
        var byFile = r.Diagnostics.Where(d => d.Location.IsInSource).ToLookup(d => d.Location.SourceTree!.FilePath);
        foreach (var d in p.Documents) Publish(d.Path, d.Version, byFile[d.Path]);
        if (p.Package is { } package)
            foreach (var path in problems.Select(x => x.Path).Append(package.ManifestPath).Distinct(Workspace.PathComparer))
                _notify("textDocument/publishDiagnostics", new JsonObject { ["uri"] = Positions.Uri(path), ["diagnostics"] = problems.Where(x => x.Path == path).Select(x => (JsonNode)Json(x)).ToJson() });
        _published[p] = [.. p.Documents.Select(d => d.Path), .. p.Package is null ? [] : problems.Select(x => x.Path).Append(p.Package.ManifestPath)];
        _refresh();
    }

    private void Publish(string path, int? version, IEnumerable<Diag> diags)
    {
        var o = new JsonObject { ["uri"] = Positions.Uri(path), ["diagnostics"] = diags.Select(d => (JsonNode)Json(d)).ToJson() };
        if (version is { } v) o["version"] = v;
        _notify("textDocument/publishDiagnostics", o);
    }

    private static JsonObject Json(ManifestProblem p)
    {
        int width = 1;
        try { width = Math.Max(1, File.ReadLines(p.Path).ElementAtOrDefault(p.Line)?.Length ?? 1); } catch (IOException) { }
        return new JsonObject { ["range"] = Positions.Json(new Microsoft.CodeAnalysis.Text.LinePositionSpan(new(p.Line, 0), new(p.Line, width))), ["severity"] = 1, ["code"] = p.Code, ["source"] = "bsharp", ["message"] = p.Message };
    }

    private static JsonObject Json(Diag d)
    {
        var text = d.Location.SourceTree!.GetText();
        var o = new JsonObject
        {
            ["range"] = Positions.Json(text, d.Location.SourceSpan), ["severity"] = 1, ["code"] = d.Id, ["source"] = "bsharp",
            ["message"] = d.Hint is null ? d.Message : d.Message + "\nhelp: " + d.Hint,
        };
        if (d.Notes is { Count: > 0 } notes)
            o["relatedInformation"] = notes.Where(n => n.Item1.IsInSource).Select(n => (JsonNode)new JsonObject { ["location"] = Positions.LocationJson(n.Item1), ["message"] = n.Item2 }).ToJson();
        return o;
    }
}
