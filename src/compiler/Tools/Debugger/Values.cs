using System.Globalization;
using System.Text;
using static BSharp.Tools.DebugInfo;

namespace BSharp.Tools;

/// <summary>A value of the program: a type at an address, or a constant computed by the debugger.</summary>
internal sealed record Value(TypeInfo? Type, ulong Address, bool Nullable = false, object? Constant = null, bool Fresh = false)
{
    public bool IsConstant => Type is null;
    public static Value Of(object? constant) => new(null, 0, true, constant);
}

/// <summary>Reads B# values from the memory of the program.</summary>
internal sealed class Inspector(Backend backend, DebugInfo info)
{
    private const int MaxText = 4096, MaxItems = 100, Preview = 6;
    /// <summary>What a place holds after its value was moved away.</summary>
    public const string Moved = "<moved>", Unset = "<not set yet>";

    public DebugInfo Info => info;

    // ---- shape ----

    /// <summary>Goes through borrows and refinements to the value itself.</summary>
    public Value Bare(Value v)
    {
        while (v.Type is { } t)
        {
            if (t.Kind == "view") v = v with { Type = t.Elem! };
            else if (t.Kind == "ref") v = v with { Type = t.Elem!, Address = backend.Pointer(v.Address) };
            else if (t.Refinement && t.Fields.Count == 1) v = v with { Type = t.Fields[0].Type, Address = v.Address + (ulong)t.Fields[0].Offset };
            else break;
        }
        return v;
    }

    /// <summary>The object behind a reference, with its real type; or null.</summary>
    public Value? Object(Value v)
    {
        ulong p = backend.Pointer(v.Address);
        if (p == 0) return null;
        var symbol = backend.Symbol(backend.Pointer(p));
        if (symbol.Length > 2 && symbol[0] == 't' && long.TryParse(symbol.AsSpan(2), out long id) && info.Types.TryGetValue(id, out var real))
        {
            if (symbol[1] == 'i') return new Value(real, p);
            if (symbol[1] is 'b' or 'v') return new Value(real, p + (ulong)((8 + real.Align - 1) / real.Align * real.Align)); // boxed
        }
        return new Value(v.Type, p);
    }

    /// <summary>The case an enum with payload holds, or null if the tag is not valid.</summary>
    public Value? Case(Value v)
    {
        var t = v.Type!;
        int tag = BitConverter.ToInt32(backend.Read(v.Address, 4));
        if (tag < 0 || tag >= t.Cases.Count) return null;
        ulong at = v.Address + (ulong)t.Payload;
        return new Value(t.Cases[tag], t.Boxed ? backend.Pointer(at) : at);
    }

    /// <summary>Elements in order: how many, of what type and where each one is.</summary>
    public sealed record Items(long Count, TypeInfo Elem, Func<long, ulong> At);

    /// <summary>Elements of an array or a collection that has only elements.</summary>
    public Items? Sequence(Value v)
    {
        v = Bare(v);
        if (v.Type is not { } t) return null;
        if (t.Kind == "array") return Dense(backend.Pointer(v.Address), BitConverter.ToInt64(backend.Read(v.Address + 8, 8)), t.Elem!);
        if (!t.IsObject || !t.Def.StartsWith("System.Collections.Generic.") || Object(v) is not { } o) return null;
        switch (t.Def["System.Collections.Generic.".Length..])
        {
            case "List": return Dense(backend.Pointer(Member(o, "_items").Address), Number(o, "_count"), Member(o, "_items").Type!.Elem!);
            case "Queue":
                var (first, elem) = (backend.Pointer(Member(o, "_items").Address), Member(o, "_items").Type!.Elem!);
                long head = Number(o, "_head"), capacity = Number(o, "_capacity");
                return new(Number(o, "_count"), elem, i => first + (ulong)((head + i) % capacity * elem.Size));
            case "Stack": return Sequence(Member(o, "_items")) is { } s ? s with { At = i => s.At(s.Count - 1 - i) } : null; // the top first
            case "HashSet" or "SortedSet": return Entries(Member(o, "_map"))?.Keys;
        }
        return null;
    }

