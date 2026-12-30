# Derived code

`@derive(...)` before a type asks the compiler to write the obvious code for it. The code is generated when compiling: nothing looks at types while the program runs, and a member that does not fit is an error.

## JSON

```csharp
@derive(Json, Show)
record User(string Name, [JsonName("e-mail")] string? Email = null, bool Admin = false);

var user = Json.Parse<User>("""{"Name": "ann", "e-mail": "ann@example.com"}""");
if (user is { IsOk: true } ok)
{
    Console.WriteLine(ok.Value.Email ?? "no address");
    Console.WriteLine(Json.Write(ok.Value));
}
if (Json.Parse<User>("""{"Name": 5}""") is { IsError: true } bad) Console.WriteLine(bad.Error);
```

```output
ann@example.com
{"Name":"ann","e-mail":"ann@example.com","Admin":false}
expected text, found `5` at line 1, column 10
```

The type of each member decides what is accepted. Refinements are checked too, and `T?` members, parameters with a default and members with an initializer may be missing. `JsonOptions` chooses indentation, the style of the names, and whether unknown members are refused.

## Command lines

```csharp
@derive(Args)
/// Copies files somewhere else.
record Copy(
    /// Files to copy.
    [Arg(Position = true)] List<string> Files,
    [Arg(Short = "t", Help = "Where they go")] string Target,
    bool DryRun,
    int Jobs = 4);

var words = new List<string> { "a.txt", "b.txt", "-t", "out", "--dry-run" };
if (Args.Parse<Copy>("copy", words) is { IsOk: true } ok) Console.WriteLine($"{ok.Value.Files.Count} files to {ok.Value.Target}, {ok.Value.Jobs} jobs");
if (Args.Parse<Copy>("copy", new List<string> { "a.txt" }) is { IsError: true } bad) Console.WriteLine(bad.Error);
```

```output
2 files to out, 4 jobs
--target is missing
Run `copy --help` for the options.
```

A `bool` is a flag, a list can repeat, and an enum with payload is a set of commands. The `///` texts become the `--help` page. [json_tool.bs](../../examples/json_tool.bs) puts `Args` and `Json` together.

## HTTP APIs

`@derive(HttpApi)` turns the methods of a service into routes for a server, and into a client with the same methods:

```csharp
using System.Net.Http;

@derive(HttpApi)
shareable service Sums { [Get("/sum/{a}")] int Add(int a, int b) fails ApiError; }

layer RealSums : Sums { public int Add(int a, int b) fails ApiError => a + b; }

var sums = new RealSums();
var api = new HttpApiServer<Sums>();
provide (new LoopbackHttp(r => api.Handle(sums, move r)))
{
    Console.WriteLine(Http.Get("http://api/sum/2?b=3")?.ReadText()?);
}
```

```output
5
```

`HttpApi.Connect<Sums>(address)` gives the client. [HTTP](../http.md#an-api-as-a-service) has the rules, and [http_api.bs](../../examples/http_api.bs) a whole program.

## The basic traits

| | |
|---|---|
| `Eq` | `==` and `!=` by content. |
| `Ord` | `<`, `>`, sorting: member by member, case by case. |
| `Hash` | Use as a key of a dictionary. |
| `Show` | `ToString()` with the contents. |
| `Clone` | `Clone()` of the whole value. |

Records and enums with payload have `Eq` and `Hash` already.

```csharp
@derive(Ord, Show)
record struct Version(int Major, int Minor);

Console.WriteLine(new Version(1, 9) < new Version(1, 10));
```

```output
true
```

A member that cannot take part is an error where it is declared:

```csharp
class Socket { public int Handle; }

@derive(Json)
class Session
{
    public string User = "";
    public Socket Socket = new Socket();   //! BS7001
}
```

## A trait of your own

`Json` and `Args` are library code without special treatment. A class marked `[ShapeTrait]` can be derived as well. `Shape.Of<T>()` describes a type: its members, their types, attributes and `///` texts.

```csharp
using System.Runtime.CompilerServices;

[ShapeTrait]
static class Table
{
    public static string Columns<[Derives(typeof(Table))] T>()
    {
        var shape = Shape.Of<T>();
        var names = new List<string>();
        for (int i = 0; i < shape.Count; i++) names.Add($"{shape.MemberName(i)} {shape.MemberShape(i).Kind}");
        return string.Join(", ", names);
    }
}

@derive(Table)
record Order(int Id, string Customer, double Total);

Console.WriteLine(Table.Columns<Order>());
```

```output
Id Int, Customer Text, Total Float
```

To read or write values, implement `IShapeReader` or `IShapeWriter`; `lib/System/Text/Json.bs` is a complete example. `[Derives(typeof(Table))]` on the type parameter makes callers bring a type that derives the trait.
