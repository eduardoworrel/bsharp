using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

class ValidationException : Exception
{
    public string Field { get; }
    public ValidationException(string field, string message) : base(message) { Field = field; }
}

static class Program
{
    static int ParseAge(string text)
    {
        if (!int.TryParse(text, out var age)) throw new ValidationException("age", $"'{text}' is not a number");
        if (age < 0 || age > 150) throw new ValidationException("age", $"{age} is out of range");
        return age;
    }

    static string Describe(string text)
    {
        try
        {
            int age = ParseAge(text);
            return age >= 18 ? "adult" : "minor";
        }
        catch (ValidationException e)
        {
            return $"{e.Field}: {e.Message}";
        }
        finally
        {
            Console.WriteLine($"checked {text}");
        }
    }

    static int Strict(string text)
    {
        try { return ParseAge(text); }
        catch (ValidationException) { Console.WriteLine("again"); throw; }
    }

    static string Join(IReadOnlyList<int> numbers)
    {
        var sb = new StringBuilder();
        for (int i = 0; i < numbers.Count; i++)
        {
            if (i > 0) sb.Append(", ");
            sb.Append(numbers[i]);
        }
        return sb.ToString();
    }

    static void Main(string[] args)
    {
        foreach (var t in new[] { "20", "7", "x", "200" }) Console.WriteLine(Describe(t));
        try { Strict("-1"); } catch (ValidationException e) { Console.WriteLine(e.Message); }
        var stack = new Stack<int>();
        var queue = new Queue<string>();
        for (int i = 0; i < 4; i++) { stack.Push(i * i); queue.Enqueue($"job{i}"); }
        while (stack.Count > 0) Console.Write(stack.Pop() + " ");
        Console.WriteLine();
        while (queue.TryDequeue(out var job)) Console.Write(job + ";");
        Console.WriteLine();
        var evens = Enumerable.Range(1, 10).Where(n => n % 2 == 0).Select(n => n * n).ToList();
        Console.WriteLine(Join(evens));
        Console.WriteLine($"{evens.Sum()} {evens.Max()} {evens.Average():F2} {evens.Any(e => e > 90)} {evens.FirstOrDefault(e => e > 1000)}");
        var ages = new Dictionary<string, int> { ["ann"] = 30, ["bob"] = 25 };
        ages["cid"] = 41;
        if (ages.TryGetValue("bob", out int b)) Console.WriteLine(b);
        foreach (var (name, age) in ages.OrderByDescending(p => p.Value)) Console.WriteLine($"{name,-5}|{age,4}");
        var words = "the quick brown the lazy the end".Split(' ');
        foreach (var g in words.GroupBy(w => w).OrderByDescending(g => g.Count()).ThenBy(g => g.Key).Take(2)) Console.WriteLine($"{g.Key} {g.Count()}");
        Console.WriteLine(ParseAge("zz"));
    }
}
