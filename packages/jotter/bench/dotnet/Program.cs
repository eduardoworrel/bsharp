// The same work as `ours/src/main.bs`, with Newtonsoft.Json and System.Text.Json.
// Each library gets the text in the form it reads best: a string for Newtonsoft.Json, UTF-8 for System.Text.Json.
using System.Diagnostics;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Stj = System.Text.Json.JsonSerializer;

string library = args[0], op = args[1];
double seconds = double.Parse(args[3]);
string? save = args.Length > 4 ? args[4] : null;
bool once = seconds == 0;
byte[] utf8 = []; string text = "";
if (library.StartsWith("newtonsoft")) text = File.ReadAllText(args[2]); else utf8 = File.ReadAllBytes(args[2]);
string written = ""; byte[] bytes = [];
// Neither JSON library of the comparison looks for dates in untyped text by default except this one: "newtonsoft" has that off, "newtonsoft-default" on.
var settings = new JsonSerializerSettings { DateParseHandling = library == "newtonsoft" ? DateParseHandling.None : DateParseHandling.DateTime };
// Text outside ASCII is written as it is, like the others do.
var relaxed = new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
var generated = new Generated(new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });

JToken Load() { using var r = new JsonTextReader(new StringReader(text)) { DateParseHandling = settings.DateParseHandling }; return JToken.Load(r); }

switch ((library.Replace("-default", "")) + " " + op)
{
    case "newtonsoft small":
        var o = JObject.Parse(text);
        o["retries"] = (int)o["retries"]! + 1;
        written = o.ToString();
        Console.WriteLine(written.Length);
        break;
    case "stj small":
        var n = JsonNode.Parse(utf8)!;
        n["retries"] = (int)n["retries"]! + 1;
        written = n.ToJsonString(new JsonSerializerOptions { WriteIndented = true, TypeInfoResolver = generated });
        Console.WriteLine(written.Length);
        break;
    case "newtonsoft tree-read": Measure(() => Visit(Load())); break;
    case "newtonsoft tree-write": { var t = Load(); Measure(() => { written = t.ToString(Formatting.None); return written.Length; }); break; }
    case "newtonsoft typed-read": Measure(() => Total(JsonConvert.DeserializeObject<List<Person>>(text, settings)!)); break;
    case "newtonsoft typed-write": { var t = JsonConvert.DeserializeObject<List<Person>>(text, settings)!; Measure(() => { written = JsonConvert.SerializeObject(t); return written.Length; }); break; }
    case "stj tree-read": Measure(() => VisitNode(JsonNode.Parse(utf8))); break;
    case "stj-document tree-read": Measure(() => { using var d = JsonDocument.Parse(utf8); return VisitElement(d.RootElement); }); break;
    case "stj tree-write": { var t = JsonNode.Parse(utf8)!; VisitNode(t); Measure(() => { bytes = Stj.SerializeToUtf8Bytes(t, relaxed); return bytes.Length; }); break; }
    case "stj typed-read": Measure(() => Total(Stj.Deserialize<List<Person>>(utf8)!)); break;
    case "stj typed-write": { var t = Stj.Deserialize<List<Person>>(utf8)!; Measure(() => { bytes = Stj.SerializeToUtf8Bytes(t, relaxed); return bytes.Length; }); break; }
    case "stj-generated typed-read": Measure(() => Total(Stj.Deserialize(utf8, Generated.Default.ListPerson)!)); break;
    case "stj-generated typed-write": { var t = Stj.Deserialize(utf8, Generated.Default.ListPerson)!; Measure(() => { bytes = Stj.SerializeToUtf8Bytes(t, generated.ListPerson); return bytes.Length; }); break; }
}
if (save != null) { if (bytes.Length > 0) File.WriteAllBytes(save, bytes); else File.WriteAllText(save, written); }

void Measure(Func<long> work)
{
    long check = 0;
    if (once) { check = work(); Console.WriteLine($"{op} {check}"); return; }
    var times = new List<long>();
    var all = Stopwatch.StartNew();
    while (all.Elapsed.TotalSeconds < seconds || times.Count < 5)
    {
        var one = Stopwatch.StartNew();
        check = work();
        times.Add((long)one.Elapsed.TotalNanoseconds);
    }
    // The first half warms up.
    var kept = times.Skip(times.Count / 2).Order().ToList();
    Console.WriteLine($"{kept[kept.Count / 2]} {check}");
}

// Goes through every value, so that no library gains by leaving work for later.
static long Visit(JToken t)
{
    long n = 1;
    switch (t)
    {
        case JObject o: foreach (var p in o) n += p.Key.Length > 0 ? Visit(p.Value!) : 0; break;
        case JArray a: foreach (var x in a) n += Visit(x); break;
        case JValue v: if (v.Type == JTokenType.Integer) n += (long)v & 1; else if (v.Type == JTokenType.Float) n += (double)v > 0 ? 1 : 0; break;
    }
    return n;
}
static long VisitNode(JsonNode? t)
{
    long n = 1;
    switch (t)
    {
        case JsonObject o: foreach (var p in o) n += p.Key.Length > 0 ? VisitNode(p.Value) : 0; break;
        case JsonArray a: foreach (var x in a) n += VisitNode(x); break;
        case JsonValue v:
            if (v.GetValueKind() == JsonValueKind.Number) { if (v.TryGetValue(out long i)) n += i & 1; else n += v.GetValue<double>() > 0 ? 1 : 0; }
            else if (v.GetValueKind() == JsonValueKind.String) n += v.GetValue<string>().Length >= 0 ? 0 : 1;
            break;
    }
    return n;
}
static long VisitElement(JsonElement t)
{
    long n = 1;
    switch (t.ValueKind)
    {
        case JsonValueKind.Object: foreach (var p in t.EnumerateObject()) n += p.Name.Length > 0 ? VisitElement(p.Value) : 0; break;
        case JsonValueKind.Array: foreach (var x in t.EnumerateArray()) n += VisitElement(x); break;
        case JsonValueKind.Number: if (t.TryGetInt64(out long i)) n += i & 1; else n += t.GetDouble() > 0 ? 1 : 0; break;
        case JsonValueKind.String: n += t.GetString()!.Length >= 0 ? 0 : 1; break;
    }
    return n;
}
static long Total(List<Person> all) { long n = 0; foreach (var p in all) n += p.age + p.tags.Count + p.friends.Count + (p.latitude > 0 ? 1 : 0); return n; }

public record Friend(int id, string name);
public record Person(string _id, int index, string guid, bool isActive, string balance, string picture, int age, string eyeColor, string name, string gender,
    string company, string email, string phone, string address, string about, string registered, double latitude, double longitude,
    List<string> tags, List<Friend> friends, string greeting, string favoriteFruit);

[JsonSerializable(typeof(List<Person>))]
[JsonSerializable(typeof(JsonNode))]
[JsonSerializable(typeof(int))]
partial class Generated : JsonSerializerContext;
