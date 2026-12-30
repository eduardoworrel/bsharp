using System.Security.Cryptography;
using System.Text;

namespace BSharp;

/// <summary>
/// Splits the generated C into files that compile by themselves, each with only the declarations it uses. A change in the program changes
/// the text of few of them, and the objects of the others are already in the cache.
/// </summary>
internal static class Shards
{
    private enum Kind { Type, Declaration, Inline, Data, Function }

    /// <summary>Head: the item up to its body or value, without `static`.</summary>
    private sealed record Item(int Index, Kind Kind, string Name, string Text, string Head, string? File)
    {
        public List<Item> Uses = [];
        public List<Item> HeadUses = [];
    }

    private const int LibraryShards = 12;

    public static List<string> Split(string c)
    {
        var prologue = new StringBuilder();
        var items = Link(c, prologue);
        var shards = items.Where(i => i.Kind is Kind.Function or Kind.Data).GroupBy(Shard).OrderBy(g => g.Key, StringComparer.Ordinal).ToList();
        var texts = new string[shards.Count];
        Parallel.For(0, shards.Count, k => texts[k] = Write([.. shards[k]]));
        return [.. texts];

        string Shard(Item i) => i.Name is "main" or "bs_statics_init" or "bs_statics_drop" ? "main" : Stamps.IsOwn(i.Name) ? i.File is { } f && !InLibrary(f) ? "file " + f : "program"
            : "library " + (uint)Stamps.Of(i.Name) % LibraryShards;

        string Write(HashSet<Item> mine)
        {
            var needed = new HashSet<Item>();
            var pending = new Stack<Item>();
            void Need(Item i) { if (!mine.Contains(i) && needed.Add(i)) pending.Push(i); }
            foreach (var i in mine) foreach (var u in i.Uses) Need(u);
            // Values may be used before the place where this file defines them, so all are declared.
            foreach (var i in mine) foreach (var u in i.HeadUses) Need(u);
            while (pending.TryPop(out var i)) foreach (var u in i.HeadUses) Need(u);
            var sb = new StringBuilder(prologue.ToString());
            foreach (var i in needed.Where(i => i.Kind == Kind.Type).OrderBy(i => i.Index)) sb.Append(i.Text).Append('\n');
            foreach (var i in needed.Concat(mine).Where(i => i.Kind is Kind.Function or Kind.Data && i.Name != "main").OrderBy(i => i.Name, StringComparer.Ordinal)) sb.Append(i.Kind == Kind.Data ? "extern " : "").Append(i.Head).Append(";\n");
            foreach (var i in needed.Where(i => i.Kind == Kind.Declaration).OrderBy(i => i.Name, StringComparer.Ordinal)) sb.Append(i.Text).Append('\n');
            foreach (var i in needed.Where(i => i.Kind == Kind.Inline).OrderBy(i => i.Name, StringComparer.Ordinal)) sb.Append(i.Head).Append(";\n");
            foreach (var i in needed.Where(i => i.Kind == Kind.Inline).OrderBy(i => i.Name, StringComparer.Ordinal)) sb.Append(i.Text).Append('\n');
            foreach (var i in mine.Where(i => i.Kind == Kind.Data).OrderBy(i => i.Name, StringComparer.Ordinal)) sb.Append(Public(i.Text)).Append('\n');
            foreach (var i in mine.Where(i => i.Kind == Kind.Function).OrderBy(i => i.Name, StringComparer.Ordinal)) sb.Append(Public(i.Text)).Append('\n');
            return sb.ToString();
        }
    }

