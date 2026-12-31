using System;
using System.Collections.Generic;
using System.Linq;

record Person(string Name, int Age, string City);

static class Program
{
    static void Show(string title, IEnumerable<int> xs) => Console.WriteLine($"{title}: {string.Join(",", xs)}");
    static void Words(string title, IEnumerable<string> xs) => Console.WriteLine($"{title}: {string.Join(",", xs)}");

    static void Main()
    {
        int[] a = { 5, 3, 9, 3, 1, 7, 9 };
        var b = new List<int> { 3, 4, 9 };
        Show("where", a.Where(x => x > 3));
        Show("take", a.Take(3)); Show("skip", a.Skip(5));
        Show("takewhile", a.TakeWhile(x => x > 2)); Show("skipwhile", a.SkipWhile(x => x > 2));
        Show("concat", a.Concat(b)); Show("append", b.Append(8)); Show("prepend", b.Prepend(8));
        Show("distinct", a.Distinct()); Show("union", a.Union(b)); Show("intersect", a.Intersect(b)); Show("except", a.Except(b));
        Show("order", a.Order()); Show("desc", a.OrderDescending()); Show("by", a.OrderBy(x => x % 4).ThenByDescending(x => x));
        Show("reverse", b.AsEnumerable().Reverse());
        Show("repeat", Enumerable.Repeat(7, 3));
        Show("many", b.SelectMany(x => Enumerable.Range(0, x - 2)));
        Show("last2", a.TakeLast(2)); Show("notlast", a.SkipLast(2));
        Show("distinctby", a.DistinctBy(x => x % 3));
        Console.WriteLine($"{a.Count()} {a.Count(x => x == 3)} {a.Sum()} {a.Min()} {a.Max()} {a.First()} {a.Last()} {b.Sum(x => x * 2)}");
        Console.WriteLine(a.Any(x => x > 8) + " " + a.All(x => x > 1) + " " + a.Contains(7) + " " + b.SequenceEqual(new[] { 3, 4, 9 }));
        Console.WriteLine(a.Aggregate(0, (s, x) => s * 2 + x));
        Console.WriteLine($"{a.Average():F3} {a.Last(x => x < 5)} {a.FirstOrDefault(x => x > 100)} {b.Single(x => x == 4)}");
        foreach (var c in a.Chunk(3)) Console.WriteLine(c.Length + ":" + c[0]);
        foreach (var (x, y) in a.Zip(b)) Console.Write($"{x}-{y} ");
        Console.WriteLine();
        foreach (var s in a.Zip(b, (x, y) => x * y)) Console.Write($"{s} ");
        Console.WriteLine();
        foreach (var s in a.Select((x, i) => x * i)) Console.Write($"{s} ");
        Console.WriteLine();
        var people = new List<Person> { new("Ann", 30, "Rio"), new("Bob", 25, "Lima"), new("Cid", 41, "Rio"), new("Dee", 25, "Rome") };
        Words("names", people.Where(p => p.City == "Rio").Select(p => p.Name));
        Words("sorted", people.OrderBy(p => p.Age).ThenByDescending(p => p.Name).Select(p => p.Name));
        Console.WriteLine(people.MaxBy(p => p.Age)!.Name + " " + people.MinBy(p => p.Age)!.Name);
        var byCity = people.GroupBy(p => p.City).ToDictionary(g => g.Key, g => g.Count());
        foreach (var pair in byCity.OrderBy(p => p.Key)) Console.WriteLine($"{pair.Key}={pair.Value}");
        foreach (var g in people.GroupBy(p => p.City)) Console.WriteLine($"{g.Key}: {string.Join("+", g.Select(p => p.Name))}");
        var ages = people.ToDictionary(p => p.Name, p => p.Age);
        Console.WriteLine(ages["Cid"]);
        var query = from p in people where p.Age < 40 orderby p.Name descending select p.Name + p.Age;
        foreach (var q in query) Console.WriteLine(q);
        var found = people.FirstOrDefault(p => p.Name == "Zed");
        Console.WriteLine(found == null ? "nobody" : found.Name);
        var set = a.ToHashSet();
        Console.WriteLine(set.Count + " " + set.Contains(9) + " " + set.Add(9) + " " + set.Remove(1));
    }
}
