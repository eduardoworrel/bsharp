using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

class WordCounter
{
    private readonly Dictionary<string, int> counts = new();

    public void Add(string text)
    {
        foreach (var raw in text.Split(' '))
        {
            var word = Clean(raw);
            if (word.Length == 0) continue;
            if (counts.TryGetValue(word, out var n)) counts[word] = n + 1;
            else counts[word] = 1;
        }
    }

    private static string Clean(string word)
    {
        var sb = new StringBuilder();
        foreach (char c in word)
            if (char.IsLetter(c)) sb.Append(char.ToLower(c));
        return sb.ToString();
    }

    public List<string> Top(int n)
    {
        return counts.OrderByDescending(p => p.Value).ThenBy(p => p.Key.Length).Take(n).Select(p => $"{p.Key}: {p.Value}").ToList();
    }

    public int Total => counts.Values.Sum();
    public bool Has(string word) => counts.ContainsKey(word);
}

class Program
{
    static void Main(string[] args)
    {
        var counter = new WordCounter();
        counter.Add("the quick brown fox jumps over the lazy dog");
        counter.Add("The dog sleeps, and the fox runs.");
        foreach (var line in counter.Top(3)) Console.WriteLine(line);
        Console.WriteLine(counter.Total);
        Console.WriteLine(counter.Has("fox"));
        Console.WriteLine(counter.Has("cat"));
    }
}
