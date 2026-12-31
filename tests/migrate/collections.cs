using System;
using System.Collections.Generic;

class Item
{
    public string Name { get; set; } = "";
    public int Count { get; set; }
}

class Program
{
    static List<List<int>> Triangle(int n)
    {
        var rows = new List<List<int>>();
        for (int i = 0; i < n; i++)
        {
            var row = new List<int>();
            for (int j = 0; j <= i; j++) row.Add(j == 0 || j == i ? 1 : rows[i - 1][j - 1] + rows[i - 1][j]);
            rows.Add(row);
        }
        return rows;
    }

    static void Main()
    {
        foreach (var row in Triangle(5)) Console.WriteLine(string.Join(" ", row));
        var items = new List<Item>();
        items.Add(new Item { Name = "apple", Count = 3 });
        items.Add(new Item { Name = "pear" });
        foreach (var item in items) item.Count += 10;
        var first = items[0];
        first.Name = "green " + first.Name;
        Console.WriteLine($"{items[0].Name} {items[0].Count} {items[1].Count}");
        var found = items.Find(i => i.Name == "pear");
        Console.WriteLine(found != null ? found.Count : -1);
        Console.WriteLine(items[1].Count);
        var list = new List<int> { 4, 8, 15, 16, 23, 42 };
        list.Insert(1, 5); list.RemoveAt(0); list.Remove(16); list.RemoveAll(x => x % 2 == 1);
        Console.WriteLine(string.Join(",", list) + " " + list.IndexOf(42) + " " + list.Contains(8) + " " + list.Exists(x => x > 40) + " " + list.FindIndex(x => x == 42));
        list.AddRange(new[] { 1, 2 }); list.Sort(); list.Reverse();
        Console.WriteLine(string.Join(",", list));
        var d = new Dictionary<string, List<int>>();
        string[] keys = { "a", "b", "a", "c", "a" };
        for (int i = 0; i < keys.Length; i++)
        {
            if (!d.ContainsKey(keys[i])) d[keys[i]] = new List<int>();
            d[keys[i]].Add(i);
        }
        foreach (var kv in d) Console.WriteLine($"{kv.Key}: {string.Join(" ", kv.Value)}");
        if (!d.TryGetValue("z", out var zs)) Console.WriteLine("no z");
        foreach (string k in d.Keys) Console.Write(k);
        Console.WriteLine(d.Count);
        d.Remove("a");
        Console.WriteLine(d.ContainsKey("a"));
        int[,] m = { { 1, 2 }, { 3, 4 } };
        int[][] jag = { new[] { 1 }, new[] { 2, 3 } };
        Console.WriteLine(m[1, 0] + jag[1][1] + m.GetLength(0));
        var copy = (int[])jag[1].Clone();
        copy[0] = 100;
        Console.WriteLine(jag[1][0] + " " + copy[0]);
        int[] arr = new int[5];
        Array.Fill(arr, 2); arr[^1] = 9;
        Console.WriteLine(string.Join(",", arr[1..]) + Array.IndexOf(arr, 9));
    }
}
