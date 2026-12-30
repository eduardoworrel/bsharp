# How B# differs from C#

B# keeps C#'s syntax, types, generics, classes, interfaces, records, patterns and overload rules. This page lists what changes.

## Ownership

Every value has one owner and is freed when the owner's scope ends. `string`, arrays and classes are not shared references.

```csharp
static int Count(List<string> xs) => xs.Count;           // borrows, read-only
static void Fill(mut List<string> xs) { xs.Add("a"); }   // borrows, exclusive
static void Keep(move List<string> xs) { }               // takes ownership

Fill(mut list);
Keep(move list);     // using `list` after this does not compile
```

- `var b = a;` borrows when `a` is a place. Write `move a` or `a.Clone()` to own.
- Returning a local moves it. A function that returns a borrow says `view T`.
- A method that changes `this` is marked `mut`; one that consumes it is marked `move`.
- `~T()` runs at a known point: the end of scope, in reverse order of declaration.
- Numbers, `bool`, `char`, enums, views and structs made only of these are copied.

## Errors

There are no exceptions. A function declares its errors; the caller handles or propagates them.

```csharp
static int Port(string text) fails FormatError => int.Parse(text)?;
int p = Port("80") ?? 8080;
try { Use(Port(s)?); } catch (FormatError e) { … }
```

Ignoring a result that may be an error does not compile. Out-of-range indexes, overflow and division by zero end the program.

## Services

```csharp
service Clock { long Now(); }
layer SystemClock : Clock { … }
static void Log(string s) needs Clock { … Clock.Now() … }
provide (new SystemClock()) { Log("start"); }
```

Calling a function whose service is neither declared nor provided does not compile.

## Types

- `enum Shape { Circle(double R), Empty }` is a sum type; `switch` over it must be complete.
- `type Port = int where value > 0 && value < 65536;` checks constants at compile time and other values when converted.
- `char` is a full Unicode scalar and `string` is UTF-8: `Length` and indexes count bytes, `foreach` gives characters.
- Arithmetic is checked by default; use `unchecked` to wrap.
- Dereferencing a `T?` that was not tested is an error.

## Programs and tests

File-level functions are visible everywhere. `static` ones never capture; others in a file with top-level statements are local functions. `test "name" { }` can appear at file level or inside a type.

## Not in B#

`dynamic`, reflection, finalizers that run at arbitrary times, `unsafe` outside the library, LINQ query syntax, exceptions.
