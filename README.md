# B#

A C# with what sets the [Blood](https://github.com/anomalyco/blood) language apart: compile-time ownership without lifetime annotations, explicit `move` and `mut`, typed services and effects, errors as values, sum types, refinements, structured concurrency and a runtime without a garbage collector, for native targets and WebAssembly.

**Status:** under construction. This README only describes as done what already has tests.

The compiler is derived from [Roslyn](https://github.com/dotnet/roslyn) (`src/roslyn`, tag `Visual-Studio-2026-Version-18.9.3`, commit `35d9211b`), MIT license.

```csharp
static int PageSize() needs FileSystem => int.Parse((File.ReadAllText("page_size.txt") ?? "").Trim()) ?? 25;

test "the page size comes from a file"
{
    provide (new MemoryFileSystem())
    {
        File.WriteAllText("page_size.txt", "50\n")?;
        Assert.Equal(50, PageSize());
    }
}
```

`PageSize` says that it needs files, so the test can give it some in memory. `??` handles the errors, which are part of the signature of `ReadAllText`. Everything is freed when its owner's scope ends.

## Install

```sh
curl -fsSL https://raw.githubusercontent.com/eduardoworrel/bsharp/main/install.sh | sh     # Linux and macOS
irm https://raw.githubusercontent.com/eduardoworrel/bsharp/main/install.ps1 | iex          # Windows, in PowerShell
```

No version has been published yet, so these commands find nothing for now. Build it from this repository: [start](docs/guide/start.md) says how.

## Read

- [Guide](docs/guide/README.md): start here.
- [Examples](examples/README.md): one program for each thing that B# takes from Blood.
- [Reference](docs/reference/README.md) of the base library.
- [Benchmarks](bench/README.md) against C# and Blood.
- [Jotter](packages/jotter/README.md): Newtonsoft.Json rewritten in B#, measured against the original and System.Text.Json.
- [Cinnabar](apps/cinnabar/README.md): a cache server for Redis clients, rewritten from part of Microsoft's Garnet and measured against it.
- [Differences from C#](docs/differences.md) on one page.

## Using it with .NET

A B# program can call .NET, NuGet packages and C# projects without writing bindings. See [docs/dotnet.md](docs/dotnet.md).

`bsharp migrate` converts a C# project to B# and reports what a person has to decide. See [From C# to B#](docs/guide/migrating.md).

## Editors and debugging

A language server, a debugger and a VS Code extension are included. See [docs/editors.md](docs/editors.md).

## User interfaces

The same app runs in a terminal, in a native window and in a browser page through WebAssembly. See [docs/ui.md](docs/ui.md) and [examples/ui](examples/ui). [demos](demos/README.md) has two pages to try: a board of cards, and a particle simulation in B# and C# side by side.
