using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;

namespace BSharp.Migrate;

/// <summary>
/// Small changes to one text, each made where it belongs and none aware of the others. The result remembers where every part came from,
/// so that what the B# compiler says about it can be taken back to the C# it was made from.
/// </summary>
internal sealed class Edits(string source)
{
    private enum Place { Line, After, Before, Replace }
    /// <summary>Content is made of new text (`string`) and parts of the source (`TextSpan`), which get their own changes.</summary>
    private sealed record Edit(TextSpan Span, Place Place, int Size, int Order, object[] Content);
    private readonly List<Edit> _all = [];

    private void Add(TextSpan at, Place place, int size, params object[] content) => _all.Add(new(at, place, size, _all.Count, content));
    /// <summary>Of several things written before the same place, those of the larger node come first.</summary>
    public void Before(SyntaxNode n, string text) => Add(new(n.SpanStart, 0), Place.Before, n.Span.Length, text);
    public void Before(SyntaxToken t, string text) => Add(new(t.SpanStart, 0), Place.Before, t.Span.Length, text);
    /// <summary>Of several things written after the same place, those of the smaller node come first.</summary>
    public void After(SyntaxNode n, params object[] text) => Add(new(n.Span.End, 0), Place.After, n.Span.Length, text);
    public void After(SyntaxToken t, params object[] text) => Add(new(t.Span.End, 0), Place.After, t.Span.Length, text);
    /// <summary>Belongs to the node itself: closer to it than anything else written before or after it.</summary>
    public void Prefix(SyntaxNode n, string text) => Add(new(n.SpanStart, 0), Place.Before, n.Span.Length - 1, text);
    public void Suffix(SyntaxNode n, params object[] text) => Add(new(n.Span.End, 0), Place.After, n.Span.Length - 1, text);
    public void Replace(TextSpan span, params object[] text) => Add(span, Place.Replace, span.Length, text);
    public void Replace(SyntaxNode n, params object[] text) => Replace(n.Span, text);
    public void Replace(SyntaxToken t, string text) => Replace(t.Span, text);
    public void Remove(SyntaxToken t) => Replace(TextSpan.FromBounds(t.SpanStart, t.GetNextToken().SpanStart), "");
    /// <summary>A comment on a line of its own, above the line where this position starts a line.</summary>
    public void Comment(int at, string text)
    {
        int line = source.LastIndexOf('\n', Math.Max(0, at - 1)) + 1;
        if (at == 0) line = 0;
        var indent = source[line..at];
        Add(new(at, 0), Place.Line, int.MaxValue, text + Break + indent);
    }
    public string Break { get; } = source.Contains("\r\n") ? "\r\n" : "\n";

    public Rendered Render()
    {
        var result = new Rendered();
        Write(new(0, source.Length), null, result);
        return result;
    }

    private void Write(TextSpan part, Edit? inside, Rendered to)
    {
        int at = part.Start;
        var here = _all.Where(e => e != inside && part.Contains(e.Span) && (inside is null || !(e.Place == Place.Replace && e.Span == part)))
            .OrderBy(e => e.Span.Start).ThenBy(e => e.Place).ThenBy(e => e.Place == Place.After ? e.Size : -(long)e.Size).ThenBy(e => e.Order);
        foreach (var e in here)
        {
            // What is inside something that was replaced is gone with it. Something may be written right at its end.
            if (e.Span.Start < at) continue;
            to.Copy(source, at, e.Span.Start);
            foreach (var x in e.Content)
                if (x is TextSpan moved) Write(moved, e, to);
                else to.Insert((string)x, e.Span.Start);
            at = e.Span.End;
        }
        to.Copy(source, at, part.End);
    }
}

/// <summary>A text made by changing another, and where each part came from.</summary>
internal sealed class Rendered
{
    private readonly StringBuilder _text = new();
    private readonly List<(int Start, int Length, int From, bool Copied)> _parts = [];
    public string Text => _text.ToString();

    public void Copy(string source, int from, int to)
    {
        if (to <= from) return;
        _parts.Add((_text.Length, to - from, from, true));
        _text.Append(source, from, to - from);
    }
    public void Insert(string text, int at)
    {
        if (text.Length == 0) return;
        _parts.Add((_text.Length, text.Length, at, false));
        _text.Append(text);
    }

    /// <summary>The part of the source behind a part of the result.</summary>
    public TextSpan Source(TextSpan span)
    {
        int start = -1, end = -1;
        foreach (var p in _parts)
        {
            int a = Math.Max(p.Start, span.Start), b = Math.Min(p.Start + p.Length, Math.Max(span.End, span.Start + 1));
            if (a >= b) continue;
            var (from, to) = p.Copied ? (p.From + a - p.Start, p.From + b - p.Start) : (p.From, p.From);
            if (start < 0 || p.Copied && from < start) start = from;
            end = Math.Max(end, to);
        }
        return start < 0 ? new(0, 0) : TextSpan.FromBounds(start, Math.Max(start, end));
    }

    /// <summary>Where a position of the source ended up.</summary>
    public int Target(int source)
    {
        foreach (var p in _parts) if (p.Copied && source >= p.From && source < p.From + p.Length) return p.Start + source - p.From;
        return 0;
    }
}
