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

## Refinements

`Refinements.cs` walks each body that converts to a refined type (`SRefine` marks the place). The state has a range for each number, the length of each text, calls known to be true or false, and which variables are equal; both sides of a branch narrow it. In loops, ends that keep growing jump to the next constant of the function.

## Tasks

`runtime/bstask.c` puts new tasks in a queue that about one OS thread per processor serves. A task keeps its thread until it ends, so locals, native code, sanitizers and debuggers see ordinary threads. While a task waits for another one, for a socket or in C code that blocks, its thread does not count, and another takes the next task from the queue. A task that computes for long cannot keep the others from starting: a watcher adds a thread when nobody has taken a queued task for 2 ms. Joining a task that has not started runs it in the thread that joins. None of this limits how many tasks can wait for each other at once.

In tests the threads pass a baton: one runs at a time, every wait or lock is a scheduling point, and the next task comes from a seed or from the prefix being explored. C code that blocks must use `bs_wait_fd`, `bs_sleep` or `bs_block_enter`/`bs_block_exit`.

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

## Optimised programs

- `CGen.Loops.cs` writes an innermost counted loop twice when it indexes arrays. A guard tries the first and the last value of the counter in every index and sum that moves in a straight line with it; when both ends are right, the copy without checks runs, which clang can turn into vector instructions. Otherwise the usual loop runs and stops at the exact step.
- Blocks up to 512 bytes come from an allocator in `bsrt.c`: spans of 64 KB of one size, a free list per thread, and batches shared between threads. Debug builds, sanitizers, the profiler and WebAssembly use malloc.
- Tried without a gain worth its cost: `-O3`, and `x86-64-v2` as the default. `x86-64-v3` makes a matrix product 15% faster and little else, so it is an option (`--cpu`) and programs keep running on every x64 processor. With it, `-ffp-contract=off` keeps the results the same.
- A thread takes new blocks in pieces, 8 at first and then twice as many each time, because a server can have a thread for each connection. For the same reason the stack that reports a stack overflow is mapped, not a thread-local array: the C library would write zeros over it in each thread.
- A thread that waits for another task looks for the answer during 5 µs before it sleeps (`look_ahead` in `bstask.c`), since sleeping and waking takes longer. At most half of the processors do this at once, and a thread for which it does not pay off tries less often. Waits on sockets go straight to the system.
- `HttpServer` gives each connection a task of its own while there are few of them (`Seats`), which costs the least calls to the system. With more, connections that wait for a request are parked in one selector (`HttpHall`), and a few workers take those whose request arrived. Whoever finds nothing to do waits in the selector itself, so an exchange with one client needs no switch between threads. A handler that blocks keeps its worker; the task that runs the server looks every millisecond, only while requests arrive, whether more workers are needed. Listeners that are not sockets, like those of `MemoryNetwork`, always use a task for each connection.
- A generic virtual or interface method cannot have a slot in the type table, because its instances are not known there. A call goes through a function `any_*`, written last, that compares the type of the object with every type the program creates.
- A class that no other extends is freed, and its virtual methods called, without its type table (`IsExact`).
- A function that never returns is compiled as cold and out of line (`NeverReturns`). The indexers of the library therefore fail through a small function of their own (`Outside`, `Missing`), so that the check and the access fit in the caller. Index comparisons there are written `unchecked((uint)i)`: the plain cast is itself checked, and would test the same thing twice.
- `Raw.IsCopy<T>()` and `Raw.EqualIsSame<T>()` are known at compile time. The first lets a list copy a block of memory instead of cloning items one by one. The second says that equal values cannot be told apart, so `Sort` may use `QuickSort.bs`, which has no branch that depends on the items, moves them in place and falls back to a heap sort on bad inputs. Everything else goes through the stable merge sort.
- `Dictionary` and `HashSet` find an entry by the high bits of its hash times an odd constant, so an integer is its own hash. The key and its value are next to each other.
- Regular expressions without groups run on automata whose states are built as the text needs them (`Automaton.bs`): one looks for an end, a second one, on the reversed pattern, for the start. Too many states, or a group to fill, and the search goes on with the simulation of `Matcher.bs`. Before that, `Candidate` passes over what no match can start with, by several bytes at a time.
- `runtime/pow10.h`, written by `eng/pow10.py`, has the powers of ten that writing and reading floating-point numbers need.

