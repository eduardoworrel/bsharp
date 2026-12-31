#define FAST
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading.Tasks;

public class Names
{
    private readonly List<string> _all;
    private readonly int[] _sizes = new int[4];
    private string _last;
    public string Title { get; set; }

    public Names(List<string> all, string title)
    {
        if (all == null) throw new ArgumentNullException(nameof(all));
        _all = all;
        Title = title ?? throw new ArgumentNullException(nameof(title));
    }

    [DebuggerStepThrough]
    public string Find(string start)
    {
        if (start is null)
        {
            throw new ArgumentNullException(nameof(start));
        }
        string found = null;
        foreach (var name in _all) if (name.StartsWith(start)) { found = name; break; }
        _last = found;
        return found;
    }

    public int Last() => _last.Length;

    public int Count()
    {
#if FAST
        var sizes = _sizes;
        sizes[0] = _all.Count;
        return sizes[0];
#else
        return Slow();
#endif
    }

    public override string ToString() => $"{Title}: {string.Concat(_all)}";
}

public static class Level
{
    public static int Of(int n) => n < 0 ? throw new ArgumentOutOfRangeException(nameof(n), n, "Too low.") : n;
    public static int Many(int n)
    {
        switch (n)
        {
            case 1: throw new ArgumentException("one");
            case 2: throw new InvalidOperationException("two");
            case 3: throw new NotSupportedException("three");
            case 4: throw new FormatException("four");
            case 5: throw new TimeoutException("five");
            default: return n;
        }
    }
    public static async Task Run(Func<int, Task<int>> step) { for (int i = 1; i <= 3; i++) Console.WriteLine(await step(i)); }
    public static Task Nothing() => Task.CompletedTask;
}

public static class Program
{
    public static async Task Main()
    {
        var names = new Names(new List<string> { "ann", "bob" }, "People");
        Console.WriteLine(names);
        Console.WriteLine(names.Find("b") ?? "none");
        Console.WriteLine(names.Last());
        Console.WriteLine(names.Find("z") ?? "none");
        Console.WriteLine(names.Count());
        Console.WriteLine(Level.Of(3));
        try { Level.Of(-1); } catch (ArgumentOutOfRangeException e) { Console.WriteLine(e.Message); }
        for (int i = 1; i <= 6; i++)
            try { Console.WriteLine(Level.Many(i)); }
            catch (FormatException e) { Console.WriteLine("format " + e.Message); }
            catch (Exception e) { Console.WriteLine(e.Message); }
        await Level.Run(async n => n * 2);
        await Level.Nothing();
    }
}