    private static Items Dense(ulong first, long count, TypeInfo elem) => new(count, elem, i => first + (ulong)(i * elem.Size));
    private long Number(Value o, string field) => (long)Scalar(Member(o, field))!;

    /// <summary>Keys and values of a sorted dictionary, which keeps them in blocks.</summary>
    private (Items Keys, Items Values) Sorted(Value o)
    {
        long count = Number(o, "_count");
        var blocks = Member(o, "_blocks");
        var block = blocks.Type!.Elem!;
        ulong first = backend.Pointer(blocks.Address);
        var starts = new List<long> { 0 }; // position of the first entry of each block read so far
        ulong Find(long i, string field)
        {
            Value At(int b) => new(block, first + (ulong)(b * block.Size));
            while (starts[^1] <= i)
            {
                long n = Number(At(starts.Count - 1), "Count");
                if (n <= 0) throw new DebugError("the dictionary is being changed");
                starts.Add(starts[^1] + n);
            }
            int b = starts.BinarySearch(i) is >= 0 and var x ? x : ~starts.BinarySearch(i) - 1;
            var items = Member(At(b), field);
            return backend.Pointer(items.Address) + (ulong)((i - starts[b]) * items.Type!.Elem!.Size);
        }
        TypeInfo Elem(string field) => Member(new(block, first), field).Type!.Elem!;
        return (new(count, Elem("Keys"), i => Find(i, "Keys")), new(count, Elem("Values"), i => Find(i, "Values")));
    }

    /// <summary>Keys and values of a dictionary, in its order.</summary>
    public (Items Keys, Items Values)? Entries(Value v)
    {
        v = Bare(v);
        if (v.Type is not { IsObject: true, Def: "System.Collections.Generic.Dictionary" or "System.Collections.Generic.SortedDictionary" } || Object(v) is not { } o) return null;
        if (v.Type.Def.EndsWith("SortedDictionary", StringComparison.Ordinal)) return Sorted(o);
        long count = Number(o, "_count"), used = Number(o, "_used");
        var pairs = Member(o, "_pairs");
        var pair = pairs.Type!.Elem!;
        ulong first = backend.Pointer(pairs.Address);
        Value key = Member(new(pair, first), "Key"), value = Member(new(pair, first), "Value");
        ulong hashes = backend.Pointer(Member(o, "_hashes").Address);
        // Removed entries stay in place with a zero hash, so positions are looked up only as far as needed.
        var live = new List<long>();
        long next = 0;
        long Entry(long i)
        {
            if (count == used) return i;
            while (live.Count <= i)
            {
                if (next >= used) throw new DebugError("the dictionary is being changed");
                int n = (int)Math.Min(64, used - next);
                var block = backend.Read(hashes + (ulong)(next * 8), n * 8);
                for (int j = 0; j < n; j++) if (BitConverter.ToUInt64(block, j * 8) != 0) live.Add(next + j);
                next += n;
            }
            return live[(int)i];
        }
        return (new(count, key.Type!, i => key.Address + (ulong)(Entry(i) * pair.Size)), new(count, value.Type!, i => value.Address + (ulong)(Entry(i) * pair.Size)));
    }

    public Value Element(Items s, long i) => new(s.Elem, s.At(i));

    /// <summary>Text, null for a null string.</summary>
    public string? Text(Value v)
    {
        if (v.IsConstant) return v.Constant as string;
        v = Bare(v);
        ulong p = backend.Pointer(v.Address);
        if (p == 0) return null;
        int n = BitConverter.ToInt32(backend.Read(v.Address + 8, 4));
        return Encoding.UTF8.GetString(backend.Read(p, Math.Min(n, MaxText)));
    }

