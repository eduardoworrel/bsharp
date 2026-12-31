using System;
using System.Text;
using Fastenshtein;

public static class Program
{
    static string Word(ref uint seed)
    {
        var text = new StringBuilder();
        int length = (int)(Next(ref seed) % 13);
        for (int i = 0; i < length; i++) text.Append((char)('a' + (int)(Next(ref seed) % 5)));
        return text.ToString();
    }
    static uint Next(ref uint seed) { seed ^= seed << 13; seed ^= seed >> 17; seed ^= seed << 5; return seed; }

    public static void Main()
    {
        uint seed = 2463534242;
        long sum = 0;
        for (int i = 0; i < 20000; i++)
        {
            string a = Word(ref seed), b = Word(ref seed);
            int distance = new Levenshtein(a).DistanceFrom(b);
            sum = (sum * 31 + distance) % 1000003;
        }
        Console.WriteLine(sum);
    }
}
