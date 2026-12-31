using System;
using System.Collections.Generic;

static class Algorithms
{
    public static int Gcd(int a, int b) => b == 0 ? a : Gcd(b, a % b);

    public static List<int> Primes(int max)
    {
        var composite = new bool[max + 1];
        var result = new List<int>();
        for (int i = 2; i <= max; i++)
        {
            if (composite[i]) continue;
            result.Add(i);
            for (int j = i * 2; j <= max; j += i) composite[j] = true;
        }
        return result;
    }

    public static void QuickSort(int[] a, int lo, int hi)
    {
        if (lo >= hi) return;
        int p = a[(lo + hi) / 2], i = lo, j = hi;
        while (i <= j)
        {
            while (a[i] < p) i++;
            while (a[j] > p) j--;
            if (i <= j)
            {
                (a[i], a[j]) = (a[j], a[i]);
                i++; j--;
            }
        }
        QuickSort(a, lo, j);
        QuickSort(a, i, hi);
    }

    public static T Largest<T>(T[] xs) where T : IComparable<T>
    {
        T best = xs[0];
        foreach (T x in xs) if (x.CompareTo(best) > 0) best = x;
        return best;
    }

    public static bool TryFind(int[] xs, int wanted, out int index)
    {
        for (int i = 0; i < xs.Length; i++) if (xs[i] == wanted) { index = i; return true; }
        index = -1;
        return false;
    }

    public static string Reverse(string s)
    {
        char[] chars = s.ToCharArray();
        Array.Reverse(chars);
        return new string(chars);
    }

    public static uint Hash(string s)
    {
        uint h = 2166136261;
        foreach (char c in s) { h ^= c; h *= 16777619; }
        return h;
    }

    public static IEnumerable<int> Fibonacci(int n)
    {
        int a = 0, b = 1;
        for (int i = 0; i < n; i++) { yield return a; (a, b) = (b, a + b); }
    }
}

class Program
{
    static void Main()
    {
        Console.WriteLine(Algorithms.Gcd(84, 36));
        Console.WriteLine(string.Join(" ", Algorithms.Primes(40)));
        int[] data = { 5, 2, 9, 1, 7, 3 };
        Algorithms.QuickSort(data, 0, data.Length - 1);
        Console.WriteLine(string.Join(",", data));
        Console.WriteLine(Algorithms.Largest(data));
        if (Algorithms.TryFind(data, 7, out int at)) Console.WriteLine($"7 is at {at}");
        Console.WriteLine(Algorithms.TryFind(data, 8, out _));
        Console.WriteLine(Algorithms.Reverse("hello"));
        Console.WriteLine(Algorithms.Hash("hello"));
        foreach (var f in Algorithms.Fibonacci(10)) Console.Write(f + " ");
        Console.WriteLine();
        long big = 1L << 40;
        Console.WriteLine((int)big + (byte)44L);
    }
}
