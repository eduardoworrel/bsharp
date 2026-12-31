# Packages

A folder with a `bsharp.toml` is a package. `bsharp new NAME` makes one.

```
app/
  bsharp.toml
  bsharp.lock      the exact dependencies; commit it
  src/             the program or the library
  tests/           files with `test` blocks; they see what is `internal` in src
  benchmarks/      files with `[Benchmark]` functions
```

A package whose files have top-level statements is a program. The others are libraries. What is `internal` stays inside its package.

```toml
[package]
name = "app"
version = "0.1.0"
toolchain = "0.1.0"        # the version of B# that builds it; see "Versions of B#"

[dependencies]
geo = "github:ana/geo@1.2.0"
shapes = { path = "../shapes" }
```

## Dependencies

Packages come from Git repositories. There is no central registry.

```sh
bsharp pkg add github:ana/geo              # the newest version, from the tags of the repository
bsharp pkg add github:ana/tools/csv@2.1.0  # a package in a folder of a repository
bsharp pkg add ../shapes                   # a folder
bsharp pkg add https://git.example.com/geo@1.0.0
bsharp pkg update                          # newest compatible versions
bsharp pkg why text                        # who brings `text` in
bsharp pkg search geometry                 # repositories on GitHub with the topic `bsharp-package`
```

A version is a tag `v1.2.0` or `1.2.0`. When two packages ask for different versions of a third, the program gets the smallest one that satisfies both, so a new release changes nothing until someone asks for it. Versions 1.4 and 2.0, or 0.3 and 0.4, are not compatible, and asking for both is an error that names who asks.

`bsharp.lock` keeps the commit and a checksum of every file set. A download with other contents is refused. `--locked` fails instead of changing the lock file, which is what a build server wants, and `--offline` uses only what is already on the machine.

`[test-dependencies]` are for `tests/` and `benchmarks/`, and do not reach who uses the package.

## What a dependency may do

A downloaded package cannot use native code or raw memory, and it reaches the outside only through [services](services.md). Code that asks for a service, with `needs FileSystem`, gets the one that the program provides. Code that opens the real one by itself needs permission:

```
error BS8501: package `geo` uses `HostFileSystem`, which needs the service `FileSystem`, and the project does not grant it
```

The permission is given in the program's `bsharp.toml`, and only there:

```toml
[dependencies]
geo = { git = "https://github.com/ana/geo", version = "1.2.0", services = ["FileSystem"] }

[grants]
text = ["Clock"]           # for a package that another one brings in
```

A package that uses [.NET libraries](../dotnet.md) asks for the service `DotnetRuntime` in the same way.

## Workspaces

A workspace is a folder of packages that share one lock file and one toolchain.

```toml
[workspace]
members = ["packages/*"]
toolchain = "0.1.0"
```

Commands run on every member, or on the one of the current folder. `-p NAME` chooses one.

## Lint

`bsharp lint` finds code that compiles but can be better, and `bsharp lint --fix` corrects what needs no decision. `bsharp lint --list` shows the rules. A project chooses their level, and a comment accepts one case:

```toml
[lint]
naming = "off"             # "off", "warn" or "error"
```

```
// lint: allow unused-parameter
```

## Versions of B#

```sh
bsharp update                    # installs the newest version and makes it the default
bsharp update --check            # exits with 1 when there is a newer one
bsharp toolchain list
bsharp toolchain use 0.2.0       # writes it into bsharp.toml
```

Inside a project, `bsharp` runs the version in `toolchain`, and downloads it the first time, so everyone builds with the same one. `BSHARP_TOOLCHAIN=0.2.0 bsharp test` tries another once.

To move a project to a new version, with the changes that its code needs:

```sh
bsharp rewrite --to 0.2.0            # shows them
bsharp rewrite --to 0.2.0 --apply    # writes them; everything must be committed first
bsharp check
```

## Rewriting code

`bsharp rewrite` also applies your own rules. They work on the program, not on its text: a rename follows the meaning of a name, and a pattern ignores spaces and comments.

```toml
[[rename]]
from = "Store.Orders.Find"
to = "TryFind"

[[replace]]
pattern = "$s.Substring(0, $n)"
with = "$s[..$n]"
where = { s = "string" }

[[note]]
pattern = "Legacy.Import($..args)"
text = "ask the data team before touching this"
```

```sh
bsharp rewrite rules.toml            # --apply writes
bsharp rewrite --pass from-csharp    # turns C# into B# where there is a direct form, and lists the rest
```

To convert a whole C# program, use [`bsharp migrate`](migrating.md): the pass above only changes words, and `migrate` works out who owns what.

`$x` is any expression, the same one wherever it is repeated. `$..args` is any number of arguments.
