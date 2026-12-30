# Handoff

State of B# on 2026-12-30, 23:50 UTC, for someone who has never seen it. Main was at `00a0ca9`. Work was still going on, so compare with `git log origin/main` before trusting a line here.

B# is C# with what sets the [Blood](https://github.com/anomalyco/blood) language apart. The code comes from Roslyn, and programs become C, then native code or WebAssembly, without a garbage collector. Read in this order: [README](README.md), [differences from C#](docs/differences.md), [architecture](docs/architecture.md), [guide](docs/guide/README.md).

## State

Every item of the scope exists and has tests: the language, the compiler and runtime, the libraries, testing and verification, and the tools.

| Completion criterion | State |
|---|---|
| Every item exists and has tests | Yes, on Linux x64. Other systems: see below |
| An API with a database, concurrency and tests compiles to native code without a GC | Yes: `examples/shop_api.bs` |
| A web app in B# runs through WebAssembly | Yes: `examples/ui`, tested in Chromium |
| Invalid ownership, undeclared services and broken refinements do not compile | Yes for ownership, services and refinements, over 300 audit programs on 9707574. Three smaller gaps with null are open, see below |
| Memory tests show no leak and no use after free | Yes: suites `sanitize` and `sanitize-library` |
| Each benefit of Blood has an example | Yes: `examples/README.md` |
| Performance measured against C# and Blood | Yes: `bench/README.md`, measured at 566cda5. Later changes are not in the tables |

What ran where:

| System | Evidence |
|---|---|
| Linux x64, WebAssembly | Everything, 25 suites, at 61e65a1. On main 00a0ca9, in a clean container: `corlib`, `programs`, `errors`, `library`, `guide`, `testing`, `cli`, `wasm`, `testing-wasm` pass |
| Windows x64 | Only in Wine: the 6 suites pass at 61e65a1. Never on real Windows |
| Linux arm64 | Only in qemu: the 6 suites pass at 61e65a1 |
| macOS arm64 | Reported from a real Apple Silicon Mac on 2026-12-30, built from source at 566cda5 with .NET SDK 10.0.405: of 22 suites, 12 passed, 1 failed and 9 were skipped. The 0.1.0 package has **not** run on a Mac |

On that Mac:

- Passed: `corlib`, `programs`, `errors`, `guide`, `library`, `testing`, `postgres`, `cli`, `tools`, `tty`, `window-macos`, `dotnet-library`.
- Failed: `dotnet`. Its program `library` prints decimals with a comma when the locale of the machine does. It passes with `LANG` and `LC_ALL` set to `en_US.UTF-8`. A fix was being looked at.
- Skipped: `wasm`, `testing-wasm`, `web` (no WASI libraries); `windows`, `windows-library`, `testing-windows`, `window-windows` (no Wine); `window`, `text` (Linux only).

## Work not in main

| Branch | What | Next step |
|---|---|---|
| `claude/project-thread-v5kjs5` (`f624733`) | 300 audit programs in `tests/audit`, with a runner and the results on 9707574 | Decide whether it joins main, and open a pull request |

The fixes for the open null gaps (`audit/48` to `50`, and `view C y = x!` with an empty `x`) were being written and were in no branch yet.

Pull request 46 and `claude/drops-in-registers` are in main, and so are the other `claude/project-thread-*` branches.

## What to do next

1. Finish the null fixes and decide about `tests/audit`, both above. Fix the `dotnet` suite for locales that write decimals with a comma.
2. Run the macOS package of 0.1.0 on a real Mac and the Windows package on real Windows. The commands are in [releasing.md](docs/releasing.md).
3. Publish 0.1.0. Nothing is published: no tag and no release, so `install.sh`, `install.ps1` and `bsharp update` find nothing yet. The last complete rehearsal passed at 61e65a1; main has newer changes, so rehearse again with `eng/release.py`, then `eng/release.py --publish`, which has never run. Then change the line "No version has been published yet" in the README.
4. Close the distance to Blood. Last figures of whoever works on it, in ms: JSON 128 (Blood about 70), words 99 (about 65), trees 349 (313). An idea: skip drops of locals that are proved empty. Then measure the tables of `bench/README.md` again.
5. Add to `examples/rejected` a case of undeclared `needs` through an interface, of a borrow that leaves `provide`, and of the default value of a refined type. The compiler refuses all three now.
6. Publish the VS Code extension. It is not in the Marketplace.

## Known gaps

- `null!` is accepted for a function type (`audit/48`).
- `default!` of a generic `T` compiles and can give null. Native programs end with a message; WebAssembly does not notice.
- `x!` on an item lent by a query, as in `xs.Where(...)`, is refused with CS8602.
- `InterpolatedStringHandlerArgument` is not supported.
- A tuple `(view T, int)` does not convert to `(view T?, int)`.
- `yield` inside `provide` or `scope` is a listed gap.
- The help of BS1003 does not mention `Memory.Replace`.
- `bs_itab` searches in a line.
- A class whose primary constructor parameter is used by its methods stores it twice (reported at 17:56 UTC; not checked since).
- `needs` on a `test` does not parse, on purpose: tests use `provide`.
- The packages have no paid signature. The macOS one is signed ad hoc, so a browser download needs `xattr -dr com.apple.quarantine`, and Windows may warn.
- Not tried: Narrator, NVDA and VoiceOver; the settings for Neovim, Emacs and Helix. The scripts whose letter rules were never compared are listed at the end of [ui.md](docs/ui.md).

