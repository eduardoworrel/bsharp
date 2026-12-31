// Places where the same text would quietly mean something else.
using System;
using System.Collections.Generic;
using System.Linq;

class Box { public int V; public List<int> Items = new(); }
class Program
{
    static void Refill(List<int> xs) { xs.Add(1); xs = new List<int>(); xs.Add(2); }
    static void Main()
    {
        var a = new Box { V = 1 }; var b = a; b.V = 2; Console.WriteLine(a.V);
        var list = new List<int> { 1 }; var same = list; same.Add(2); Console.WriteLine(list.Count);
        Refill(list); Console.WriteLine(list.Count);
        var arr = new[] { 1, 2 }; var alias = arr; alias[0] = 9; Console.WriteLine(arr[0]);
        var boxes = new Box[] { a, a }; boxes[0].V++; Console.WriteLine(boxes[1].V);
        var set = new HashSet<Box> { a }; a.V = 77; Console.WriteLine(set.Contains(a));
        var q = list.Where(x => x > 1); list.Add(50); Console.WriteLine(q.Count());
        int n = 0; Action inc = () => n++; inc(); inc(); Console.WriteLine(n);
        var fs = new List<Action>(); foreach (var x in new[] { 1, 2 }) fs.Add(() => n += x); foreach (var f in fs) f(); Console.WriteLine(n);
        Console.WriteLine(list == same); Console.WriteLine(list.Equals(new List<int>(list)));
        var rows = new List<List<int>> { new() { 1 }, new() { 2 } };
        var row = rows[0]; row.Add(5); row = new List<int>(); row.Add(9);
        var d = new Dictionary<string, List<int>> { ["a"] = new() { 1 } };
        if (d.TryGetValue("a", out var y)) { y.Add(2); y = new List<int>(); y.Add(3); }
        Console.WriteLine(rows[0].Count + string.Join(",", d["a"]) + "|" + d.Count);
        int[] v = { 1, 2, 3 }; int k = 0; v[k++] = v[k]; Console.WriteLine(v[0]);
        Console.WriteLine(TimeSpan.FromSeconds(90) + $" {0.5:P0}");
        string s = "abc"; string t = s; t += "d"; Console.WriteLine(s + t);
        Console.WriteLine(string.Join(",", list.Select(x => x % 2 == 0)));
        Console.WriteLine(new[] { "b", "A" }.Max() + " " + (1, true) + " " + new List<bool> { true }.First());
    }
}
