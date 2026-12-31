using System;
using System.Collections.Generic;
class N { public int V; public N? Next; public N(int v) { V = v; } }
class L
{
    public N? Head;
    public void Add(int v)
    {
        if (Head == null) { Head = new N(v); return; }
        var c = Head;
        while (c.Next != null) c = c.Next;
        c.Next = new N(v);
    }
    public void Double() { var c = Head; while (c != null) { c.V *= 2; c = c.Next; } }
    public void Bump() { for (var c = Head; c != null; c = c.Next) c.V++; }
    public string Text() { string s = ""; for (var c = Head; c != null; c = c.Next) s += c.V + " "; return s; }
}
class Program
{
    static void Main()
    {
        var l = new L(); l.Add(1); l.Add(2); l.Add(3); l.Double(); l.Bump(); Console.WriteLine(l.Text());
        var rows = new List<List<int>> { new() { 1 }, new() { 2 } };
        var row = rows[0]; row.Add(5); row = rows[1]; row.Add(6);
        foreach (var r in rows) Console.WriteLine(string.Join(",", r));
    }
}