    /// <summary>A number, bool, char or enum as a .NET value.</summary>
    public object? Scalar(Value v)
    {
        if (v.IsConstant) return v.Constant;
        v = Bare(v);
        var t = v.Type!;
        if (t.Kind == "enum") return Scalar(v with { Type = t.Underlying });
        if (t.Kind is not ("bool" or "char" or "int" or "float")) return null;
        var b = backend.Read(v.Address, t.Size);
        return (t.Kind, t.Size, t.Signed) switch
        {
            ("bool", _, _) => b[0] != 0,
            ("char", _, _) => new Rune(Rune.IsValid(BitConverter.ToInt32(b)) ? BitConverter.ToInt32(b) : 0xfffd),
            ("float", 4, _) => (double)BitConverter.ToSingle(b),
            ("float", _, _) => BitConverter.ToDouble(b),
            (_, 1, true) => (long)(sbyte)b[0],
            (_, 1, false) => (long)b[0],
            (_, 2, true) => (long)BitConverter.ToInt16(b),
            (_, 2, false) => (long)BitConverter.ToUInt16(b),
            (_, 4, true) => (long)BitConverter.ToInt32(b),
            (_, 4, false) => (long)BitConverter.ToUInt32(b),
            (_, _, true) => BitConverter.ToInt64(b),
            _ => BitConverter.ToUInt64(b) is var u && u <= long.MaxValue ? (long)u : u,
        };
    }

    public bool IsNull(Value v)
    {
        if (v.IsConstant) return v.Constant is null;
        v = Bare(v);
        return v.Type!.Kind switch
        {
            "string" or "array" or "class" or "interface" or "delegate" or "pointer" => backend.Pointer(v.Address) == 0,
            "struct" when v.Type.Def == "System.Nullable" => backend.Read(v.Address + (ulong)v.Type.Fields.First(f => f.Name == "hasValue").Offset, 1)[0] == 0,
            _ => false,
        };
    }

    /// <summary>A move leaves the place all zero. That is only a sign of a move when the type has no valid value like that.</summary>
    private bool IsEmptied(Value v)
    {
        var t = v.Type!;
        if (!t.Owns || v.Nullable) return false;
        if (t.Kind is "string" or "array" or "class" or "interface" or "delegate") return backend.Pointer(v.Address) == 0;
        if (t.Kind == "sum") return t.Cases.Count > 0 && t.Cases[0].Owns && backend.Read(v.Address, t.Size).All(b => b == 0);
        return t.Kind is "struct" or "case" && t.Def is not ("System.Nullable" or "System.Result") && t.Fields.Any(f => f.Type.Owns && !f.Nullable) && t.Fields.Where(f => f.Type.Owns && !f.Nullable).All(f => IsEmptied(new Value(f.Type, v.Address + (ulong)f.Offset)));
    }

    // ---- display ----

    public string Show(Value v, int depth = 2)
    {
        try { return ShowCore(v, depth); }
        catch (DebugError e) { return $"<{e.Message}>"; }
    }

    private string ShowCore(Value v, int depth)
    {
        if (v.IsConstant) return Constant(v.Constant);
        v = Bare(v);
        var t = v.Type!;
        if (IsEmptied(v)) return v.Fresh ? Unset : Moved;
        switch (t.Kind)
        {
            case "bool" or "char" or "int" or "float": return Constant(Scalar(v));
            case "enum": var n = Convert.ToString(Scalar(v), CultureInfo.InvariantCulture)!; return t.Values.TryGetValue(n, out var name) ? name : n;
            case "string": return Text(v) is { } s ? Constant(s) : "null";
            case "pointer": return $"0x{backend.Pointer(v.Address):x}";
            case "delegate":
                ulong f = backend.Pointer(v.Address);
                if (f == 0) return "null";
                var code = backend.Symbol(backend.Pointer(f));
                return info.Functions.TryGetValue(Unwrapped(code), out var fn) ? fn.Name + (fn.File != null ? $" ({Path.GetFileName(fn.File)}:{fn.Line})" : "") : t.Name;
        }
        if (Sequence(v) is { } q)
        {
            if (depth == 0) return $"({q.Count}) [{(q.Count > 0 ? "…" : "")}]";
            var items = Enumerable.Range(0, (int)Math.Min(q.Count, Preview)).Select(i => Show(Element(q, i), depth - 1));
            return $"({q.Count}) [{string.Join(", ", items)}{(q.Count > Preview ? ", …" : "")}]";
        }
        if (Entries(v) is { } d)
        {
            if (depth == 0) return $"({d.Keys.Count}) {{{(d.Keys.Count > 0 ? "…" : "")}}}";
            var entries = Enumerable.Range(0, (int)Math.Min(d.Keys.Count, Preview)).Select(i => $"{Show(Element(d.Keys, i), depth - 1)}: {Show(Element(d.Values, i), depth - 1)}");
            return $"({d.Keys.Count}) {{ {string.Join(", ", entries)}{(d.Keys.Count > Preview ? ", …" : "")} }}".Replace("{  }", "{}");
        }
        if (t.IsObject)
        {
            if (Object(v) is not { } o) return "null";
            if (o.Type!.Def == "System.Text.StringBuilder") return Constant(Encoding.UTF8.GetString(Bytes(o)));
            return o.Type.IsObject ? Fields(o, depth) : Show(o, depth);
        }
        if (t.Kind == "sum")
        {
            if (Case(v) is not { } c) return "<not valid>";
            var tag = c.Type!.Name.Split('.')[^1];
            if (c.Type.Fields.Count == 0) return tag;
            return depth == 0 ? tag + "(…)" : $"{tag}({string.Join(", ", Members(c).Select(m => Show(m.Value, depth - 1)))})";
        }
        if (t.Def == "System.Nullable") return IsNull(v) ? "null" : Show(Member(v, "value"), depth);
        if (t.Def == "System.Result") return Scalar(Member(v, "failed")) is true ? "error: " + Show(Member(v, "error"), depth) : Show(Member(v, "value"), depth);
        if (t.Def == "System.Unit") return "()";
        if (t.Def == "System.ValueTuple") return "(" + string.Join(", ", Members(v).Select(m => Show(m.Value, Math.Max(0, depth - 1)))) + ")";
        return Fields(v, depth);
    }

