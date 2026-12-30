# Types

Classes, structs, records, interfaces, generics, tuples and patterns are those of C#. This page has what B# adds or changes.

## Sum types

An `enum` can give each case its own data. A value is exactly one of the cases.

```csharp
enum Shape
{
    Circle(double Radius),
    Rect(double Width, double Height),
    Empty;

    public double Area() => this switch
    {
        Circle(var r) => Math.PI * r * r,
        Rect(var w, var h) => w * h,
        Empty => 0.0,
    };
}

foreach (var shape in new[] { Shape.Rect(2.0, 3.5), Shape.Empty }) Console.WriteLine($"{shape} has {shape.Area()}");
Console.WriteLine(Shape.Circle(1.0) == Shape.Circle(1.0));
```

```output
Rect(2, 3.5) has 7
Empty has 0
true
```

A `switch` over an enum covers every case. When you add a case, the compiler shows every place that has to learn about it:

```csharp
enum Light { Red, Yellow, Green }

static bool MayGo(Light light) => light switch { Light.Red => false, Light.Green => true };   //! BS5001
```

Cases may contain the type itself, which makes trees short to write. See [sum_types.bs](../../examples/sum_types.bs).

## Option and null

`Option<T>` is a sum type from the library: `Some(value)` or `None`. Lookups return it. `T?` works as in C#, but using one that may be null is an error and not a warning.

```csharp
var ages = new Dictionary<string, int> { { "ann", 30 } };
if (ages.Get("ann") is Some(var age)) Console.WriteLine(age);
Console.WriteLine(ages.Get("bob") ?? 0);

static int Length(string? text) => text == null ? 0 : text.Length;
Console.WriteLine(Length(null));
```

```output
30
0
0
```

```csharp
static int Length(string? text) => text.Length;   //! CS8602
```

## Refinements

A refinement is a type with a condition. A value becomes a `Port` only when the compiler can prove the condition, from constants, comparisons, arithmetic or a call to `Check`, so a function that takes a `Port` never checks it again.

```csharp
type Port = int where value > 0 && value < 65536;

static string Open(Port port) => $"open {port}";

int typed = 8080;
Console.WriteLine(Open(443));
if (Port.Check(typed)) Console.WriteLine(Open(typed));
```

```output
open 443
open 8080
```

```csharp
type Port = int where value > 0 && value < 65536;

static void Open(Port port) { }

static void Wrong() { Port port = 70000; }                      //! BS4001
static void Unknown(int x) { Open(x); }                         //! BS4002
static void Proved(int x) { if (x > 0 && x < 65536) Open(x); }
static void WhileRunning(int x) { Open((Port)x); }
```

`(Port)x` is checked while the program runs, and a value that breaks the condition ends it. Call `Port.Check` first on anything that comes from outside.

## Numbers

Arithmetic is checked: a sum that does not fit ends the program instead of giving a wrong number. `unchecked` wraps around, for hashes and the like. `int` and `double` do not mix without a cast.

```csharp
int big = int.MaxValue;
Console.WriteLine(unchecked(big + 1));
Console.WriteLine((double)big / 2.0);
```

```output
-2147483648
1073741823.5
```

## Text

`string` is UTF-8. `Length` and positions count bytes, `s[i]` is a byte, and `foreach` gives characters. A `char` is a whole Unicode character. [Text](../text.md) has the rest.

```csharp
string s = "olá";
Console.WriteLine($"{s.Length} bytes, {s.CharCount} characters");
```

```output
4 bytes, 3 characters
```

## Records

Records compare, hash and print by content, as in C#. The members of a `record struct` can be changed through a `mut` place; those of a `record` are fixed.

```csharp
record struct Item(string Name, int Count);

var items = new List<Item> { new Item("nail", 5) };
items[0].Count += 2;              // changes the element itself, not a copy
Console.WriteLine(items[0]);
```

```output
Item { Name = nail, Count = 7 }
```

## Iterators

A function with `yield return` gives a `Seq<T>`: one walk over items made while they are asked for. Every collection has the query methods of LINQ on top of it.

```csharp
static Seq<int> Doubles(int start)
{
    for (int n = start; ; n *= 2) yield return n;
}

Console.WriteLine(Doubles(3).Take(5).Join(" "));
Console.WriteLine(new List<int> { 5, 8, 2 }.Where(n => n > 2).Select(n => n * 10).Sum());
```

```output
3 6 12 24 48
130
```

[Collections and queries](../collections.md) has the methods and what is lazy.
