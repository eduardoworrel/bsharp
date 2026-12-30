using System.Text.Json.Nodes;

namespace BSharp.Tools;

/// <summary>The debug map of a program, as `CGen.Debug.cs` writes it.</summary>
internal sealed class DebugInfo
{
    public sealed record Field(string Name, TypeInfo Type, long Offset, bool Nullable);
    public sealed record Variable(string? C, string Name, TypeInfo Type, string Kind, bool Nullable, long Offset, int From, int To);
    public sealed class FunctionInfo
    {
        public required string C { get; init; }
        public required string Name { get; init; }
        public string? File { get; init; }
        public int Line { get; init; }
        public bool Library { get; init; }
        public List<Variable> Locals { get; } = [];
        public List<Variable> Captures { get; } = [];
    }

    public sealed class TypeInfo
    {
        public required long Id { get; init; }
        public string Name = "", Kind = "", Def = "";
        public int Size, Align = 1, Payload;
        public bool Owns, Signed, Record, Refinement, Boxed;
        public TypeInfo? Elem, Underlying;
        public List<Field> Fields = [];
        public List<TypeInfo> Cases = [];
        public Dictionary<string, string> Values = [], Getters = [];
        public bool IsObject => Kind is "class" or "interface";
    }

    public Dictionary<string, FunctionInfo> Functions { get; } = [];
    public Dictionary<long, TypeInfo> Types { get; } = [];
    public List<(string C, string Name, TypeInfo Type)> Statics { get; } = [];

    public DebugInfo(string path)
    {
        if (JsonNode.Parse(File.ReadAllText(path)) is not JsonObject root || root.Int("version") != 1) throw new DebugError($"`{path}` was written by another version of the compiler; build the program again");
        foreach (var (id, _) in root["types"]!.AsObject()) Types[long.Parse(id)] = new TypeInfo { Id = long.Parse(id) };
        TypeInfo? Type(JsonNode? n, string key) => n.Long(key) is { } id ? Types[id] : null;
        foreach (var (id, n) in root["types"]!.AsObject())
        {
            var t = Types[long.Parse(id)];
            (t.Name, t.Kind, t.Def) = (n.Str("name")!, n.Str("kind")!, n.Str("def") ?? "");
            (t.Size, t.Align, t.Payload) = (n.Int("size") ?? 0, n.Int("align") ?? 1, n.Int("payload") ?? 0);
            (t.Owns, t.Signed, t.Record, t.Refinement, t.Boxed) = (n.Flag("owns"), n.Flag("signed"), n.Flag("record"), n.Flag("refinement"), n.Flag("boxed"));
            (t.Elem, t.Underlying) = (Type(n, "elem"), Type(n, "underlying"));
            t.Fields = [.. n.At("fields").Items().Select(f => new Field(f.Str("name")!, Type(f, "type")!, f.Int("offset")!.Value, f.Flag("nullable")))];
            t.Cases = [.. n.At("cases").Items().Select(c => Types[c.GetValue<long>()])];
            if (n.At("values") is JsonObject values) foreach (var (k, v) in values) t.Values[k] = v!.GetValue<string>();
            if (n.At("getters") is JsonObject getters) foreach (var (k, v) in getters) t.Getters[k] = v!.GetValue<string>();
        }
        foreach (var (c, n) in root["functions"]!.AsObject())
        {
            var f = Functions[c] = new FunctionInfo { C = c, Name = n.Str("name")!, File = n.Str("file"), Line = n.Int("line") ?? 0, Library = n.Flag("library") };
            Variable Read(JsonNode v) => new(v.Str("c"), v.Str("name")!, Type(v, "type")!, v.Str("kind")!, v.Flag("nullable"), v.Int("offset") ?? 0, v.Int("from") ?? 0, v.Int("to") ?? int.MaxValue);
            f.Locals.AddRange(n.At("locals").Items().Select(Read));
            f.Captures.AddRange(n.At("captures").Items().Select(Read));
        }
        foreach (var (c, n) in root["statics"]!.AsObject()) Statics.Add((c, n.Str("name")!, Type(n, "type")!));
    }

    public TypeInfo? Primitive(string name) => Types.Values.FirstOrDefault(t => t.Name == name);
}
