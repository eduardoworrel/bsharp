using System.Text.Json.Nodes;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;

namespace BSharp.Tools;

/// <summary>Conversions between Roslyn's positions and the protocol's.</summary>
internal static class Positions
{
    public static int Offset(SourceText text, LinePosition p)
    {
        if (p.Line >= text.Lines.Count) return text.Length;
        var line = text.Lines[Math.Max(0, p.Line)];
        return Math.Min(line.Start + p.Character, line.End);
    }
    public static int Offset(SourceText text, JsonNode? p) => Offset(text, Read(p));
    public static TextSpan Span(SourceText text, LinePositionSpan r) => TextSpan.FromBounds(Offset(text, r.Start), Math.Max(Offset(text, r.Start), Offset(text, r.End)));
    public static LinePosition Read(JsonNode? p) => new(p.Int("line") ?? 0, p.Int("character") ?? 0);
    public static LinePositionSpan ReadRange(JsonNode? r) => new(Read(r.At("start")), Read(r.At("end")));

    public static JsonObject Json(LinePosition p) => new() { ["line"] = p.Line, ["character"] = p.Character };
    public static JsonObject Json(LinePositionSpan r) => new() { ["start"] = Json(r.Start), ["end"] = Json(r.End) };
    public static JsonObject Json(SourceText text, TextSpan s) => Json(text.Lines.GetLinePositionSpan(s));

    public static JsonObject LocationJson(Location l) => new() { ["uri"] = Uri(l.SourceTree!.FilePath), ["range"] = Json(l.SourceTree.GetText(), l.SourceSpan) };

    /// <summary>A document that was never saved has its URI for a path, and is a program by itself.</summary>
    public static bool IsUnsaved(string path) => path.StartsWith("untitled:", StringComparison.Ordinal);

    public static string Uri(string path)
    {
        if (IsUnsaved(path)) return path;
        var parts = path.Replace('\\', '/').Split('/').Select(System.Uri.EscapeDataString).ToArray();
        // C:\x becomes file:///c%3A/x, as VS Code writes it.
        if (parts[0].EndsWith("%3A")) parts[0] = "/" + parts[0].ToLowerInvariant();
        return "file://" + string.Join('/', parts);
    }

    public static string? Path(string? uri)
    {
        if (uri != null && IsUnsaved(uri)) return uri;
        if (uri is null || !uri.StartsWith("file:", StringComparison.OrdinalIgnoreCase)) return null;
        var p = System.Uri.UnescapeDataString(uri["file:".Length..]);
        if (p.StartsWith("//")) { int slash = p.IndexOf('/', 2); p = slash < 0 ? "/" : p[slash..]; }
        if (p.Length > 2 && p[0] == '/' && char.IsLetter(p[1]) && p[2] == ':') p = p[1..];
        return System.IO.Path.GetFullPath(p);
    }
}