    /// <summary>The items of the program, each with those it names.</summary>
    private static List<Item> Link(string c, StringBuilder prologue)
    {
        var items = Parse(c, prologue);
        // A declaration counts when the function is not in the program but in the runtime.
        var defined = items.Where(i => i.Kind != Kind.Declaration).Select(i => i.Name).ToHashSet();
        var byName = items.Where(i => i.Kind != Kind.Declaration || !defined.Contains(i.Name)).DistinctBy(i => i.Kind == Kind.Declaration ? i.Name : (object)i).ToLookup(i => i.Name);
        var known = byName.ToDictionary(g => g.Key, g => g.ToArray());
        var lookup = known.GetAlternateLookup<ReadOnlySpan<char>>();
        Parallel.ForEach(items, i =>
        {
            i.Uses = Names(i.Text, i);
            i.HeadUses = i.Kind is Kind.Function or Kind.Data ? Names(i.Head, i) : i.Uses;
        });
        return items;

        List<Item> Names(string text, Item self)
        {
            var found = new HashSet<Item>();
            foreach (var (start, end) in Identifiers(text))
                if (lookup.TryGetValue(text.AsSpan(start, end - start), out var defs)) foreach (var d in defs) if (d != self) found.Add(d);
            return [.. found];
        }
    }

