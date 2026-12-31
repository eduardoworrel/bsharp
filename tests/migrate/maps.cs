using System;
using System.Collections.Generic;

class Index
{
    private readonly Dictionary<char, SortedSet<string>> _byLetter = new();
    private readonly Dictionary<string, Dictionary<int, int>> _pages = new();
    public void Add(string word, int page)
    {
        if (!_byLetter.TryGetValue(word[0], out var words)) _byLetter[word[0]] = words = new SortedSet<string>();
        words.Add(word);
        if (!_pages.TryGetValue(word, out var pages))
        {
            pages = new Dictionary<int, int>();
            _pages.Add(word, pages);
        }
        pages[page] = pages.GetValueOrDefault(page) + 1;
        if (pages.TryGetValue(1, out var ones)) pages[1] = ones + 100;
    }
    public bool Drop(string word)
    {
        if (_byLetter.TryGetValue('a', out var set)) set.Remove(word);
        if (_pages.TryGetValue(word, out var p)) { p.Clear(); return true; }
        else return false;
    }
    public void Show()
    {
        foreach (var (letter, words) in _byLetter) Console.WriteLine($"{letter}: {string.Join(" ", words)}");
        foreach (var (word, pages) in _pages) { Console.Write(word); foreach (var kv in pages) Console.Write($" {kv.Key}x{kv.Value}"); Console.WriteLine(); }
    }
}
class Program
{
    static void Main()
    {
        var ix = new Index();
        ix.Add("ant", 1); ix.Add("bee", 2); ix.Add("ant", 1); ix.Add("ape", 3); ix.Add("ant", 4);
        ix.Show();
        Console.WriteLine(ix.Drop("ant") + " " + ix.Drop("zoo"));
        ix.Show();
        var pq = new PriorityQueue<string, int>(); pq.Enqueue("c", 3); pq.Enqueue("a", 1); pq.Enqueue("b", 2);
        while (pq.TryDequeue(out var item, out var pr)) Console.Write($"{item}{pr} ");
        Console.WriteLine();
    }
}