    /// <summary>Thunks that adapt methods to delegates carry the name of the method.</summary>
    private static string Unwrapped(string c) => c.StartsWith("plain_") ? c["plain_".Length..] : c.StartsWith("bound_") ? c["bound_".Length..] : c;

    private byte[] Bytes(Value builder)
    {
        int n = (int)(long)Scalar(Member(builder, "_length"))!;
        return n == 0 ? [] : backend.Read(backend.Pointer(Member(builder, "_data").Address), Math.Min(n, MaxText));
    }

    private string Fields(Value v, int depth)
    {
        var all = Members(v).ToList();
        if (all.Count == 0) return v.Type!.Name;
        if (depth == 0) return v.Type!.Name + " { … }";
        return $"{v.Type!.Name} {{ {string.Join(", ", all.Take(Preview).Select(m => $"{m.Name} = {Show(m.Value, depth - 1)}"))}{(all.Count > Preview ? ", …" : "")} }}";
    }

    public static string Constant(object? c) => c switch
    {
        null => "null",
        bool b => b ? "true" : "false",
        string s => "\"" + Escape(s, '"') + "\"",
        Rune r => "'" + Escape(r.ToString(), '\'') + "'",
        double d => d.ToString("R", CultureInfo.InvariantCulture) is var s && s.All(x => char.IsDigit(x) || x == '-') ? s + ".0" : d.ToString("R", CultureInfo.InvariantCulture),
        _ => Convert.ToString(c, CultureInfo.InvariantCulture)!,
    };

    private static string Escape(string s, char quote)
    {
        var sb = new StringBuilder();
        foreach (char c in s)
            sb.Append(c switch { '\n' => "\\n", '\r' => "\\r", '\t' => "\\t", '\0' => "\\0", '\\' => "\\\\", _ when c == quote => "\\" + c, _ when char.IsControl(c) => $"\\u{(int)c:x4}", _ => c.ToString() });
        return sb.ToString();
    }

    public string TypeName(Value v)
    {
        if (v.IsConstant) return v.Constant switch { string => "string", bool => "bool", Rune => "char", double => "double", long => "long", ulong => "ulong", _ => "" };
        var t = v.Type!;
        try { if (Bare(v) is { Type.IsObject: true } b && Object(b) is { } o && o.Type != b.Type) return $"{t.Name} ({o.Type!.Name})"; } catch (DebugError) { }
        return t.Name;
    }

    // ---- parts ----

    private static IEnumerable<(string Name, Value Value)> Members(Value v) => v.Type!.Fields.Select(f => (f.Name, new Value(f.Type, v.Address + (ulong)f.Offset, f.Nullable)));

