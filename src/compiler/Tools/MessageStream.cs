using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace BSharp.Tools;

/// <summary>JSON messages with a Content-Length header: the framing shared by the language server and debug adapter protocols.</summary>
public sealed class MessageStream(Stream input, Stream output)
{
    private static readonly JsonWriterOptions s_options = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private readonly Stream _input = new BufferedStream(input, 1 << 16);
    private readonly Lock _write = new();

    /// <summary>The next message, or null at the end of the stream.</summary>
    public JsonObject? Read()
    {
        int length = -1;
        while (true)
        {
            var line = ReadLine();
            if (line is null) return null;
            if (line.Length == 0) { if (length >= 0) break; continue; }
            const string Header = "Content-Length:";
            if (line.StartsWith(Header, StringComparison.OrdinalIgnoreCase) && int.TryParse(line.AsSpan(Header.Length).Trim(), out int n)) length = n;
        }
        var body = new byte[length];
        try { _input.ReadExactly(body); }
        catch (EndOfStreamException) { return null; }
        return JsonNode.Parse(body) as JsonObject;
    }

    private string? ReadLine()
    {
        var sb = new StringBuilder();
        while (true)
        {
            int b = _input.ReadByte();
            if (b < 0) return null;
            if (b == '\n') return sb.ToString();
            if (b != '\r') sb.Append((char)b);
        }
    }

    public void Write(JsonNode message)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer, s_options)) message.WriteTo(writer);
        var body = buffer.GetBuffer().AsSpan(0, (int)buffer.Length);
        lock (_write)
        {
            output.Write(Encoding.ASCII.GetBytes($"Content-Length: {body.Length}\r\n\r\n"));
            output.Write(body);
            output.Flush();
        }
    }
}

internal static class JsonExtensions
{
    public static string? Str(this JsonNode? n, string key) => n is JsonObject o && o[key] is JsonValue v && v.TryGetValue(out string? s) ? s : null;
    public static int? Int(this JsonNode? n, string key) => n is JsonObject o && o[key] is JsonValue v ? v.TryGetValue(out int i) ? i : v.TryGetValue(out double d) ? (int)d : null : null;
    public static long? Long(this JsonNode? n, string key) => n is JsonObject o && o[key] is JsonValue v && v.TryGetValue(out long i) ? i : null;
    public static bool Flag(this JsonNode? n, string key) => n is JsonObject o && o[key] is JsonValue v && v.TryGetValue(out bool b) && b;
    public static JsonNode? At(this JsonNode? n, params string[] path)
    {
        foreach (var p in path) n = (n as JsonObject)?[p];
        return n;
    }
    public static IEnumerable<JsonNode> Items(this JsonNode? n) => n is JsonArray a ? a.OfType<JsonNode>() : [];
    public static JsonArray ToJson(this IEnumerable<JsonNode?> items) => new([.. items]);
}
