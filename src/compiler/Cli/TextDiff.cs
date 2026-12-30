using System.Text;

namespace BSharp;

public static class TextDiff
{
    /// <summary>Differences between two texts in unified format, or "" when they are equal.</summary>
    public static string Unified(string name, string before, string after)
    {
        string[] a = Lines(before), b = Lines(after);
        // Longest common subsequence between the parts that differ.
        int head = 0, tail = 0;
        while (head < a.Length && head < b.Length && a[head] == b[head]) head++;
        while (tail < a.Length - head && tail < b.Length - head && a[^(tail + 1)] == b[^(tail + 1)]) tail++;
        if (head == a.Length && head == b.Length) return "";
        int n = a.Length - head - tail, m = b.Length - head - tail;
        var ops = new List<(char Op, string Line)>(a[..head].Select(l => (' ', l)));
        if ((long)n * m > 25_000_000)
        {
            ops.AddRange(a[head..(head + n)].Select(l => ('-', l)));
            ops.AddRange(b[head..(head + m)].Select(l => ('+', l)));
        }
        else
        {
            var len = new int[n + 1, m + 1];
            for (int i = n - 1; i >= 0; i--)
                for (int j = m - 1; j >= 0; j--) len[i, j] = a[head + i] == b[head + j] ? len[i + 1, j + 1] + 1 : Math.Max(len[i + 1, j], len[i, j + 1]);
            for (int i = 0, j = 0; i < n || j < m;)
            {
                if (i < n && j < m && a[head + i] == b[head + j]) { ops.Add((' ', a[head + i])); i++; j++; }
                else if (i < n && (j == m || len[i + 1, j] >= len[i, j + 1])) ops.Add(('-', a[head + i++]));
                else ops.Add(('+', b[head + j++]));
            }
        }
        ops.AddRange(a[^tail..].Select(l => (' ', l)));

        var sb = new StringBuilder($"--- {name}\n+++ {name}\n");
        for (int at = 0; at < ops.Count;)
        {
            int first = ops.FindIndex(at, o => o.Op != ' ');
            if (first < 0) break;
            int from = Math.Max(at, first - 3), last = first;
            for (int i = first; i < ops.Count && i - last <= 6; i++) if (ops[i].Op != ' ') last = i;
            int to = Math.Min(ops.Count, last + 4);
            int oldAt = ops.Take(from).Count(o => o.Op != '+'), newAt = ops.Take(from).Count(o => o.Op != '-');
            var hunk = ops[from..to];
            int olds = hunk.Count(o => o.Op != '+'), news = hunk.Count(o => o.Op != '-');
            sb.Append($"@@ -{(olds == 0 ? oldAt : oldAt + 1)},{olds} +{(news == 0 ? newAt : newAt + 1)},{news} @@\n");
            foreach (var (op, line) in hunk) sb.Append(op).Append(line).Append('\n');
            at = to;
        }
        return sb.ToString();
    }
    private static string[] Lines(string s) => s.Length == 0 ? [] : (s.EndsWith('\n') ? s[..^1] : s).Split('\n');
}