## Decisions

- **Roslyn is the front end, not a rewrite.** Source in `src/roslyn`, tag `Visual-Studio-2026-Version-18.9.3`. B# syntax becomes C# tokens before the parser, so few files of Roslyn changed; each change is marked `B#:`.
- **Our own middle, and C as the output.** MIR, then the checker, then C for Clang. No IL and no garbage collector. .NET libraries work through a separate bridge.
- **The official build of Roslyn is not used**, because it needs internal feeds. Our projects need only nuget.org.
- **The base library is written in B#**, in `lib/`, with C in `runtime/`. .NET 10 is the reference for behaviour; what differs on purpose is in `docs/numbers.md`, `docs/regex.md` and `docs/text.md`.
- **No central package registry.** Packages are Git repositories, and ask for permission to use native code or real services.
- **No outside libraries in user interfaces.** X11 and D-Bus are spoken directly and fonts are embedded.
- **TLS has no 0-RTT**, because that data can be replayed.
- **No GitHub Actions.** Tests and releases run from scripts on one Linux machine. `ci.yml` starts only by hand and has never completed.
- Everything in the repository is in English.

## Build and test

Ubuntu 24.04 on x64, with the .NET 10 SDK (10.0.116 used) and Clang 18.

```sh
sudo apt-get update && sudo apt-get install -y clang-18 dotnet-sdk-10.0 wasi-libc libclang-rt-18-dev libclang-rt-18-dev-wasm32 lld wabt gdb valgrind binaryen
eng/b.sh                      # half a minute; prints only errors
./bsharp run examples/ownership.bs
python3 eng/test.py corlib errors programs library guide testing cli wasm testing-wasm     # 5 minutes on 4 processors
python3 eng/test.py --require # everything; names what is missing
```

The complete list of packages for every suite is in `.github/workflows/ci.yml`. The arm64 package needs `qemu-user gcc-aarch64-linux-gnu libc6-dev-arm64-cross`, and releases need `pip install ziglang`. `ZIG="python3 -m ziglang"` names Zig when it is not in the `PATH`.

To compare with Blood: clone its repository, then `sh tools/install/install.sh --version 0.0.28 --root DIR`, and `bench/run.py --blood DIR/bin/blood --wasm --write` with nothing else running.

## Rules that save time

Compiler
- After merging main, run `eng/b.sh` again. An old `./bsharp` with a new `lib/` fails with "type without a C form: ?".
- Changed the checker or `lib/`? Run `./bsharp corlib` first. An ordinary program can hide an error of the library.
- Attack the checker with invalid programs under `run --sanitize`. That found bugs the suites missed. See [handoff/](handoff/README.md).
- Changed type layout, names of locals in C (`lN`) or `#line`? Run `eng/run-tools.sh`: the debugger depends on them.
- Look in `Diag.cs` before choosing a diagnostic code, and add a line to `docs/guide/diagnostics.md`, or the `guide` suite fails.
- The released compiler is compiled ahead of time: avoid reflection in it. Use `BSharp.Sha256`, never `SHA256`, which needs OpenSSL on Linux.
- New code in `lib/` cannot use `null!`.

Library
- `tests/lib` is one program: type names cannot repeat between its files.
- A new collection needs a case in `src/compiler/Tools/Debugger/Values.cs`. A new type without public fields needs a method in `Generators` (`Property.bs`).
- A new `bs_` function that reads something outside the program must be in `Affected.IsOutside`, or a test may wrongly be called unchanged.
- `docs/reference` is generated: `dotnet run --project src/reference` after changing public declarations. No suite checks it.
- After updating Mbed TLS, apply `runtime/vendor/mbedtls-ed25519.patch` again.

Tests
- Heavy work beside the suites makes `window` and `web` time out. While they run, work in another `git worktree`, because they read `lib/` and `runtime/` from the checkout.
- Scripts must pass `--all` to `bsharp test`, or only affected tests run.
- Details of a failure come before its `FAIL name` line; the VS Code extension relies on that order.
- Wine does not start with a Linux `TMPDIR`, nor with a very large environment. Give window tests a `WINEPREFIX` of their own.
- .NET bridge with `--sanitize`: `LD_PRELOAD=$(gcc -print-file-name=libstdc++.so.6) ASAN_OPTIONS=handle_segv=0:detect_leaks=0`. CoreCLR itself leaves memory at the end.
- The `postgres` suite starts a temporary server; it needs `postgresql` and `openssl`.

## Files kept with this handoff

[handoff/](handoff/README.md) has the small programs behind each request to the compiler, the attack programs and the measuring scripts.
