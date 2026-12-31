using System;
using System.Collections.Generic;
using System.Linq;

// Objects with several names, linked structures, virtual calls and interfaces.
class ListNode { public int Value; public ListNode? Next; public ListNode(int v, ListNode? next = null) { Value = v; Next = next; } }

class IntList
{
    private ListNode? _head;
    public void Push(int v) { _head = new ListNode(v, _head); }
    public int Sum() { int s = 0; for (var n = _head; n != null; n = n.Next) s += n.Value; return s; }
    public override string ToString() { var parts = new List<string>(); for (var n = _head; n != null; n = n.Next) parts.Add(n.Value.ToString()); return string.Join("->", parts); }
}

abstract class Employee
{
    public string Name { get; }
    protected Employee(string name) { Name = name; }
    public abstract decimal Pay();
    public virtual string Title => "employee";
    public string Card() => $"{Name} ({Title}): {Pay():F2}";
}
class Manager : Employee
{
    private readonly List<Employee> _team = new();
    public Manager(string name) : base(name) { }
    public void Hire(Employee e) => _team.Add(e);
    public override decimal Pay() => 1000 + 100 * _team.Count;
    public override string Title => "manager of " + _team.Count;
    public IEnumerable<string> Cards() { foreach (var e in _team) yield return e.Card(); }
}
class Clerk : Employee
{
    private int _hours;
    public Clerk(string name, int hours) : base(name) { _hours = hours; }
    public void Work(int more) { _hours += more; }
    public override decimal Pay() => _hours * 12.5m;
}

interface ILog { void Write(string line); int Count { get; } }
class MemoryLog : ILog
{
    private readonly List<string> _lines = new();
    public void Write(string line) => _lines.Add(line);
    public int Count => _lines.Count;
    public string Last => _lines[^1];
}
class Service
{
    private readonly ILog _log;
    public Service(ILog log) { _log = log; }
    public void Do(string what) { _log.Write("did " + what); }
}

static class Program
{
    static void Rename(List<string> names, string prefix) { for (int i = 0; i < names.Count; i++) names[i] = prefix + names[i]; }
    static string Longest(List<string> names) { string best = ""; foreach (var n in names) if (n.Length > best.Length) best = n; return best; }
    static void Swap(ref int a, ref int b) { int t = a; a = b; b = t; }
    static bool Half(int n, out int half) { half = n / 2; return n % 2 == 0; }

    static void Main()
    {
        var list = new IntList();
        for (int i = 1; i <= 4; i++) list.Push(i);
        Console.WriteLine($"{list} {list.Sum()}");
        var boss = new Manager("Eve");
        var clerk = new Clerk("Tom", 10);
        clerk.Work(5);
        boss.Hire(clerk);
        boss.Hire(new Clerk("Una", 40));
        Console.WriteLine(boss.Card());
        foreach (var c in boss.Cards()) Console.WriteLine(c);
        var names = new List<string> { "kim", "alexander", "jo" };
        Rename(names, "x");
        Console.WriteLine(Longest(names) + " " + string.Join(",", names));
        int p = 1, q = 2;
        Swap(ref p, ref q);
        Console.WriteLine($"{p} {q}");
        if (Half(10, out var h)) Console.WriteLine(h);
        var log = new MemoryLog();
        var service = new Service(log);
        service.Do("this"); service.Do("that");
    }
}
