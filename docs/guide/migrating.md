# From C# to B#

`bsharp migrate` reads C#, writes B#, compiles what it wrote and says what is ready and what is not.

```sh
bsharp migrate Shop.csproj -o shop     # a project: src/, bsharp.toml and MIGRATION.md
bsharp migrate src -o shop             # a folder without a project, or several files
bsharp migrate Program.cs              # one file: the B# is printed, and the report goes to the standard error
bsharp migrate - < Program.cs          # the same, from text
bsharp migrate - --json < Program.cs   # the B# and the report as one JSON object
```

It needs the .NET 10 SDK, and the C# has to compile. For a project, MSBuild runs its build files, as `dotnet build` does.

The exit code is 0 when the result compiles and nothing is left to decide, 2 when something is, and 1 when the C# has errors.

## What it writes

This C#

```cs
class RefusedException(string message) : Exception(message);

class Account
{
    private readonly List<string> _history = new();
    public string Owner { get; }
    public decimal Balance { get; private set; }
    public Account(string owner) { Owner = owner; }
    public void Withdraw(decimal amount)
    {
        if (amount > Balance) throw new RefusedException("not enough");
        Balance -= amount;
        _history.Add($"-{amount}");
    }
}
```

becomes

```csharp
class RefusedException(move string message) : Exception(move message);

class Account
{
    private readonly List<string> _history = new();
    public string Owner { get; }
    public decimal Balance { get; private set; }
    public Account(move string owner) { Owner = move owner; }
    public mut void Withdraw(decimal amount) fails RefusedException
    {
        if (amount > Balance) fail new RefusedException("not enough");
        Balance -= amount;
        _history.Add($"-{amount}");
    }
}
```

| C# leaves it unsaid | B# says |
|---|---|
| A method changes its object, or an argument | `mut`, in the declaration and in the call |
| An object is kept by who receives it | `move` |
| An exception can leave a function | `fails E`, and `?` at each call |
| A string or another value that never changes gets a second owner | `.Clone()` |
| `TryGetValue(key, out var x)`, `First()`, `Pop()` | `Get(key) is Some(var x)`, and `.Expect()` where C# would throw |
| `async`, `await` | an ordinary call, which waits |
| `DateTime.UtcNow`, `Random.Shared` | `needs Clock`, `needs Random` |
| Unsigned arithmetic, hashes and casts that cut numbers off | `unchecked` |

What a program expects from .NET and B# leaves out, such as `ArgumentException` or the message of an exception that nobody catches, is written in `CSharp.bs`, or at the end of a single file. Only what is used is there.

## What it does not decide

Nothing changes its meaning in silence. There are two kinds of notes, in the code and in the report:

- `// TODO(migrate): …`: there is no sure translation. The C# stays there, and somebody has to write the B#. The report says what the usual ways are.
- `// CHECK(migrate): …`: it was converted, and it may behave in another way. For example, `s.Length` counts bytes, so it is the same number only when the text is ASCII.

A copy is written only of values that nobody can tell from the original, because they never change. For other objects with two owners, the choice is yours: move it, lend it, keep an identifier, or share it with `Shared<T>`. These always need somebody:

- objects that point to each other, such as a child with its parent
- static fields that change, `lock`, `volatile`
- events, `dynamic`, reflection, attributes that a library reads
- tasks that start in one place and are waited for in another
- `==` between lists or arrays, which compares the objects in C# and the items in B#

Whole numbers that do not fit end a B# program, where C# goes on with a wrong number. The report says how many operations could do that, and does not mark each one.

Members of .NET are compared with those of B# one by one, in a list. A member with the same name that is not in the list has a `CHECK`.
