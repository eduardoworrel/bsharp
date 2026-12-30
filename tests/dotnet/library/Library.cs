// A C# library with one of each shape the bridge has to carry. Used by tests/dotnet/library.bs.
using System.Globalization;

namespace Sample;

public enum Level : byte { Low = 1, High = 200 }

[Flags] public enum Marks { None = 0, Bold = 1, Wide = 2 }

public interface INamed { string Name { get; } string Greet(string who) => $"{who}, meet {Name}"; }

public interface ICell<T> { T this[int i] { get; set; } bool Fits(T value); }

public static class NamedExtensions
{
    public static string Shout(this INamed named, int times = 1) => string.Concat(Enumerable.Repeat(named.Name.ToUpperInvariant(), times));
    public static T Same<T>(this T value) where T : INamed => value;
}

public abstract class Animal(string name) : INamed
{
    public string Name { get; set; } = name;
    public abstract string Sound();
    public virtual string Describe() => $"{Name} says {Sound()}";
    public Animal? Friend { get; set; }
}
public class Dog(string name) : Animal(name)
{
    public override string Sound() => "woof";
    public int Tricks;
    public sealed class Collar(string text) { public string Text => text; }
    public Collar MakeCollar() => new(Name + "'s");
}

public struct Counter { public int Value; public void Add(int n = 1) => Value += n; public static Counter operator +(Counter a, Counter b) => new() { Value = a.Value + b.Value }; public static implicit operator int(Counter c) => c.Value; }

public class Button
{
    public event Action<string, int>? Clicked;
    public event EventHandler? Closed;
    public void Click(string who) => Clicked?.Invoke(who, who.Length);
    public void Close() => Closed?.Invoke(this, EventArgs.Empty);
}

public static class Shapes
{
    public const int Limit = 99;
    public const string Motto = "say \"hi\"\n";
    public static readonly double Ratio = 1.5;
    public static int Shared = 3;

    public static string Numbers(sbyte a, byte b, short c, ushort d, int e, uint f, long g, ulong h, float i, double j, bool k, char l, nint m) => string.Create(CultureInfo.InvariantCulture, $"{a} {b} {c} {d} {e} {f} {g} {h} {i} {j} {k} {l} {m}");
    public static char Next(char c) => (char)(c + 1);
    public static bool Not(bool b) => !b;
    public static long Big() => long.MinValue;
    public static Level Raise(Level l) => l == Level.Low ? Level.High : Level.Low;
    public static Marks Mix(Marks a, Marks b) => a | b;
    public static string? Maybe(string? s) => s is null ? "was null" : null;
    public static int? Half(int? n) => n is { } v && v % 2 == 0 ? v / 2 : null;
    public static Level? Parse(string s) => Enum.TryParse<Level>(s, out var l) ? l : null;
    public static Counter? Some(bool yes) => yes ? new Counter { Value = 7 } : null;

    public static void Swap(ref string a, ref string b) => (a, b) = (b, a);
    public static void Double(ref int n) => n *= 2;
    public static bool Split(string s, out string head, out int size, out Dog? dog) { head = s[..1]; size = s.Length; dog = s.Length > 3 ? new Dog(s) : null; return size > 1; }
    public static int Total(in int a, params int[] rest) => a + rest.Sum();
    public static string All(params object?[] items) => string.Join("|", items.Select(i => Convert.ToString(i, CultureInfo.InvariantCulture)));

    public static void Reverse(byte[] data) => Array.Reverse(data);
    public static void Fill(Span<int> data, int value) => data.Fill(value);
    public static int Sum(ReadOnlySpan<int> data) { int n = 0; foreach (var x in data) n += x; return n; }
    public static ReadOnlySpan<char> Tail(ReadOnlySpan<char> s) => s[1..];
    public static string[] Words(string s) => s.Split(' ');
    public static Dog[] Pack(params string[] names) => [.. names.Select(n => new Dog(n))];
    public static int Count(Dog[] dogs) => dogs.Length;
    public static bool[] Flags() => [true, false, true];
    public static char[] Letters() => ['a', 'é'];
    public static double Average(IEnumerable<int> xs) => xs.Average();
    public static (int, string) Pair() => (1, "two");
    public static Dictionary<string, List<int>> Nested() => new() { ["a"] = [1, 2], ["b"] = [3] };

    public static int Apply(Func<int, int, int, int, int> f) => f(1, 2, 3, 4);
    public static string Each(string[] items, Func<string, string> f) => string.Join(",", items.Select(f));
    public static Dog Rename(Dog dog, Func<Dog, Dog> f) => f(dog);
    public static int? Try(Func<int, int?> f) => f(4);
    public static T Pick<T>(bool first, T a, T b) => first ? a : b;
    public static string TypeName<T>() => typeof(T).Name;
    public static T Create<T>() where T : new() => new();
    public static int Parallel(int n, Func<int, int> f) => Enumerable.Range(0, n).AsParallel().WithDegreeOfParallelism(4).Select(f).Sum();
    public static async Task<Dog> Later(string name) { await Task.Delay(5); return new Dog(name); }
    public static async Task Broken() { await Task.Yield(); throw new InvalidOperationException("broken on purpose"); }
    public static ValueTask<int> Quick() => new(5);
    public static void Fail(string text) => throw new ArgumentException(text);
    public static Action? Kept;
    public static void Keep(Action a) => Kept = a;
    public static void RunKept() => Kept!();

    public static int UseCell(ICell<int> c) { c[1] = 7; return c[2] + c[3]; }

    public static unsafe int* Pointer() => null;
    public static int[,] Grid() => new int[1, 1];
}

public class Box<T>
{
    public Box(T value) => Value = value;
    public T Value { get; set; }
    public T? Other { get; set; }
    public T[] Twice() => [Value, Value];
    public Box<U> Map<U>(Func<T, U> f) => new(f(Value));
    public class Lid { public string Text => typeof(T).Name; }
    public Lid MakeLid() => new();
}
