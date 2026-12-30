# Architecture

```
.bs files
  → token rewriter (src/roslyn/.../Parser/BSharpTokenRewriter.cs)   B# constructs become equivalent C# tokens
  → Roslyn parser and binder (src/roslyn, few patches marked "B#:")  names, types, overloads, nullability, exhaustiveness
  → IOperation tree → MIR (src/compiler/Lower*.cs)                   explicit places, moves, borrows, drops, services
  → checker (src/compiler/Checker.cs)                                ownership, loans, return and store summaries
  → monomorphisation and C (src/compiler/CGen.cs, CTypes.cs)
  → clang: native, or wasm32-wasi; linked with runtime/bsrt.c; wasm-opt when tasks need fibers
```

There is no IL and no garbage collector. `lib/` is the base library, written in B# and compiled with every program (only what is reachable is generated).

## Token rewriter

The C# lexer runs over the whole file, then the rewriter edits the token list before the parser sees it. Replaced tokens keep their text and trivia; inserted tokens have zero width. The tree still reproduces the source, and diagnostics point at the original text. Later phases recognise a construct by the token's text:

| B# | Tree the parser sees |
|---|---|
| `mut T x`, `f(mut x)` | `ref` with text `mut` |
| `mut`/`move` before a method | `unsafe` modifier with that text |
| `move x` | `checked(x)` with text `move` |
| `move T x` (parameter) | `[move] T x` |
| `view T` | `global::System.View<T>` |
| `needs A, B` / `fails E` | `where` clause with that text |
| return type under `fails E` | `Result<T, E>`; several errors use `OneOf<…>`; `void` uses `Unit` |
| `fail e` | `throw e` |
| `expr?` | `expr.Propagate()` |
| `provide (a, b) { }` | nested `lock` |
| `defer`, `errdefer`, `scope` | `unsafe { }` with that text |
| `fork e` | `Task.Fork(() => e)`; as a statement, the lowering gives it to the enclosing scope |
| `all { a, b }`, `race`, `any` | `Task.All(() => a, () => b)`, … |
| `scope (n) { }` | `unsafe { Task.Limit(n); { } }` |
| `shareable service` | `unsafe interface` with those texts |
| `service`, `layer` | `interface`, `class` |
| `enum` with payload or type parameters | `union` with one nested `record` per case |
| `type P = T where value …;` | struct with `Value`, conversions and `Check` |
| `test "x" { }` | `[test("x")] public static void __testN()` |
| `@derive(A)` | `[derive(typeof(A))]` |
| file-level function | member of `internal static partial class Globals` |

Inserted nodes that share a position with a method body confuse Roslyn's position-based binder lookup. Keep inserted parameters and types before the body's first token.

## Values

- Every type's all-zero state is empty and safe to drop. A move copies the bits and zeroes the source, so there are no drop flags.
- `string` is `{ptr, len, cap}` in UTF-8, by value. `cap == 0` means the bytes are borrowed; a null `ptr` is `null`. `char` is a 32-bit scalar; `s[i]` is a byte.
- `T[]` is `{ptr, len}`. Classes and interfaces are one pointer to a header with a type descriptor. Structs, tuples and enums are plain values; recursive enums box their payload.
- A closure is a pointer to `{code, drop, captures…}`. A borrowed closure lives in the creator's frame; a stored one needs `move` or only `Copy` captures.
- `view T` has the same bits as `T` and is never dropped. `mut` and `ref` are pointers.

## Calling convention

A plain parameter is a read-only borrow. `mut` is an exclusive borrow, repeated at the call. `move` takes ownership. Services in `needs` are hidden trailing parameters, sorted by name. Method `this` follows the method's `mut`/`move` modifier.

## Checker

Each borrow is a loan on a place. Each local carries the loans its value may hold, split in *outer* (the borrow itself) and *inner* (borrows stored inside the value). A loan matters only while a live local holds it. Calls apply a summary computed by the same analysis on the callee: which parameters flow to the result and which are stored in other parameters. Virtual calls, closures and native code use a conservative summary based on types.

## Tasks

`runtime/bstask.c` runs each task on a reused OS thread. In tests the same threads pass a baton: one runs at a time, every wait or lock is a scheduling point, and the next task comes from a seed or from the prefix being explored. C code that blocks must use `bs_wait_fd`, `bs_sleep` or `bs_block_enter`/`bs_block_exit`.

Library attributes the compiler knows: `[Task]` parameter (closure runs once on another task and may borrow), `[Concurrent]` parameter (called by several tasks, so no `mut` captures), `[Shareable]` type (safe to share), `[HoldsBorrows]` type (keeps borrows its fields do not show, used until freed), `[Owned]` type parameter (cannot hold borrows). `CGen.Shared` checks captures after monomorphisation.