    private static Value Member(Value v, string name)
    {
        var f = v.Type!.Fields.First(f => f.Name == name);
        return new Value(f.Type, v.Address + (ulong)f.Offset, f.Nullable);
    }

    /// <summary>What opens under a value: fields, the payload of a case, or elements.</summary>
    public IEnumerable<(string Name, Value Value)> Children(Value v, long start = 0, long count = 0)
    {
        if (v.IsConstant) yield break;
        v = Bare(v);
        if (Sequence(v) is { } q)
        {
            long end = count > 0 ? Math.Min(q.Count, start + count) : Math.Min(q.Count, start + MaxItems);
            for (long i = start; i < end; i++) yield return ($"[{i}]", Element(q, i));
            yield break;
        }
        if (Entries(v) is { } d)
        {
            long end = Math.Min(d.Keys.Count, start + (count > 0 ? count : MaxItems));
            for (long i = start; i < end; i++) yield return ($"[{Show(Element(d.Keys, i), 1)}]", Element(d.Values, i));
            yield break;
        }
        var t = v.Type!;
        if (t.IsObject)
        {
            if (Object(v) is not { } o || o.Type!.Def == "System.Text.StringBuilder") yield break;
            foreach (var m in o.Type.IsObject ? Members(o) : Children(o)) yield return m;
        }
        else if (t.Kind == "sum") { if (Case(v) is { } c) foreach (var m in Members(c)) yield return m; }
        else if (t.Def == "System.Nullable") { if (!IsNull(v)) foreach (var m in Children(Member(v, "value"))) yield return m; }
        else if (t.Def == "System.Result")
        {
            bool failed = Scalar(Member(v, "failed")) is true;
            yield return failed ? ("Error", Member(v, "error")) : ("Value", Member(v, "value"));
        }
        else if (t.Kind is "struct" or "case") foreach (var m in Members(v)) yield return m;
    }

    public bool HasChildren(Value v)
    {
        try { return !v.IsConstant && !IsEmptied(Bare(v)) && Children(v).Any(); }
        catch (DebugError) { return false; }
    }

    /// <summary>Overwrites a plain value. Values that own memory cannot be replaced from outside the program.</summary>
    public void Assign(Value target, object? value)
    {
        if (target.IsConstant) throw new DebugError("this is not a place that can be changed");
        var v = Bare(target);
        var t = v.Type!;
        if (t.Kind == "enum") { v = v with { Type = t.Underlying }; t = t.Underlying!; }
        byte[] bytes;
        try
        {
            bytes = (t.Kind, value) switch
            {
                ("bool", bool b) => [b ? (byte)1 : (byte)0],
                ("char", Rune r) => BitConverter.GetBytes(r.Value),
                ("float", double or long or ulong) when t.Size == 4 => BitConverter.GetBytes(Convert.ToSingle(value)),
                ("float", double or long or ulong) => BitConverter.GetBytes(Convert.ToDouble(value)),
                ("int", long or ulong) => (t.Size, t.Signed) switch
                {
                    (1, true) => [(byte)Convert.ToSByte(value)], (1, false) => [Convert.ToByte(value)],
                    (2, true) => BitConverter.GetBytes(Convert.ToInt16(value)), (2, false) => BitConverter.GetBytes(Convert.ToUInt16(value)),
                    (4, true) => BitConverter.GetBytes(Convert.ToInt32(value)), (4, false) => BitConverter.GetBytes(Convert.ToUInt32(value)),
                    (_, true) => BitConverter.GetBytes(Convert.ToInt64(value)), _ => BitConverter.GetBytes(Convert.ToUInt64(value)),
                },
                _ => throw new DebugError(t.Kind is "bool" or "char" or "float" or "int" ? $"a {TypeName(Value.Of(value))} cannot be stored in a {t.Name}" : $"only numbers, bool, char and simple enums can be changed; `{t.Name}` owns memory"),
            };
        }
        catch (OverflowException) { throw new DebugError($"{Constant(value)} does not fit in {t.Name}"); }
        backend.Write(v.Address, bytes);
    }
}
