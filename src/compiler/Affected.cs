using System.Security.Cryptography;
using System.Text;

namespace BSharp;

/// <summary>
/// Chooses the tests a change affects. The key of a test is a hash of all the generated C it reaches, so an edit that
/// does not change what the test runs leaves the key alone, and one that does always changes it. A key is remembered when its
/// test passes. Tests that touch the outside world (files, network, other processes) have no key and always run.
/// </summary>
public sealed class Affected
{
    private sealed class Chunk { public readonly StringBuilder Text = new(); public List<(string Token, bool Name)>? Tokens; }
    private readonly Dictionary<string, Chunk> _chunks = [];
    private readonly HashSet<string> _foreign = [];
    private readonly List<string> _initializers;
    private readonly string _base;

    /// <summary>Whether a C function gives results that do not depend only on the program. When in doubt it does, and the test always runs.</summary>
    private bool IsOutside(string f) => _foreign.Contains(f) ? !s_pure.Contains(f) && !s_purePrefixes.Any(p => f.StartsWith(p, StringComparison.Ordinal))
        : f.StartsWith("bs_tty_", StringComparison.Ordinal) || f is "bs_read_line" or "bs_args" or "bs_arg_count" or "bs_wait_fd" or "bs_block_enter";
    private static readonly string[] s_purePrefixes = ["bsio_utf", "bsbytes_"];
    private static readonly HashSet<string> s_pure = ["sqrt", "cbrt", "sin", "cos", "tan", "asin", "acos", "atan", "atan2", "sinh", "cosh", "tanh", "exp", "exp2", "log", "log2", "log10", "pow", "hypot",
        "floor", "ceil", "trunc", "round", "rint", "nearbyint", "fabs", "fmod", "fma", "ldexp", "copysign", "remainder", "memcpy", "memmove", "memcmp", "memset", "memchr", "strlen"];

    public Affected(string c, string setup)
    {
        Split(c);
        _initializers = _chunks.Keys.Where(k => k.StartsWith("statics_", StringComparison.Ordinal)).Order(StringComparer.Ordinal).ToList();
        _base = setup;
    }

    /// <summary>Top-level definitions of the generated file, by name. A definition starts at column 0 and goes on until the next one.</summary>
    private void Split(string c)
    {
        Chunk? at = null;
        foreach (var raw in c.Split('\n'))
        {
            if (raw.Length == 0 || raw[0] == '#') continue;
            bool goesOn = raw[0] is ' ' or '}' or '\t' || raw[0] == 'B' && raw.EndsWith(":;", StringComparison.Ordinal);
            if (!goesOn)
            {
                at = null;
                if (DefinedName(raw) is not { } name) continue;
                if (raw.StartsWith("extern ", StringComparison.Ordinal) && raw.Contains('(')) { _foreign.Add(name); continue; }
                if (raw.StartsWith("static ", StringComparison.Ordinal) && raw.EndsWith(");", StringComparison.Ordinal) && !raw.Contains('=')) continue; // prototype
                if (!_chunks.TryGetValue(name, out at)) _chunks[name] = at = new();
            }
            at?.Text.Append(raw).Append('\n');
        }
    }

    /// <summary>The identifier right before the first `(`, `[`, `=`, `;` or `{`.</summary>
    private static string? DefinedName(string line)
    {
        int end = line.AsSpan().IndexOfAny("([=;{");
        if (end < 0) return null;
        while (end > 0 && !IsWord(line[end - 1])) end--;
        int start = end;
        while (start > 0 && IsWord(line[start - 1])) start--;
        return end > start ? line[start..end] : null;
    }
    private static bool IsWord(char c) => char.IsAsciiLetterOrDigit(c) || c == '_';

    /// <summary>Text pieces and identifiers, without comments.</summary>
    private static List<(string, bool)> Tokens(Chunk chunk)
    {
        var s = chunk.Text.ToString();
        var r = new List<(string, bool)>();
        int from = 0, i = 0;
        void Flush(int to) { if (to > from) r.Add((s[from..to], false)); }
        while (i < s.Length)
        {
            if (s[i] == '"') { for (i++; i < s.Length && s[i] != '"'; i++) if (s[i] == '\\') i++; i++; }
            else if (s[i] == '/' && i + 1 < s.Length && s[i + 1] == '/') { Flush(i); while (i < s.Length && s[i] != '\n') i++; from = i; }
            else if (IsWord(s[i]))
            {
                int start = i;
                while (i < s.Length && IsWord(s[i])) i++;
                if (char.IsAsciiDigit(s[start])) continue;
                Flush(start);
                r.Add((s[start..i], true));
                from = i;
            }
            else i++;
        }
        Flush(s.Length);
        return r;
    }