On WebAssembly tasks are fibers (`BS_FIBERS`, set only for programs that create tasks). Each has a 256 KB stack for what needs an address, and a record where the `--asyncify` pass of wasm-opt saves its frames. `bs_run_fibers` is the one function that calls fibers and that all of them return to; it must not be inlined, so in release builds clang gets no chance to run wasm-opt before that pass. The deterministic scheduler is the same as on native, and outside tests the next runnable task goes on.

## Tests

`runtime/test.c` runs each test in a child process that shares one block of state with the runner: `fork`, the program started again on Windows, or a new instance of the module on WebAssembly. Everything a run decides comes from two tapes: the values a property draws and the task that runs next. Replay imposes the tapes; shrinking edits them (removes spans, lowers numbers) and keeps any edit that fails in the same way, so it knows nothing about types. `CGen.Arbitrary.cs` generates the drawing of each type from those numbers. `Affected.cs` hashes the C that each test reaches to decide what has to run.

## Iterators

An iterator is lowered as one MIR body with `TYield` ends: where to resume, where to go when abandoned, and whether it is the start. CGen turns it into a heap object that extends `Seq<T>`, with the variables as fields and `X_next(self, slot)` as the body; a null slot means abandon. The checker treats variables as in any body, and items as leaving it.

## Generated intrinsics

The generator writes display, equality, hashing, cloning and comparison for any type on demand (`CTypes.cs`: `Show`, `Equal`, `Hash`, `Clone`, `Compare`). An `extern` method without `[Native]` in the library maps to one of them by name. `[Native("symbol")]` calls C directly.

## Shapes

`CGen.Shape.cs` writes, on demand, a constant description of a type (`bs_shape`) and two functions per type and visitor: one walks a value into an
`IShapeWriter`, the other builds it from an `IShapeReader`. The visitor is known at compile time, so there is no dispatch and nothing is boxed.
`Deriving.cs` decides which members count, which constructor builds the value and why a trait does not fit (BS7001 to BS7003). A type that needs
its own form implements `IShaped<T>` and says its kind with `[Shape(...)]`, as `List<T>` does.

## User interfaces

`lib/System/UI` and `lib/System/Tty`. How the parts fit is in [ui.md](ui.md#how-it-works).

## Adding to the library

Write `.bs` files under `lib/`. Raw memory (`Raw`) and `unsafe` belong only there. C support goes in `runtime/`. `./bsharp corlib` binds and checks the whole library.

## System services, cryptography and TLS

- Files, clock, randomness, environment, network and processes are services (`lib/System`, `lib/System/IO`, `Net`, `Diagnostics`). The real layers are called `HostX` and marked `[Host]`; each has a double for tests (`MemoryFileSystem`, `ManualClock`, `SeededRandom`, `MemoryEnvironment`, `MemoryNetwork`, `ScriptedProcesses`). Their C side is `runtime/bsio.c` (POSIX and WASI), `bsio_win.c` (Windows) and `bsio_net.c` (sockets of both).
- Windows programs are built with the headers and libraries of MinGW-w64 and need nothing installed. `--windows` builds them from another system and runs them in Wine; `eng/test.sh` does so when both are there. `runtime/bswin.h` holds what that side of the runtime shares. A thread waits for sockets with `select` and for processes and pipes with kernel events (`bs_wait_fd` with no events), and either wait ends when the task is cancelled. 
- `runtime/bscrypto*.c` and `runtime/bstls.c` wrap Mbed TLS and Monocypher, vendored in `runtime/vendor`. `src/compiler/Vendor.cs` compiles them once per platform into the user's cache (`BSHARP_CACHE`), and only programs that use them link them.
- The C side has no source of randomness or time of its own: seeds come from `Random` and dates from `Clock`, so tests that provide doubles repeat exactly.
- TLS runs over memory. `lib/System/Net/Security/Tls.bs` moves the bytes between the engine and any `Connection`, so waits, timeouts and cancellation are those of the connection.

## Commands

```
eng/b.sh                 build the compiler, print only errors
./bsharp run file.bs     build and run (debug builds count allocations and report leaks)
./bsharp test dir        run `test` blocks, one process per test
./bsharp corlib          check the base library
eng/run-tests.sh [-w]    tests/run: programs with expected output; -w runs them on WebAssembly
eng/run-testing.py [-w|-W]  tests/testing: what `bsharp test` prints, and which tests run after a change
eng/run-tests.sh -d tests/dotnet   programs that use .NET libraries; how the bridge works is in docs/dotnet.md
eng/run-errors.py        tests/errors and examples/rejected: programs that must not compile
eng/run-guide.py         examples/, and the code in docs/guide: it must compile and print what the page says
bench/run.py             the benchmarks against C# and Blood
dotnet run --project src/reference   writes docs/reference from the /// texts in lib/
eng/regen.sh             regenerate Roslyn's derived sources
```
