# B#

A C# with what sets the [Blood](https://github.com/anomalyco/blood) language apart: compile-time ownership without lifetime annotations, explicit `move` and `mut`, typed services and effects, errors as values, sum types, refinements, structured concurrency and a runtime without a garbage collector, for native targets and WebAssembly.

**Status:** under construction. This README only describes as done what already has tests.

The compiler is derived from [Roslyn](https://github.com/dotnet/roslyn) (`src/roslyn`, tag `Visual-Studio-2026-Version-18.9.3`, commit `35d9211b`), MIT license.

## Using it with .NET

A B# program can call .NET, NuGet packages and C# projects without writing bindings. See [docs/dotnet.md](docs/dotnet.md).

## Editors and debugging

A language server, a debugger and a VS Code extension are included. See [docs/editors.md](docs/editors.md).

## User interfaces

The same app runs in a terminal, in a native window and in a browser page through WebAssembly. See [docs/ui.md](docs/ui.md) and [examples/ui](examples/ui).
