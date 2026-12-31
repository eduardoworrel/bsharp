# Handoff

State of B# on 2026-12-31, 03:46 UTC, for someone who has never seen it. Main was at `601c997`, which differs from the tested `2a6cdf4` only in documents. 0.1.0 is ready and, by choice of the owner, not published. The 0.1.0 package is pinned to `7e196ec`, so it does not have what came later: faster JSON, strings and hash tables, and five C# gaps closed (`InterpolatedStringHandlerArgument`, tuples from `(view T, int)` to `(view T?, int)`, `yield` inside `scope` and `provide`, the `Memory.Replace` hint of BS1003, and the linear search of interface tables). Work may have gone on, so compare with `git log origin/main` before trusting a line here.

B# is C# with what sets the [Blood](https://github.com/anomalyco/blood) language apart. The code comes from Roslyn, and programs become C, then native code or WebAssembly, without a garbage collector. Read in this order: [README](README.md), [differences from C#](docs/differences.md), [architecture](docs/architecture.md), [guide](docs/guide/README.md).

## State

Every item of the scope exists and has tests: the language, the compiler and runtime, the libraries, testing and verification, and the tools.

| Completion criterion | State |
|---|---|
| Every item exists and has tests | Yes, on Linux x64. Other systems: see below |
| An API with a database, concurrency and tests compiles to native code without a GC | Yes: `examples/shop_api.bs` |
| A web app in B# runs through WebAssembly | Yes: `examples/ui`, tested in Chromium |
| Invalid ownership, undeclared services and broken refinements do not compile | Yes. The audit has no open case at cf5b782: none of its 324 programs misuses memory or crashes the compiler |
| Memory tests show no leak and no use after free | Yes: suites `sanitize` and `sanitize-library` |
| Each benefit of Blood has an example | Yes: `examples/README.md` |
| Performance measured against C# and Blood | Yes: `bench/README.md`, measured at 5c215c2 |

What ran where:

| System | Evidence |
|---|---|
| Linux x64, WebAssembly | All 27 suites, with the installed package, at 7e196ec. On main 2a6cdf4, built from source: `corlib`, `programs`, `errors`, `library`, `guide`, `testing`, `wasm`, `testing-wasm`, `release` pass. The compiler's author also reports `sanitize`, `sanitize-library`, `release-library`, `tools`, `cli`, `dotnet`, `dotnet-library` and `web` passing for these changes. Not run since: `postgres`, `text`, `window`, `vscode`, `tty`, `testing-windows` and the full `windows` suite |
| Windows x64 | Only in Wine: the 6 suites and optimised programs pass at 7e196ec. Never on real Windows |
| Linux arm64 | Only in qemu: the 6 suites and optimised programs pass at 7e196ec. One suite needed a second run, because qemu itself had hung |
| macOS arm64 | Reported from a real Apple Silicon Mac on 2026-12-30, built from source at 566cda5 with .NET SDK 10.0.405: of 22 suites, 12 passed, 1 failed and 9 were skipped. The 0.1.0 package has **not** run on a Mac |

On that Mac:

- Passed: `corlib`, `programs`, `errors`, `guide`, `library`, `testing`, `postgres`, `cli`, `tools`, `tty`, `window-macos`, `dotnet-library`.
- Failed: `dotnet`, because .NET writes decimals in the language of the system and the test expected a point. The test is fixed since pull request 47, so 0.1.0 has the fix.
- Skipped: `wasm`, `testing-wasm`, `web` (no WASI libraries); `windows`, `windows-library`, `testing-windows`, `window-windows` (no Wine); `window`, `text` (Linux only).

## Work not in main

| Branch | What | Next step |
|---|---|---|
| `claude/project-thread-v5kjs5` (`0295ac6`) | The audit programs in `tests/audit`, with a runner and the results on cf5b782 | Decide whether it joins main |
| `claude/project-thread-bprvtq` (`006d122`) | `eng/compare-letters.py`, which looks for differences between B# and HarfBuzz in the letter rules. It starts from an older main; the full suite was not run with it | Bring the file to main if the letter rules change again |
| `claude/compiler-tools` (`8c7936d`) | Attack programs, benchmarks by phase and scratch tools of the compiler, in `eng/scratch/compiler` | Keep as a toolbox; not meant for main |

Every other `claude/` branch is in main, except the one with this file. On 2026-12-31 the authors of the compiler, tools, audit, interface, HTTP and guide work checked their machines and reported nothing useful left outside GitHub.

## What to do next

1. Publish 0.1.0, only when the owner asks for it. It is built and tested at 7e196ec, and its [notes](docs/releases/0.1.0.md) are written, but there is no tag or release, so `install.sh`, `install.ps1` and `bsharp update` find nothing. A person has to publish it, with `gh` signed in: GitHub does not let Claude's cloud sessions create releases. With the prepared `bsharp-0.1.0-release.tar`, this finds the file in the usual folders, checks it and publishes:

   ```sh
   p=$(find ~/Downloads ~/Desktop ~/Documents -maxdepth 3 -name 'bsharp-0.1.0-release*' 2>/dev/null | head -1)
   if [ -z "$p" ]; then echo "File not found: download it again"
   elif [ -d "$p" ]; then sh "$p/publish.sh"
   else tar -xf "$p" -C ~/Downloads && sh ~/Downloads/bsharp-0.1.0-release/publish.sh; fi
   ```

   Without that file, check out 7e196ec, run `eng/release.py` and create the release with the files of `out/release` and those notes. To release the current main instead, make it a new version and run every suite: several have not run since 7e196ec, as the table above says.
2. After publishing, install 0.1.0 from scratch with the commands of the README, and remove the README line that says no version is published.
3. Test what never ran: the macOS package on a Mac, the Windows package on real Windows, and the Linux arm64 package on real arm64. So far there are only Wine, qemu and one build from source on a Mac. The commands are in [releasing.md](docs/releasing.md).
4. Measure again on a quiet machine. Blood comes from a clone of its repository: `sh tools/install/install.sh --version 0.0.28 --root DIR`. The figures of `bench/README.md` put B# and Blood about level, in ms: words 71.6 and 73.2, JSON 94.4 and 87.7, trees 341 and 347. But the spreads were wide (51%, 62% and 33%).
5. Add to `examples/rejected` a case of undeclared `needs` through an interface, of a borrow that leaves `provide`, and of the default value of a refined type. The compiler refuses all three now.
6. Decide whether `tests/audit`, above, joins main, and publish the VS Code extension: it is not in the Marketplace.

## Known gaps

- By choice, not a gap: a generic method called through an interface or a base class cannot use `default!` of its own `T`, not even for numbers.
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
