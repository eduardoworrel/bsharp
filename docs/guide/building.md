# Targets and speed

## Native

```sh
bsharp build app.bs -o app --release
```

The result is one file that needs nothing but the C library: no runtime to install and no warm-up. Without `--release` the program is not optimized, keeps the information for a debugger, and reports leaks when it ends.

| | |
|---|---|
| `--release` | Optimizes, and leaves out the leak report. |
| `--sanitize`, `--sanitize-threads` | Checks memory and data races while running. |
| `--keep-c` | Keeps the C code that the compiler generated, as `NAME.c`. |

## WebAssembly

```sh
bsharp run app.bs --wasm                 # with Node
bsharp build app.bs --wasm -o app.wasm   # a WASI module
bsharp run app.bs --web                  # serves a page that runs the app
bsharp build app.bs --web -o site        # that page, as files
```

[examples/ui/tasks.bs](../../examples/ui/tasks.bs) is one program that runs in a terminal and in a browser.

What differs there: a task runs to its end when it is created, there are no file locks, processes or raw sockets, and .NET libraries are not available.

## What costs time

- **Copies are visible.** `.Clone()` is the only thing that copies a string or a collection. Prefer a `view` or a `move`.
- **Allocation is one call per object.** `record struct`, `struct` and enums are stored in place; classes, strings built at run time, arrays and collections allocate. Give `List<T>` its capacity when you know it.
- **Freeing is part of the work.** There are no pauses, and memory in use stays close to what the program needs.
- **Services and closures passed down** cost a call through a pointer.
- **Arithmetic and indexes are checked.** `unchecked(...)` skips the overflow check where wrapping is intended.

[Benchmarks](../../bench/README.md) compares B# with C# and Blood, and has the programs.
