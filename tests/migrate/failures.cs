using System;
using System.Collections.Generic;

class AppException : Exception { public AppException(string m) : base(m) { } }
class NotFound : AppException { public string Key { get; } public NotFound(string key) : base("no " + key) { Key = key; } }
class Denied : AppException { public int Code { get; } public Denied(int code) : base("denied " + code) { Code = code; } }

class Store
{
    private readonly Dictionary<string, int> _data = new() { ["a"] = 1, ["secret"] = 2 };
    public int Get(string key)
    {
        if (key == "secret") throw new Denied(403);
        if (!_data.ContainsKey(key)) throw new NotFound(key);
        return _data[key];
    }
}

class Range1
{
    public int Low { get; }
    public int High { get; }
    public Range1(int low, int high)
    {
        if (low > high) throw new ArgumentException("low is above high");
        Low = low;
        High = high;
    }
}

static class Program
{
    static int Try(Store s, string key)
    {
        try { return s.Get(key); }
        catch (NotFound e) when (e.Key.Length > 3) { Console.WriteLine("long key " + e.Key); return -1; }
        catch (AppException e) { Console.WriteLine("app: " + e.Message); return -2; }
    }
    static int Log(Store s, string key)
    {
        try { return s.Get(key); }
        catch (Exception e) { Console.WriteLine("log " + e.Message); throw; }
    }
    static int Nested(Store s)
    {
        int total = 0;
        foreach (var k in new[] { "a", "b", "secret" })
        {
            try { total += Log(s, k); }
            catch (Denied d) { total += d.Code; continue; }
            catch (NotFound) { total += 10; }
            finally { total++; }
        }
        return total;
    }
    static int Main()
    {
        var s = new Store();
        Console.WriteLine($"{Try(s, "a")} {Try(s, "zz")} {Try(s, "zzzz")} {Try(s, "secret")}");
        Console.WriteLine(Nested(s));
        try { var r = new Range1(3, 1); Console.WriteLine(r.Low); }
        catch (ArgumentException e) { Console.WriteLine(e.Message); }
        var ok = new Range1(1, 3);
        Console.WriteLine(ok.High - ok.Low);
        try { int.Parse("12x"); } catch (FormatException) { Console.WriteLine("bad number"); }
        return ok.High;
    }
}
