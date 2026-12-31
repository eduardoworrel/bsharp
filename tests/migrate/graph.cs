using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

public sealed class Matrix
{
    private readonly double[,] _v;
    public int N => _v.GetLength(0);
    public Matrix(int n) => _v = new double[n, n];
    public double this[int r, int c] { get => _v[r, c]; set => _v[r, c] = value; }
    public static Matrix Identity(int n) { var m = new Matrix(n); for (int i = 0; i < n; i++) m[i, i] = 1; return m; }
    public static Matrix operator *(Matrix a, Matrix b)
    {
        var r = new Matrix(a.N);
        for (int i = 0; i < a.N; i++) for (int j = 0; j < a.N; j++) for (int k = 0; k < a.N; k++) r[i, j] += a[i, k] * b[k, j];
        return r;
    }
}

public class Graph
{
    private readonly Dictionary<string, List<(string To, int Cost)>> _edges = new();
    public void Edge(string a, string b, int cost)
    {
        if (!_edges.TryGetValue(a, out var list)) { list = new List<(string, int)>(); _edges[a] = list; }
        list.Add((b, cost));
        if (!_edges.ContainsKey(b)) _edges[b] = new();
    }
    public Dictionary<string, int> Shortest(string from)
    {
        var best = new Dictionary<string, int> { [from] = 0 };
        var queue = new PriorityQueue<string, int>();
        queue.Enqueue(from, 0);
        while (queue.Count > 0)
        {
            var at = queue.Dequeue();
            foreach (var (to, cost) in _edges[at])
            {
                int total = best[at] + cost;
                if (!best.TryGetValue(to, out var old) || total < old) { best[to] = total; queue.Enqueue(to, total); }
            }
        }
        return best;
    }
}

public interface IVisitor<T> { T Number(int n); T Add(Expr a, Expr b); }
public abstract class Expr { public abstract T Accept<T>(IVisitor<T> v); }
public class Num : Expr { private readonly int _n; public Num(int n) { _n = n; } public override T Accept<T>(IVisitor<T> v) => v.Number(_n); }
public class Sum : Expr { private readonly Expr _a, _b; public Sum(Expr a, Expr b) { _a = a; _b = b; } public override T Accept<T>(IVisitor<T> v) => v.Add(_a, _b); }
public class Eval : IVisitor<int> { public int Number(int n) => n; public int Add(Expr a, Expr b) => a.Accept(this) + b.Accept(this); }
public class Print : IVisitor<string> { public string Number(int n) => n.ToString(); public string Add(Expr a, Expr b) => "(" + a.Accept(this) + "+" + b.Accept(this) + ")"; }

public class Program
{
    static async Task<int> SlowAsync(int n) { await Task.Delay(1); return n * 2; }
    static async Task Main(string[] args)
    {
        var m = Matrix.Identity(2); m[0, 1] = 3; m = m * m;
        Console.WriteLine($"{m[0, 0]} {m[0, 1]} {m[1, 1]}");
        var g = new Graph();
        g.Edge("a", "b", 4); g.Edge("a", "c", 1); g.Edge("c", "b", 2); g.Edge("b", "d", 5);
        foreach (var kv in g.Shortest("a").OrderBy(k => k.Key)) Console.Write($"{kv.Key}={kv.Value} ");
        Console.WriteLine();
        Expr e = new Sum(new Num(1), new Sum(new Num(2), new Num(3)));
        Console.WriteLine(e.Accept(new Print()) + "=" + e.Accept(new Eval()));
        Console.WriteLine(await SlowAsync(21));
        var d = new Dictionary<int, string>(); for (int i = 0; i < 5; i++) d[i] = "v" + i;
        d.Remove(1); d.Remove(3); d[9] = "nine"; d[8] = "eight";
        foreach (var kv in d) Console.Write(kv.Key + " ");
        Console.WriteLine();
        var seen = new HashSet<string>(); foreach (var w in "a b a c b".Split(' ')) if (!seen.Add(w)) Console.Write("dup " + w + " ");
        Console.WriteLine();
        string text = "naïve café"; Console.WriteLine(text.Length + " " + text.ToUpper() + " " + text.IndexOf("café"));
        var sorted = new List<string> { "banana", "Apple", "cherry" }; sorted.Sort(); Console.WriteLine(string.Join(",", sorted));
        var sd = new SortedDictionary<int, string> { [3] = "c", [1] = "a" }; foreach (var kv in sd) Console.Write(kv.Value); Console.WriteLine();
        using (var res = new Res("r1")) { Console.WriteLine("in " + res.Name); }
        Console.WriteLine(Fib(20) + " " + Fact(20) + " " + Gcd(48, 36));
        static long Fact(int n) => n <= 1 ? 1 : n * Fact(n - 1);
    }
    static int Fib(int n) => n < 2 ? n : Fib(n - 1) + Fib(n - 2);
    static int Gcd(int a, int b) { while (b != 0) { (a, b) = (b, a % b); } return a; }
}
class Res : IDisposable { public string Name { get; } public Res(string n) { Name = n; } public void Dispose() { Console.WriteLine("close " + Name); } }