    /// <summary>Key of the test whose entry is the C function `root`, or null when it must always run.</summary>
    public string? Key(string row, string root)
    {
        var order = new Dictionary<string, int>();
        var queue = new List<string>();
        var text = new StringBuilder(_base);
        // Generated names carry a global counter: their order of appearance takes its place.
        bool Write(string s)
        {
            if (_chunks.ContainsKey(s))
            {
                if (!order.TryGetValue(s, out int n)) { order[s] = n = queue.Count; queue.Add(s); }
                text.Append('@').Append(n).Append(' ');
                return true;
            }
            text.Append(s);
            return !IsOutside(s);
        }
        var entry = new Chunk();
        entry.Text.Append(row);
        foreach (var (s, name) in Tokens(entry)) if (name) { if (!Write(s)) return null; } else text.Append(s);
        Write(root);
        var pending = new List<string>(_initializers);
        for (int i = 0; ; i++)
        {
            if (i == queue.Count)
            {
                // Initialisers of the statics in use; each may bring others.
                var next = pending.FirstOrDefault(p => (_chunks[p].Tokens ??= Tokens(_chunks[p])).Any(t => t.Name && IsStatic(t.Token) && order.ContainsKey(t.Token)));
                if (next is null) break;
                pending.Remove(next);
                Write(next);
            }
            var c = _chunks[queue[i]];
            text.Append("\n@@");
            foreach (var (s, name) in c.Tokens ??= Tokens(c)) if (name) { if (!Write(s)) return null; } else text.Append(s);
        }
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())), 0, 16);
    }
    private static bool IsStatic(string s) => s.Length > 1 && s[0] == 's' && char.IsAsciiDigit(s[1]);

    // ---- keys of the tests that passed ----

    private static string Store => Path.Combine(Environment.GetEnvironmentVariable("BSHARP_CACHE") is { Length: > 0 } d ? d
        : Path.Combine(Environment.GetEnvironmentVariable("XDG_CACHE_HOME") is { Length: > 0 } x ? x : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cache"), "bsharp"), "passed-tests");

    public static HashSet<string> Passed()
    {
        try { return File.Exists(Store) ? [.. File.ReadAllLines(Store)] : []; }
        catch (IOException) { return []; }
    }

    public static void Remember(IEnumerable<string> keys)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Store)!);
            File.AppendAllLines(Store, keys);
            if (new FileInfo(Store).Length < 4 << 20) return;
            var lines = File.ReadAllLines(Store);
            var temp = Store + "." + Environment.ProcessId;
            File.WriteAllLines(temp, lines.Skip(lines.Length / 2));
            File.Move(temp, Store, true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // only costs running the tests again
    }

    /// <summary>Everything outside the generated C that changes what a test does: the runtime, how it is compiled and the options of the run.</summary>
    public static string Setup(BuildOptions o, IEnumerable<string> options)
    {
        using var h = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var f in Directory.EnumerateFiles(Path.Combine(Frontend.Root, "runtime")).Order(StringComparer.Ordinal)) h.AppendData(File.ReadAllBytes(f));
        return $"{Convert.ToHexString(h.GetHashAndReset())} {o.Release} {o.Wasm} {o.Sanitize} {string.Join(' ', options)}\n";
    }
}

/// <summary>What one `bsharp test` runs, and what it leaves out because nothing it reaches has changed.</summary>
public sealed class TestPlan
{
    private static readonly string[] s_unrepeatable = ["--threads", "--for", "--replay", "--list", "--report", "--only"];
    private readonly List<string?> _keys = [];
    private readonly List<int> _run = [];
    private readonly bool _all;

    public int Unchanged { get; private set; }
    /// <summary>Nothing to compile or run.</summary>
    public bool Nothing => _run.Count == 0 && _keys.Count > 0;

    /// <param name="all">Run every test, even the unchanged ones.</param>
    public TestPlan(string c, IReadOnlyList<(string Row, string Entry)> tests, BuildOptions o, IReadOnlyList<string> args, bool all)
    {
        bool named = args.Count > 0 && !args[0].StartsWith('-');
        _all = all || named || args.Any(s_unrepeatable.Contains);
        if (args.Any(s_unrepeatable.Contains)) return;
        var affected = new Affected(c, Affected.Setup(o, named ? args.Skip(1) : args));
        _keys = tests.Select(t => affected.Key(t.Row, t.Entry)).ToList();
        var passed = _all ? [] : Affected.Passed();
        for (int i = 0; i < _keys.Count; i++) if (_keys[i] is { } k && passed.Contains(k)) Unchanged++; else _run.Add(i);
    }

    /// <summary>Arguments for the test program.</summary>
    public IEnumerable<string> Arguments(string report)
    {
        if (_keys.Count == 0) return [];
        return Unchanged == 0 ? ["--report", report] : ["--report", report, "--only", string.Join(',', _run), "--unchanged", Unchanged.ToString()];
    }

    /// <summary>Remembers the tests the program reported as passed.</summary>
    public void Finish(string report)
    {
        if (_keys.Count == 0 || !File.Exists(report)) return;
        Affected.Remember(File.ReadAllLines(report).Select(int.Parse).Select(i => _keys[i]).OfType<string>());
    }
}
