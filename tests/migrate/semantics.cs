using System;
using System.Collections.Generic;
using System.Linq;

enum Color { Red, Green = 5, Blue }
[Flags] enum Rights { None = 0, Read = 1, Write = 2, All = 3 }
struct Counter { public int N; public void Inc() { N++; } }
class Money { public int Cents; public Money(int c) { Cents = c; } }
class Same : IEquatable<Same> { public int V; public Same(int v) { V = v; } public bool Equals(Same? o) => o != null && o.V == V; }
record Pair(int A, string B);
static class Program
{
    const int calls = 0;
    static readonly int[] Table = { 3, 1, 2 };
    static int Next(int x) => x + 1;
    static string? Maybe(bool b) => b ? "yes" : null;
    static int Sum(params int[] xs) { int s = 0; foreach (var x in xs) s += x; return s; }
    static int Opt(int a, int b = 5, string c = "z") => a * b + c.Length;
    static void Main()
    {
        int s33 = 33; double big = 1e20, neg = -3.7, nan = double.NaN;
        Console.WriteLine($"{1 << s33} {-8 >> 1} {-8 >>> 28} {(int)3.7} {(int)neg} {~5} {6 ^ 3} {6 & 3 | 8}");
        Console.WriteLine($"{(byte)(s33 * 10)} {(char)(s33 + 32)}");
        byte bt = 240; bt += 10; Console.WriteLine(bt);
        int fz = 40000; short sh = (short)fz; Console.WriteLine(sh);
        Console.WriteLine(0.1 + 0.2); Console.WriteLine(0.1f + 0.2f); Console.WriteLine(1.0 / 0); Console.WriteLine(-1.0 / 0); Console.WriteLine(0.0 / 0);
        Console.WriteLine(Color.Green + " " + (int)Color.Blue + " " + (Color)5 + " " + (Color)9);
        Console.WriteLine($"{Rights.Read | Rights.Write} {Rights.None} {(Rights.All & Rights.Write) != 0}");
        var c = new Counter(); var d = c; d.Inc(); d.Inc(); Console.WriteLine($"{c.N} {d.N}");
        var arr = new Counter[2]; arr[0].Inc(); Console.WriteLine(arr[0].N);
        var m1 = new Money(5); var m2 = new Money(5); var m3 = m1;
        Console.WriteLine($"{m1 == m2} {m1 == m3} {m1.Equals(m2)}");
        Console.WriteLine($"{new Same(1).Equals(new Same(1))}");
        Console.WriteLine($"{new Pair(1, "x") == new Pair(1, "x")} {new Pair(1, "x")} {new Pair(1, "x") with { B = "y" }}");
        string? none = Maybe(false); Console.WriteLine($"[{none}] [{Maybe(true)}] {none?.Length} {none?.Length ?? -1} {none ?? "null"}");
        int? n1 = null, n2 = 4; Console.WriteLine($"{n1 + n2} {n2 * 2} {n1 > 3} {n1 == null} {n2.HasValue} {n2.Value}");
        Console.WriteLine(Sum() + Sum(1, 2, 3) + " " + Opt(2) + " " + Opt(2, c: "abc") + " " + Opt(b: 1, a: 9));
        int i = 5; i = i++ + ++i; Console.WriteLine(i);
        int[] a = { 1, 2, 3 }; int k = 0; a[k++] = a[k] + 10; Console.WriteLine(string.Join(",", a));
        Func<int, int> f = Next; Func<int, int> g = x => f(f(x)); Console.WriteLine(g(1));
        var acts = new List<Func<int>>(); for (int j = 0; j < 3; j++) { int copy = j; acts.Add(() => copy * copy); } Console.WriteLine(acts.Sum(q => q()));
        object o = 42; Console.WriteLine(o is int v && v > 40 ? "int" : "other");
        object[] things = { 1, "two", 3.5, 'c', true };
        foreach (var t in things) Console.Write(t switch { int x => $"i{x} ", string x => $"s{x} ", double x => $"d{x} ", char x => $"c{x} ", _ => "? " });
        Console.WriteLine();
        Console.WriteLine('a' + 'b'); Console.WriteLine("a" + 'b'); Console.WriteLine((char)('a' + 1));
        decimal dm = 1.50m; Console.WriteLine($"{dm} {dm * 2} {dm / 3:F4} {(int)dm} {(double)dm}");
        Console.WriteLine($"{7 / -2} {7 % -2} {-7.5 % 2} {Math.Round(2.5)} {Math.Round(3.5)} {Math.Round(2.345, 2)}");
        for (int x = 0, y = 10; x < y; x += 3, y--) { if (x == 3) continue; Console.Write($"{x}:{y} "); }
        Console.WriteLine();
        int w = 0; do { w++; if (w == 3) break; } while (true); Console.WriteLine(w);
        outer: w++; if (w < 6) goto outer; Console.WriteLine(w);
        Console.WriteLine(long.MaxValue + " " + int.MinValue + " " + ulong.MaxValue + " " + double.MaxValue);
        Console.WriteLine($"{1234.5:0.00} {0.256:P1} {12:000} {1e-7} {123456789012345678.0} {(float)1 / 3}");
        Console.WriteLine(new DateTime(2024, 2, 28).AddDays(2).ToString("yyyy-MM-dd") + " " + TimeSpan.FromMinutes(90));
        Console.WriteLine(string.Join(" ", Table.Select(Next)) + calls);
        (int q1, string q2) tup = (1, "t"); Console.WriteLine($"{tup} {tup.q2}");
    }
}
