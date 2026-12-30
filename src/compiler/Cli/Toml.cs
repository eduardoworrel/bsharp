using System.Globalization;
using System.Text;

namespace BSharp;

/// <summary>A mistake in a file or a command line, shown to the user without a stack trace.</summary>
public sealed class CliError(string message, int code = 2) : Exception(message) { public int Code { get; } = code; }

public sealed class TomlTable : Dictionary<string, object>
{
    public TomlTable() : base(StringComparer.Ordinal) { }
    /// <summary>Line of each key, for error messages.</summary>
    public Dictionary<string, int> Lines { get; } = new(StringComparer.Ordinal);
    internal bool Closed, Defined;
    public TomlTable Table(string key) => TryGetValue(key, out var v) ? v as TomlTable ?? throw new CliError($"`{key}` must be a table") : new();
    public string? Text(string key) => TryGetValue(key, out var v) ? v as string ?? throw new CliError($"`{key}` must be a string") : null;
    public List<string>? Texts(string key) => TryGetValue(key, out var v)
        ? v is List<object> l && l.All(x => x is string) ? [.. l.Cast<string>()] : throw new CliError($"`{key}` must be an array of strings") : null;
    public List<TomlTable> Tables(string key) => TryGetValue(key, out var v)
        ? v is List<object> l && l.All(x => x is TomlTable) ? [.. l.Cast<TomlTable>()] : throw new CliError($"`{key}` must be an array of tables") : [];
}

/// <summary>TOML 1.0 reader. Dates are not supported: no B# file uses them.</summary>
public sealed class Toml
{
    private readonly string _s, _file;
    private int _i;

    private Toml(string text, string file) { _s = text.Replace("\r\n", "\n"); _file = file; }

    public static TomlTable Parse(string text, string file) => new Toml(text, file).Document();
    public static TomlTable Load(string file) => Parse(File.ReadAllText(file), file);

    private int Line => _s.AsSpan(0, Math.Min(_i, _s.Length)).Count('\n') + 1;
    private CliError Error(string m) => new($"{_file}:{Line}: {m}");
    private char Peek => _i < _s.Length ? _s[_i] : '\0';
    private bool At(string t) => string.CompareOrdinal(_s, _i, t, 0, t.Length) == 0;

    private void Blank(bool lines)
    {
        while (_i < _s.Length)
        {
            char c = _s[_i];
            if (c is ' ' or '\t' || lines && c == '\n') _i++;
            else if (c == '#') while (_i < _s.Length && _s[_i] != '\n') _i++;
            else break;
        }
    }
    private void EndOfLine() { Blank(false); if (_i < _s.Length && Peek != '\n') throw Error($"unexpected `{Peek}`"); }
    private void Expect(char c) { if (Peek != c) throw Error(_i < _s.Length ? $"expected `{c}`, found `{Peek}`" : $"expected `{c}`, found the end of the file"); _i++; }

    private TomlTable Document()
    {
        var root = new TomlTable();
        var at = root;
        for (Blank(true); _i < _s.Length; Blank(true))
        {
            if (Peek == '[')
            {
                bool many = At("[[");
                _i += many ? 2 : 1;
                var path = Key();
                Expect(']');
                if (many) Expect(']');
                at = Header(root, path, many);
            }
            else Pair(at);
            EndOfLine();
        }
        return root;
    }

    private TomlTable Header(TomlTable t, List<string> path, bool many)
    {
        foreach (var k in path[..^1]) t = Child(t, k);
        var last = path[^1];
        t.Lines.TryAdd(last, Line);
        if (many)
        {
            if (!t.TryGetValue(last, out var v)) t[last] = v = new List<object>();
            if (v is not List<object> list || list.Exists(x => x is not TomlTable) ) throw Error($"`{last}` is already defined");
            var e = new TomlTable();
            list.Add(e);
            return e;
        }
        if (t.TryGetValue(last, out var old) && (old is not TomlTable o || o.Closed || o.Defined)) throw Error($"`{last}` is already defined");
        var r = Child(t, last);
        r.Defined = true;
        return r;
    }

    private TomlTable Child(TomlTable t, string key)
    {
        if (!t.TryGetValue(key, out var v)) { var n = new TomlTable(); t[key] = n; t.Lines[key] = Line; return n; }
        if (v is TomlTable c && !c.Closed) return c;
        if (v is List<object> { Count: > 0 } l && l[^1] is TomlTable last && !last.Closed) return last;
        throw Error($"`{key}` is already defined");
    }

    private void Pair(TomlTable t)
    {
        int line = Line;
        var path = Key();
        Expect('=');
        Blank(false);
        var v = Value();
        foreach (var k in path[..^1]) t = Child(t, k);
        if (!t.TryAdd(path[^1], v)) throw Error($"`{path[^1]}` is already defined");
        t.Lines[path[^1]] = line;
    }

    private List<string> Key()
    {
        var r = new List<string>();
        while (true)
        {
            Blank(false);
            if (Peek is '"' or '\'') r.Add(Text());
            else
            {
                int a = _i;
                while (char.IsAsciiLetterOrDigit(Peek) || Peek is '_' or '-') _i++;
                if (a == _i) throw Error("expected a key");
                r.Add(_s[a.._i]);
            }
            Blank(false);
            if (Peek != '.') return r;
            _i++;
        }
    }