## Converting C#

`src/compiler/Migrate`, behind `bsharp migrate`.

- `CSharpInput` binds the C# with the same Roslyn, without the `bsharp` feature, against the .NET libraries that MSBuild names.
- `Facts` works out what C# leaves unsaid: which methods change what, which errors leave each function, which services it uses. Versions of one virtual or interface member are a family and share their facts.
- `Converter` walks the C# and makes small `Edits`. `Rendered` remembers where each part of the result came from.
- `Migration` checks the result with `Analysis`, takes each diagnostic back to the C# behind it, learns a fact from it (this parameter is moved, this value is copied) and converts again from the C#. It stops when there is nothing more to learn. The errors left become decisions.
- A repair may only say who owns something, or copy a value whose copy nobody can tell from it (`Shapes.Immutable`). Anything else that could change what a program does needs a `Decide` or a `Check`.
- `Library` lists the .NET members that were compared with those of B#. To add one, put a call in a program of `tests/migrate` first.

## Reusing earlier work

Everything is in the cache folder (`BSHARP_CACHE`), and every key includes the compiler, the library and the options, so nothing has to be cleaned by hand.

- **Finished programs** (`Reuse.cs`): the same command over the same files copies the program. Programs that use .NET are always built.
- **Checks** (`Incremental.cs`): while the text outside function bodies is the same, only functions whose body changed are bound and checked, and then those that call one whose borrow summary changed. Only a check without errors is saved. Summaries of library functions have their own file, shared by programs.
- **Objects** (`Shards.cs`): a debug build splits the C into parts that stand alone: one for each source file, one for the program and twelve for the library. A part with the same text is not compiled again. For this, names in C carry a number made from the symbol (`Stamps.cs`), never from the order in which things were found, and `#line` has full paths.

`BSHARP_TIMES=1` shows how long each step took.

## User interfaces

