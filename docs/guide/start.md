# Start

You need the .NET 10 SDK and Clang. From a copy of the repository:

```sh
eng/b.sh                       # builds the compiler; prints only errors
./bsharp run hello.bs
```

The smallest program has no class and no `Main`:

```csharp
Console.WriteLine("hello");
```

```output
hello
```

`System`, `System.Collections.Generic` and `System.Text` need no `using`.

## A program with a test

Functions can stand on their own in a file, next to the types, the tests and the statements that run first.

```csharp
static string Plural(int count, string one, string many) => count == 1 ? $"1 {one}" : $"{count} {many}";

foreach (var n in new[] { 0, 1, 2 }) Console.WriteLine(Plural(n, "file", "files"));

test "one is not plural"
{
    Assert.Equal("1 file", Plural(1, "file", "files"));
    Assert.Equal("0 files", Plural(0, "file", "files"));
}
```

```output
0 files
1 file
2 files
```

```sh
./bsharp run plural.bs
./bsharp test plural.bs
```

## A project

`bsharp new hello` makes a folder with `bsharp.toml`, a program in `src/` and a test in `tests/`. Inside it, commands need no file names:

```sh
bsharp test
bsharp run
bsharp build --release
```

## Commands

| | |
|---|---|
| `new` | Creates a project. |
| `check` | Finds errors without producing a program. |
| `run`, `build` | Builds, and runs or keeps the program. See [targets and speed](building.md). |
| `test` | Runs the `test` blocks. See [tests](testing.md). |
| `lint` | Finds code that compiles but can be better; `--fix` corrects it. |
| `benchmark`, `profile` | Time functions, and show where a program spends time or memory. |
| `pkg` | Adds, updates and explains dependencies. |

`bsharp help COMMAND` lists the options. Files can also be named one by one, or by folder: `bsharp run hello.bs`, `bsharp test src tests`. Arguments for the program come after `--`.
