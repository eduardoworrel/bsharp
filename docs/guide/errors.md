# Errors

B# has no exceptions. A function that can fail says how, in its signature, and returns either its value or an error.

```csharp
record Missing(string Key);

static int Lookup(Dictionary<string, int> map, string key) fails Missing
{
    if (map.Get(key) is Some(var value)) return value;
    fail new Missing(key.Clone());
}

static int Sum(Dictionary<string, int> map) fails Missing => Lookup(map, "a")? + Lookup(map, "b")?;

var map = new Dictionary<string, int> { { "a", 1 } };
Console.WriteLine(Lookup(map, "a") ?? -1);
Console.WriteLine(Lookup(map, "z") ?? -1);
try { Console.WriteLine(Sum(map)?); }
catch (Missing e) { Console.WriteLine($"no {e.Key}"); }
```

```output
1
-1
no b
```

| | |
|---|---|
| `fails A, B` | The errors a function may return. Any type can be an error. |
| `fail e;` | Returns `e` as an error. |
| `call()?` | Continues with the value, or returns the error to the caller. |
| `call() ?? other` | Continues with the value, or with `other`. |
| `try { … } catch (A e) { … }` | Handles the errors that `?` meets inside the block. |
| `catch (Base e) { … }` | Takes the errors of `Base` and of the classes derived from it. |
| `catch (A e) when (test) { … }` | Takes the error only when the test holds. |
| `throw;` | Inside a `catch`, sends the error on as the type it was raised with. |

Forgetting an error does not compile, whether you ignore it or fail to declare it:

```csharp
record Broken(string Why);

static int Parse(string text) fails Broken => text == "1" ? 1 : fail new Broken(text.Clone());

static void Ignores() { Parse("x"); }                  //! BS3002
static int Hides() => Parse("x")?;                      //! BS3001
static int Passes() fails Broken => Parse("x")?;
static void OnPurpose() { _ = Parse("x"); }
```

## The result as a value

A call without `?` gives a `Result<T, E>`, which you can keep, pass on and take apart.

```csharp
var r = int.Parse("4x2");
Console.WriteLine(r.IsError);
Console.WriteLine(int.Parse("42") is { IsOk: true } ok ? ok.Value + 1 : 0);
```

```output
true
43
```

## Cleaning up

Values clean up after themselves ([ownership](ownership.md)). For anything else, `defer` runs when the block is left in any way, and `errdefer` only when it is left with an error. The last one written runs first.

```csharp
record Full;

static void Save(bool full) fails Full
{
    Console.WriteLine("open");
    defer { Console.WriteLine("close"); }
    errdefer { Console.WriteLine("remove the half-written file"); }
    if (full) fail new Full();
    Console.WriteLine("write");
}

_ = Save(false);
_ = Save(true);
```

```output
open
write
close
open
remove the half-written file
close
```

## Errors and bugs

An index out of range, an overflow, a division by zero and a failed `Assert` are bugs in the program, not results to handle. They end the program, or the test, with a message and the place. Use `Get`, `Check` or a comparison where such a value can come from outside.