`lib/System/UI` and `lib/System/Tty`. How the parts fit is in [ui.md](ui.md#how-it-works).

## Adding to the library

Write `.bs` files under `lib/`. Raw memory (`Raw`) and `unsafe` belong only there. C support goes in `runtime/`. `./bsharp corlib` binds and checks the whole library.

## Language server and debugger

Both are in `src/compiler/Tools` and use the compiler in-process; what they do for a user is in [editors.md](editors.md).

- The language server binds each program on demand and answers from Roslyn's semantic model. The full analysis runs on a thread of its own, always on the newest text. `Analysis.Mark` and `Analysis.Release` drop what each run leaves in the shared tables, so memory does not grow.
- Trees contain tokens the rewriter inserted or replaced. `Structure` walks only what the author wrote; use it instead of `DescendantTokens`.
- Generated C has a `#line` before every line. `CGen.DebugMap` writes what LLDB cannot know: B# names, types, field offsets, scopes and one-line properties. `CGen.LayoutChecks` makes the C compiler confirm the offsets.
- `DebugAdapter` is a DAP server for the editor and a DAP client of `lldb-dap`. `Inspector` reads values from memory and `Evaluator` evaluates expressions; neither runs code of the program. A new collection needs a case in `Inspector.Sequence` or `ShowCore` to be shown by its contents.

## System services, cryptography and TLS

- Files, clock, randomness, environment, network and processes are services (`lib/System`, `lib/System/IO`, `Net`, `Diagnostics`). The real layers are called `HostX` and marked `[Host]`; each has a double for tests (`MemoryFileSystem`, `ManualClock`, `SeededRandom`, `MemoryEnvironment`, `MemoryNetwork`, `ScriptedProcesses`). Their C side is `runtime/bsio.c` (POSIX and WASI), `bsio_win.c` (Windows) and `bsio_net.c` (sockets of both). A server with many connections and few tasks uses `Network.Select()`: a `Selector` waits for all of them at once (epoll, kqueue or WSAPoll), `ReadNow` and `WriteNow` do what can be done without waiting, and a `Waker` interrupts the wait from another task. `apps/cinnabar` is built on it.
- Windows programs are built with the headers and libraries of MinGW-w64 and need nothing installed. `--windows` builds them from another system and runs them in Wine; `eng/test.sh` does so when both are there. `runtime/bswin.h` holds what that side of the runtime shares. A thread waits for sockets with `select` and for processes and pipes with kernel events (`bs_wait_fd` with no events), and either wait ends when the task is cancelled.
- `runtime/bscrypto*.c` and `runtime/bstls.c` wrap Mbed TLS and Monocypher, vendored in `runtime/vendor`, the former with a patch that adds Ed25519. `src/compiler/Vendor.cs` compiles them once per platform into the user's cache (`BSHARP_CACHE`), and only programs that use them link them.
- The C side has no source of randomness or time of its own: seeds come from `Random` and dates from `Clock`, so tests that provide doubles repeat exactly.
- TLS runs over memory. `lib/System/Net/Security/Tls.bs` moves the bytes between the engine and any `Connection`, so waits, timeouts and cancellation are those of the connection.
- A client keeps what it needs to resume its last sessions with each host (`bstls.c`, up to four per host), and a server hands its state to the client in encrypted tickets, so it keeps nothing. A session is used once, and only while the certificate it was opened with is valid.

## Command line, packages and releases

- `src/compiler/Cli` holds the commands. `Cli.cs` lists them; each larger one has its own `Cli.NAME.cs`. A `CliError` is a message for the person, without a stack trace.
- `Projects` reads `bsharp.toml` and turns every package into a compilation of its own; `Resolver` chooses versions and writes `bsharp.lock`; `Permissions` refuses native code and services that were not granted.
- `NativeToolchain` is the only place that starts Clang. Objects of the runtime are kept in the user's cache by content.
- `Toolchains` installs versions and hands over to the one a project asks for. A compiler built from source never hands over.
- `Rewriter` has the rules of `bsharp rewrite`; `migrations/to-X.Y.Z.toml` are the ones for each version.
- `eng/package.py` makes the packages of all four systems on one Linux x64 machine (it links the Linux ones with Zig, against an old glibc). `eng/foreign.py` runs the Windows package in Wine and the arm64 one in qemu. GitHub Actions is not used: `ci.yml` only runs by hand.
- [releasing.md](releasing.md) says how a version is prepared and published with `eng/release.py`, and what a real Mac and a real Windows still have to show.
- The compiler must start without OpenSSL, which .NET loads for every hash on Linux. Use `BSharp.Sha256`, never `SHA256`. Only downloads and .NET packages may need it.

## Commands

```
eng/b.sh                 build the compiler, print only errors
./bsharp run file.bs     build and run (debug builds count allocations and report leaks)
./bsharp test dir        run `test` blocks, one process per test
./bsharp corlib          check the base library
eng/test.sh [SUITE]      every suite below, all at once, with a compiler built to machine code; BSHARP names another one, --system tests a package in an emulator
eng/package.py           the package people install: out/bsharp-VERSION-SYSTEM-ARCH.tar.gz; `all` builds the four systems
eng/release.py           everything before a version: packages, extension, tests, checksums; --publish sends it
eng/run-tests.sh [-w]    tests/run: programs with expected output; -w runs them on WebAssembly
eng/run-testing.py [-w|-W]  tests/testing: what `bsharp test` prints, and which tests run after a change
eng/run-tests.sh -d tests/dotnet   programs that use .NET libraries; how the bridge works is in docs/dotnet.md
eng/run-tools.sh [name]  tests/tools: the language server and the debugger, through their protocols
eng/run-errors.py        tests/errors and examples/rejected: programs that must not compile
eng/run-migrate.py       tests/migrate: C# programs, converted; both versions run and must print the same, or say where not
eng/run-guide.py         examples/, and the code in docs/guide: it must compile and print what the page says
bench/run.py             the benchmarks against C# and Blood
apps/cinnabar            a rewrite of part of Microsoft's Garnet, with its own tests and benchmark
dotnet run --project src/reference   writes docs/reference from the /// texts in lib/
eng/regen.sh             regenerate Roslyn's derived sources
```