    /// <summary>For each function, a text that changes when something it can reach does: its own code, a function it calls, a type or a value.</summary>
    public static List<string> Fingerprints(string c, IReadOnlyList<string> functions)
    {
        var items = Link(c, new());
        var hashes = new byte[items.Count][];
        // Where the code is does not matter, only what it does.
        Parallel.ForEach(items, i => hashes[i.Index] = SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', i.Text.Split('\n').Where(l => !l.StartsWith("#line"))))));
        var byName = items.Where(i => i.Kind == Kind.Function).ToDictionary(i => i.Name);
        var results = new string[functions.Count];
        Parallel.For(0, functions.Count, f =>
        {
            var first = byName[functions[f]];
            var seen = new HashSet<Item> { first };
            var pending = new Stack<Item>([first]);
            while (pending.TryPop(out var i)) foreach (var u in i.Uses) if (seen.Add(u)) pending.Push(u);
            using var h = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            foreach (var i in seen.OrderBy(i => i.Name, StringComparer.Ordinal).ThenBy(i => i.Index)) h.AppendData(hashes[i.Index]);
            results[f] = Convert.ToHexStringLower(h.GetHashAndReset())[..32];
        });
        return [.. results];
    }

    private static bool InLibrary(string file) => file.StartsWith(Path.Combine(Frontend.Root, "lib") + Path.DirectorySeparatorChar, StringComparison.Ordinal) || file == "<generated>";

    /// <summary>Other files must reach it.</summary>
    private static string Public(string text)
    {
        int at = 0;
        while (at < text.Length && text[at] == '#') at = text.IndexOf('\n', at) + 1;
        while (at < text.Length && char.IsWhiteSpace(text[at])) at++;
        return string.CompareOrdinal(text, at, "static ", 0, 7) == 0 ? text.Remove(at, 7) : text;
    }

    private static IEnumerable<(int Start, int End)> Identifiers(string s)
    {
        for (int i = 0; i < s.Length;)
        {
            char c = s[i];
            if (char.IsAsciiLetter(c) || c == '_')
            {
                int start = i;
                while (i < s.Length && (char.IsAsciiLetterOrDigit(s[i]) || s[i] == '_')) i++;
                yield return (start, i);
            }
            else if (char.IsAsciiDigit(c)) while (i < s.Length && (char.IsAsciiLetterOrDigit(s[i]) || s[i] is '_' or '.')) i++;
            else i = Skip(s, i);
        }
    }

    /// <summary>The position after the character, or after the text, comment or directive that starts there.</summary>
    private static int Skip(string s, int i)
    {
        switch (s[i])
        {
            case '"' or '\'':
                char q = s[i++];
                while (i < s.Length && s[i] != q) i += s[i] == '\\' ? 2 : 1;
                return i + 1;
            case '/' when i + 1 < s.Length && s[i + 1] == '/': return s.IndexOf('\n', i) is >= 0 and var n ? n : s.Length;
            case '/' when i + 1 < s.Length && s[i + 1] == '*': return s.IndexOf("*/", i + 2, StringComparison.Ordinal) is >= 0 and var e ? e + 2 : s.Length;
            case '#' when i == 0 || s[i - 1] == '\n':
                // The names in a macro count; the file in a `#line` does not.
                return string.CompareOrdinal(s, i, "#line", 0, 5) == 0 ? s.IndexOf('\n', i) is >= 0 and var l ? l : s.Length : i + 1;
            default: return i + 1;
        }
    }

    private static List<Item> Parse(string s, StringBuilder prologue)
    {
        var items = new List<Item>();
        var types = new Dictionary<string, int>();
        var before = new StringBuilder(); // directives for the next item
        string? line = null, file = null;
        for (int i = 0; ;)
        {
            while (i < s.Length && (char.IsWhiteSpace(s[i]) || s[i] == '/')) i = char.IsWhiteSpace(s[i]) ? i + 1 : Skip(s, i);
            if (i >= s.Length) return items;
            if (s[i] == '#')
            {
                int end = s.IndexOf('\n', i);
                var d = s[i..end];
                i = end + 1;
                if (d.StartsWith("#include")) prologue.Append(d).Append('\n');
                else if (d.StartsWith("#line")) { line = d; int q = d.IndexOf('"'); if (q > 0) file = d[(q + 1)..^1].Replace("\\\\", "\\"); }
                else if (d.StartsWith("#undef") && items.Count > 0) items[^1] = items[^1] with { Text = items[^1].Text + "\n" + d };
                else before.Append(d).Append('\n');
                continue;
            }
            int start = i, depth = 0, head = -1;
            bool function = false;
            char last = ' ';
            for (; i < s.Length;)
            {
                char c = s[i];
                if (c == '{' && depth == 0) { if (head < 0) head = i; function |= last == ')'; }
                else if (c == '=' && depth == 0 && head < 0) head = i;
                if (c is '{' or '(' or '[') depth++;
                else if (c is '}' or ')' or ']') depth--;
                if (depth == 0 && (c == ';' || c == '}' && function)) { i++; break; }
                if (!char.IsWhiteSpace(c)) last = c;
                i = Skip(s, i);
            }
            var text = s[start..i];
            if (head < 0) head = i - 1;
            var h = s[start..head].TrimEnd();
            bool type = text.StartsWith("typedef ") || text.StartsWith("struct ") && s[head] == '{' && !function;
            if (type) { types[LastName(h)] = items.Count; items.Add(new(items.Count, Kind.Type, LastName(h), text, h, null)); continue; }
            bool inline = h.StartsWith("static inline ");
            if (!inline && h.StartsWith("static ")) h = h[7..];
            int paren = h.IndexOf('(');
            // What must be true of a type goes with it.
            if (text.StartsWith("_Static_assert("))
            {
                var about = text[(text.IndexOf("of(", StringComparison.Ordinal) + 3)..].TrimStart();
                if (about.StartsWith("struct ")) about = about[7..];
                if (types.TryGetValue(about[..about.IndexOfAny([',', ')'])], out int t)) items[t] = items[t] with { Text = items[t].Text + "\n" + text };
                continue;
            }
            // A function without a body, or a value defined elsewhere.
            if (s[head] == ';' && (paren >= 0 || h.StartsWith("extern "))) { items.Add(new(items.Count, Kind.Declaration, LastName(paren >= 0 ? h[..paren] : h), text, h, null)); continue; }
            text = before + (line is null ? "" : line + "\n") + text;
            before.Clear();
            items.Add(new(items.Count, function ? inline ? Kind.Inline : Kind.Function : Kind.Data, LastName(function ? h[..paren] : h), text, h, function ? file : null));
        }
    }

    private static string LastName(string head)
    {
        int end = head.Length;
        if (head.EndsWith(']')) end = head.LastIndexOf('[');
        while (end > 0 && !(char.IsAsciiLetterOrDigit(head[end - 1]) || head[end - 1] == '_')) end--;
        int start = end;
        while (start > 0 && (char.IsAsciiLetterOrDigit(head[start - 1]) || head[start - 1] == '_')) start--;
        return head[start..end];
    }
}