    private object Value()
    {
        switch (Peek)
        {
            case '"' or '\'': return Text();
            case '[':
                _i++;
                var list = new List<object>();
                while (true)
                {
                    Blank(true);
                    if (Peek == ']') { _i++; return list; }
                    list.Add(Value());
                    Blank(true);
                    if (Peek != ']') Expect(',');
                }
            case '{':
                _i++;
                var t = new TomlTable();
                Blank(false);
                while (Peek != '}')
                {
                    Pair(t);
                    Blank(false);
                    if (Peek == '}') break;
                    Expect(',');
                    Blank(false);
                }
                _i++;
                t.Closed = true;
                return t;
        }
        int a = _i;
        while (char.IsAsciiLetterOrDigit(Peek) || Peek is '_' or '-' or '+' or '.') _i++;
        var word = _s[a.._i];
        if (word is "true" or "false") return word == "true";
        var n = word.Replace("_", "");
        if (long.TryParse(n, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var i)) return i;
        if (n.StartsWith("0x") && long.TryParse(n.AsSpan(2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out i)) return i;
        if (n.Length > 0 && (char.IsAsciiDigit(n[0]) || n[0] is '-' or '+') && double.TryParse(n, NumberStyles.Float, CultureInfo.InvariantCulture, out var d)) return d;
        _i = a;
        throw Error("expected a value");
    }

    private string Text()
    {
        char q = Peek;
        bool block = At(new string(q, 3));
        _i += block ? 3 : 1;
        if (block && Peek == '\n') _i++;
        var sb = new StringBuilder();
        while (true)
        {
            if (_i >= _s.Length || !block && Peek == '\n') throw Error("unterminated string");
            if (block ? At(new string(q, 3)) : Peek == q)
            {
                _i += block ? 3 : 1;
                // Up to two quotes may touch the closing delimiter.
                for (int extra = 0; block && Peek == q && extra < 2; extra++, _i++) sb.Append(q);
                return sb.ToString();
            }
            if (q == '\'' || Peek != '\\') { sb.Append(_s[_i++]); continue; }
            _i++;
            char c = Peek;
            _i++;
            switch (c)
            {
                case 'n': sb.Append('\n'); break;
                case 't': sb.Append('\t'); break;
                case 'r': sb.Append('\r'); break;
                case 'b': sb.Append('\b'); break;
                case 'f': sb.Append('\f'); break;
                case '"': sb.Append('"'); break;
                case '\\': sb.Append('\\'); break;
                case 'u' or 'U':
                    int len = c == 'u' ? 4 : 8;
                    if (_i + len > _s.Length || !uint.TryParse(_s.AsSpan(_i, len), NumberStyles.AllowHexSpecifier, null, out var u) || !Rune.TryCreate(u, out var rune)) throw Error("invalid Unicode escape");
                    sb.Append(rune.ToString());
                    _i += len;
                    break;
                case ' ' or '\t' or '\n' when block:
                    _i--;
                    while (Peek is ' ' or '\t' or '\n') _i++;
                    break;
                default: _i--; throw Error($"invalid escape `\\{c}`");
            }
        }
    }

    /// <summary>Text as a TOML string.</summary>
    public static string Quote(string s)
    {
        var sb = new StringBuilder("\"");
        foreach (var c in s)
            sb.Append(c switch { '"' => "\\\"", '\\' => "\\\\", '\n' => "\\n", '\t' => "\\t", '\r' => "\\r", < ' ' or '\x7f' => $"\\u{(int)c:X4}", _ => c.ToString() });
        return sb.Append('"').ToString();
    }

    /// <summary>Sets `key = value` in [table] of a TOML text and keeps comments and order. A null value removes the key.</summary>
    public static string Edit(string text, string table, string key, string? value)
    {
        var lines = text.Replace("\r\n", "\n").TrimEnd('\n').Split('\n').ToList();
        int head = lines.FindIndex(l => Trim(l) == $"[{table}]");
        if (head < 0)
        {
            if (value is null) return text;
            if (lines.Count > 0 && lines[^1].Trim() != "") lines.Add("");
            lines.AddRange([$"[{table}]", $"{key} = {value}"]);
            return string.Join('\n', lines) + "\n";
        }
        int end = lines.FindIndex(head + 1, l => Trim(l) is { } t && t.StartsWith('[') && t.EndsWith(']') && !t.Contains('=') && !t.EndsWith("],"));
        if (end < 0) end = lines.Count;
        for (int i = head + 1; i < end; i++)
        {
            int eq = lines[i].IndexOf('=');
            if (eq < 0 || lines[i][..eq].Trim().Trim('"', '\'') != key) continue;
            // The value may span lines: it ends where the text up to there parses.
            int last = i;
            while (last < end - 1 && !Parses(string.Join('\n', lines[i..(last + 1)]))) last++;
            lines.RemoveRange(i, last - i + 1);
            if (value != null) lines.Insert(i, $"{key} = {value}");
            return string.Join('\n', lines) + "\n";
        }
        if (value is null) return text;
        while (end > head + 1 && lines[end - 1].Trim() == "") end--;
        lines.Insert(end, $"{key} = {value}");
        return string.Join('\n', lines) + "\n";

        static string Trim(string l) { int c = l.IndexOf('#'); return (c >= 0 ? l[..c] : l).Trim(); }
        static bool Parses(string t) { try { Parse(t, ""); return true; } catch (CliError) { return false; } }
    }
}
