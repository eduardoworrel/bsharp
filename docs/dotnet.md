# Using .NET libraries

A B# program can use .NET itself, NuGet packages and C# projects. The .NET runtime is loaded into the process when the program asks for it. B# code stays native and without a garbage collector; only the .NET objects it creates live in the .NET heap.

```csharp
#:package Newtonsoft.Json@13.0.3
using Dotnet.Newtonsoft.Json.Linq;

static string Name(string json) needs DotnetRuntime fails DotnetException
{
    var name = JObject.Parse(json)?.Item("name")?;
    return name == null ? "nobody" : name.ToString();
}

provide (DotnetHost.Start()?)
{
    Console.WriteLine(Name("{\"name\":\"B#\"}")?);
}
```

There is nothing to generate or declare. The compiler reads the .NET metadata and binds the types and members the program names.

## Choosing libraries

Directives go at the top of any file of the program:

| Directive | Adds |
|---|---|
| `#:package Name@1.2.3` | a NuGet package, with what it depends on |
| `#:project ../lib/Lib.csproj` | a C# project, built when needed |
| `#:reference lib/Lib.dll` | an assembly |
| `#:sdk Microsoft.NET.Sdk.Web` | the libraries of another SDK, such as ASP.NET Core |
| `#:property Name=Value` | an MSBuild property for the restore |

Without directives the program sees the .NET base libraries. Directives need the .NET SDK where the program is compiled.

The packages of a program may use .NET too, each with its own directives. The whole program shares one set of libraries, so .NET objects go from one package to another. When two files ask for different versions of a NuGet package, the higher one serves both. A downloaded package needs [permission](guide/packages.md) for the service `DotnetRuntime`, because .NET code can do anything and restoring it runs build scripts.

## Names

Every .NET namespace is under `Dotnet`: `System.IO.File` is `Dotnet.System.IO.File`. `using Dotnet.System.IO;` opens it. Where B# already shows a type of the same name, such as `List` or `Console`, the short name stays with B#. (`System.IO`, `System.Linq` and `System.Threading` are open in every file, but give way to a `using Dotnet…` of the same name.) Give the .NET namespace an alias instead:

```csharp
using Net = Dotnet.System.Collections.Generic;
var d = Net.Dictionary<string, int>.New()?;
```

## Members

| C# | B# |
|---|---|
| `new Regex(p)` | `Regex.New(p)?` |
| `x.Name`, `Encoding.UTF8` | `x.Name()?`, `Encoding.UTF8()?` |
| `x.Name = v` | `x.SetName(v)?` |
| `d[k]`, `d[k] = v` | `d.Item(k)?`, `d.SetItem(k, v)?` |
| `x.Changed += f` | `var s = x.AddChanged(move f)?;` and `s.Dispose()` to remove it |
| `await t`, `t.Result` | `t.Await()?`, which blocks the current thread |
| `ref`, `out` | `mut` |
| `(Dog)x`, `x is Dog` | `x.To<Dog>()?`, `x.Is<Dog>()` |

Any .NET call can throw, so each one `fails DotnetException`. The error has `Message()`, `TypeName()` and `Details()`. Operators, conversions and `foreach` cannot declare an error: an exception there ends the program.

Static members and constructors need the service `DotnetRuntime`, which `DotnetHost.Start()` provides. Methods of an object do not: having the object proves that the runtime is there.

## Values

- Numbers, `bool`, `char`, enums and `T?` of them are copied. A `char` above U+FFFF is an error, since a .NET `char` has 16 bits.
- `string` is converted between UTF-8 and UTF-16, so text is copied in both directions.
- .NET code formats and reads numbers and dates as the language of the system does, so `1.5` may become `1,5` there. B# itself never does. For the same text everywhere, call `CultureInfo.SetCurrentCulture(CultureInfo.InvariantCulture()?)?` from `Dotnet.System.Globalization` first.
- Arrays are copied. Pass `mut` to get back what .NET wrote. `Span<T>` parameters use the B# array directly, without a copy.
- A B# array goes where .NET takes `IEnumerable<T>`, `IList<T>` and similar.
- Every other type, structs included, is a B# class holding a reference. Dropping it releases the reference at once; the .NET collector frees the object after the last one. `Share()` makes a second reference. `Dispose()` is explicit, or `using var`.
- `DotnetObject` stands for `object`. Text and numbers convert to it.
- .NET interfaces are classes too, and what implements them converts implicitly. Generic methods cannot infer type arguments through that conversion: write `Enumerable.Count<int>(xs)`, or call it as an extension method, which works.

## Closures

A closure passed to .NET may be called at any time and from any thread, so it must own what it captures (`move`). Calls to one closure run one at a time. Its captured values are freed after .NET drops the delegate, or when the last `DotnetHost` ends; calling it after that throws `ObjectDisposedException` on the .NET side.

A closure that returns a value may use `?`. The error travels through .NET as the exception it is. This needs the overload to be clear: where a method has overloads that take different closures in the same place, or infers a type from the result, handle errors inside the closure. The same goes for closures without a result.

## Implementing .NET interfaces

`Implement` makes a .NET object out of closures, one for each abstract member. `getX` and `setX` are the accessors of a property. An abstract class works the same way; its constructor's arguments come first.

```csharp
var byLength = Net.IComparer<string>.Implement(compare: move (a, b) => a!.Length - b!.Length)?;
xs.Sort(byLength)?;
```

## Shipping

`bsharp build app.bs -o app` writes `app` and the directory `app.dotnet`, with the bridge and the libraries. Ship both together. The machine needs the .NET runtime (10 or later, and ASP.NET Core when used), found through `DOTNET_ROOT`, the usual install directories or `PATH`. Otherwise `DotnetHost.Start()` returns `DotnetStartError`.

## Not supported

WebAssembly, pointers, stack-only types other than spans, multidimensional arrays, arrays of arrays, members that return delegates, more than six type arguments, `required` and `init` properties, and `Implement` for types with abstract events, generic methods or `ref` parameters. Naming one of these gives an error that says why.

# How it works

```
program.bs ── names after `Dotnet.` ──► src/compiler/Dotnet (reads .NET metadata with Roslyn)
                                           ├─ B# classes          compiled with the program
                                           ├─ C stubs             linked, call through a table
                                           └─ Entry.cs + runtime/dotnet/Bridge.cs ──► app.dotnet/bsharp.bridge.dll
```

- `DotnetReferences.cs` turns directives into a project, runs `dotnet publish` once per set of libraries and caches the result, with what it builds, in `~/.local/share/bsharp/dotnet` (`BSHARP_CACHE` moves it).
- `DotnetBinder.cs` selects types. `DotnetMembers.cs` writes, for each .NET member, one static `[UnmanagedCallersOnly]` method (an *entry point*) and the B# method that calls it. A member that C# rejects is left out in a second round, with C#'s message as the reason.
- Each entry point returns 0 or a reference to the exception.
- Generic members have one entry point. It receives the B# type descriptors of its type arguments and picks an implementation made with `MakeGenericType` (`Site` in `Bridge.cs`). A generated class reports which .NET type it stands for in `DescribeDotnetType`, called by position in the virtual table.
- `Marshaller<T>` in `Bridge.cs` knows the B# layout of values passed by address. It must agree with `bsrt.h` and `CGen.Layouts`.
- `runtime/bsdotnet.c` finds hostfxr and starts the runtime.

`--keep-c` also writes the generated B# declarations to `app.dotnet.bs`. Tests are in `tests/dotnet`: `eng/run-tests.sh -d tests/dotnet` and `./bsharp test tests/dotnet/tests`.
