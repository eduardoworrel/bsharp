// Says what Newtonsoft.Json does with each case. `compare.bs` does the same with Jotter, and `run.py` compares the two.
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

var load = new JsonLoadSettings { CommentHandling = CommentHandling.Ignore, LineInfoHandling = LineInfoHandling.Ignore };
JToken Parse(string s)
{
    using var r = new JsonTextReader(new StringReader(s)) { DateParseHandling = DateParseHandling.None };
    var t = JToken.Load(r, load);
    while (r.Read()) { }
    return t;
}
string Try(Func<string> f) { try { return f(); } catch (JsonException e) { return "! " + e.Message; } catch (Exception e) { return "!! " + e.GetType().Name; } }
string Show(string s) => s.Replace("\\", "\\\\").Replace("\n", "\\n").Replace("\r", "\\r");

var o = new StringBuilder();
foreach (var line in File.ReadLines(args[0]))
{
    var c = JsonConvert.DeserializeObject<string[]>(line);
    string a = c[1], b = c.Length > 2 ? c[2] : "", result = c[0] switch
    {
        "parse" => Try(() => Parse(a).ToString(Formatting.None)),
        "indented" => Try(() => Parse(a).ToString(Formatting.Indented)),
        "tokens" => Try(() =>
        {
            using var r = new JsonTextReader(new StringReader(a)) { DateParseHandling = DateParseHandling.None };
            var sb = new StringBuilder();
            try { while (r.Read()) sb.Append($"{r.TokenType} {(r.TokenType is JsonToken.Float ? JsonConvert.ToString(r.Value) : r.Value)} {r.Depth} '{r.Path}' {r.LineNumber}:{r.LinePosition};"); }
            catch (JsonReaderException e) { sb.Append("! " + e.Message); }
            return sb.ToString();
        }),
        "path" => Try(() => string.Join(" ; ", Parse(a).SelectTokens(b).Select(t => t.ToString(Formatting.None)))),
        "strict" => Try(() => string.Join(" ; ", Parse(a).SelectTokens(b, true).Select(t => t.ToString(Formatting.None)))),
        "merge" => Try(() => { var x = (JContainer)Parse(a); x.Merge(Parse(b)); return x.ToString(Formatting.None); }),
        "union" => Try(() => { var x = (JContainer)Parse(a); x.Merge(Parse(b), new JsonMergeSettings { MergeArrayHandling = MergeArrayHandling.Union }); return x.ToString(Formatting.None); }),
        "overlay" => Try(() => { var x = (JContainer)Parse(a); x.Merge(Parse(b), new JsonMergeSettings { MergeArrayHandling = MergeArrayHandling.Merge, MergeNullValueHandling = MergeNullValueHandling.Merge }); return x.ToString(Formatting.None); }),
        "equal" => Try(() => JToken.DeepEquals(Parse(a), Parse(b)).ToString()),
        "html" => JsonConvert.ToString(a, '"', StringEscapeHandling.EscapeHtml),
        "ascii" => JsonConvert.ToString(a, '"', StringEscapeHandling.EscapeNonAscii),
        "names" => new Newtonsoft.Json.Serialization.CamelCaseNamingStrategy(true, true).GetPropertyName(a, false) + " " + new Newtonsoft.Json.Serialization.SnakeCaseNamingStrategy(true, true).GetPropertyName(a, false) + " " + new Newtonsoft.Json.Serialization.KebabCaseNamingStrategy(true, true).GetPropertyName(a, false),
        "typed" => Try(() => JsonConvert.SerializeObject(JsonConvert.DeserializeObject<Thing>(a, new JsonSerializerSettings { DateParseHandling = DateParseHandling.None }))),
        _ => "?",
    };
    o.Append(Show(result)).Append('\n');
}
File.WriteAllText(args[1], o.ToString());

class Part { public string Name; public int Count; public double? Price; }
class Thing
{
    [JsonProperty(Required = Required.Always)] public int Id;
    [JsonProperty(Required = Required.Always)] public string Name;
    public string Note;
    public bool Active;
    public double Ratio = 1.5;
    public decimal Total;
    public List<Part> Parts = new();
    public Dictionary<string, long> Sizes = new();
    public int[] Codes = [];
    public Kind Kind;
    public int? Maybe;
}
enum Kind { Small, Big }
