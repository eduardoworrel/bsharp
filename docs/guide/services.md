# Services

A function says in its signature what it uses from the outside: files, the clock, the network, or anything you define. The caller decides what that is.

```csharp
service Greeter { string Greet(string name); }

layer Polite : Greeter { public mut string Greet(string name) => $"good morning, {name}"; }
layer Short(string word) : Greeter { public mut string Greet(string name) => $"{word} {name}"; }

static void Welcome(string name) needs Greeter => Console.WriteLine(Greeter.Greet(name));

provide (new Polite())
{
    Welcome("ann");
    provide (new Short("hi")) { Welcome("bob"); }   // the inner one wins
    Welcome("eve");
}
```

```output
good morning, ann
hi bob
good morning, eve
```

- `service` declares the operations, `layer` implements them.
- `needs` lists the services of a function, and `provide` gives them to a block.
- A function that calls `Welcome` needs `Greeter` too, or provides it. Forgetting does not compile:

```csharp
using System.IO;

static string Config() => File.ReadAllText("app.conf") ?? "";                     //! BS2001
static string Configured() needs FileSystem => File.ReadAllText("app.conf") ?? "";
```

The signature is therefore complete: a function without `needs` does not touch files, time, chance or the network. The compiler passes services as hidden parameters. There is no container, no registration and nothing to look up while the program runs.

## Services of the library

| Service | On the machine | In tests |
|---|---|---|
| `FileSystem` | `HostFileSystem` | `MemoryFileSystem` |
| `Clock` | `HostClock` | `ManualClock` |
| `Random` | `HostRandom` | `SeededRandom` |
| `Environment` | `HostEnvironment` | `MemoryEnvironment` |
| `Network` | `HostNetwork` | `MemoryNetwork` |
| `Processes` | `HostProcesses` | `ScriptedProcesses` |
| `Http` | `HttpClient` | `LoopbackHttp` |
| `Database` | `Sqlite.Open`, `Postgres.Open` | `Sqlite.Memory` |

## In a test

```csharp
using System.IO;

static int PageSize() needs FileSystem => int.Parse((File.ReadAllText("page_size.txt") ?? "").Trim()) ?? 25;

test "the page size comes from a file"
{
    provide (new MemoryFileSystem())
    {
        Assert.Equal(25, PageSize());
        File.WriteAllText("page_size.txt", "50\n")?;
        Assert.Equal(50, PageSize());
    }
}
```

A double of your own is just another layer. Provide a variable, not a new object, to look at it afterwards; [services.bs](../../examples/services.bs) does that.

## Services and tasks

A plain `service` belongs to one task at a time, so its methods may change it. A `shareable service` can be used by many tasks at once; its methods cannot be `mut`, and its state sits in a `Mutex<T>` or `Atomic<T>`. See [tasks](tasks.md).
