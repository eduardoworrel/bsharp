using System;
using System.Text;

static class Program
{
    static bool IsPalindrome(string s)
    {
        int i = 0, j = s.Length - 1;
        while (i < j)
        {
            if (!char.IsLetter(s[i])) { i++; continue; }
            if (!char.IsLetter(s[j])) { j--; continue; }
            if (char.ToLower(s[i]) != char.ToLower(s[j])) return false;
            i++; j--;
        }
        return true;
    }
    static string Caesar(string s, int by)
    {
        var r = new StringBuilder();
        foreach (char c in s)
            if (char.IsUpper(c)) r.Append((char)('A' + (c - 'A' + by) % 26));
            else if (char.IsLower(c)) r.Append((char)('a' + (c - 'a' + by) % 26));
            else r.Append(c);
        return r.ToString();
    }
    static string Hex(int n)
    {
        const string digits = "0123456789abcdef";
        string r = "";
        do { r = digits[n & 15] + r; n >>= 4; } while (n != 0);
        return r;
    }
    static void Main()
    {
        Console.WriteLine(IsPalindrome("A man, a plan, a canal: Panama"));
        Console.WriteLine(IsPalindrome("B sharp"));
        Console.WriteLine(Caesar("Hello, World", 3));
        Console.WriteLine(Hex(48879));
        string s = "  The quick brown fox  ";
        Console.WriteLine($"[{s.Trim()}] [{s.TrimStart()}] [{s.TrimEnd()}] {s.Length}");
        var t = s.Trim();
        Console.WriteLine($"{t.Substring(4)} | {t.Substring(4, 5)} | {t.IndexOf("quick")} {t.IndexOf('q')} {t.IndexOf("zebra")} {t.LastIndexOf('o')}");
        Console.WriteLine($"{t.Replace("quick", "slow")} {t.Replace('o', '0')} {t.ToUpper()} {t.ToLowerInvariant()}");
        Console.WriteLine($"{t.StartsWith("The")} {t.EndsWith("dog")} {t.Contains("brown")} {string.IsNullOrEmpty("")} {string.IsNullOrWhiteSpace(" x ")}");
        Console.WriteLine($"{"7".PadLeft(3, '0')}|{"ab".PadRight(5)}|{t.Insert(3, "!")}|{t.Remove(3)}|{t.Remove(0, 4)}");
        Console.WriteLine($"{3.14159:F2} {42:D5} {255:X} {255:x4} {1234567.891:N2} {0.5} {1e20} {1.0} {100.0 / 3}");
        Console.WriteLine($"{12.5m} {1.10m + 2.20m} {10m / 4m} {-7 / 2} {-7 % 3} {7.0 / 2}");
        Console.WriteLine(string.Join("-", "a,b,,c".Split(',')) + " " + "a,b,,c".Split(',', StringSplitOptions.RemoveEmptyEntries).Length);
        Console.WriteLine("one" + 1 + 'c' + 2.5 + true + null + "end");
        Console.WriteLine(string.Format("{0} is {1:F1} {0}", "pi", 3.14159));
        Console.WriteLine("abc".CompareTo("abd") + " " + string.CompareOrdinal("b", "a"));
        Console.WriteLine((int)'A' + " " + (char)98 + " " + ('a' + 1) + " " + (char)('a' + 1));
        var sb = new StringBuilder("start");
        sb.Append(' ').Append(42).Append(true).AppendLine("!").Insert(0, ">").Replace("art", "op");
        sb.Length -= 1;
        Console.WriteLine(sb.ToString());
        Console.WriteLine(new string('=', 10) + "tab\tquote\"slash\\");
        char[] cs = "hello".ToCharArray();
        Array.Reverse(cs);
        Console.WriteLine(new string(cs));
        Console.WriteLine(@"raw \n text" + """ "raw" """);
        Console.WriteLine($"{"left",-8}|{"right",8}|{3,4}|{2.5,-6:F1}|");
        switch (t.Length) { case 0: Console.WriteLine("empty"); break; case > 10 and < 20: Console.WriteLine("medium"); break; default: Console.WriteLine("long"); break; }
    }
}
