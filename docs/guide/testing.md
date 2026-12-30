# Tests

A `test` block can stand anywhere in a file, next to the code it checks. Ordinary builds leave it out.

```csharp
static int Twice(int n) => n * 2;

test "twice"
{
    Assert.Equal(6, Twice(3));
    Assert.True(Twice(-1) < 0);
}
```

```sh
bsharp test src                    # every test in the folder
bsharp test src -k twice           # those with "twice" in the name
```

Every test runs in its own process, so a crash ends only that test. A test may use `?`: an error that reaches the end fails it.

## Doubles

Whatever a function gets from the outside is in its `needs`, so a test can provide something else: files in memory, a clock that moves when told, scripted processes, an HTTP server without a socket. [Services](services.md) lists them.

## Tasks in tests

Time is virtual. A sleep of three hours takes none, and time limits behave exactly:

```csharp
using System.Threading.Tasks;

test "gives up after a minute"
{
    var start = Task.Elapsed;
    var r = Task.WithTimeout(TimeSpan.FromMinutes(1.0), () => { Task.Sleep(TimeSpan.FromHours(3.0)); return 1; });
    Assert.True(r.IsError);
    Assert.Equal(TimeSpan.FromMinutes(1.0), Task.Elapsed - start);
}
```

One task runs at a time, and the next one is chosen by a number. The same number gives the same order, so a failure can be repeated.

| | |
|---|---|
| `bsharp test x.bs --seeds 100` | Tries 100 orders. A failure says which one it was. |
| `bsharp test x.bs --seed 17` | Repeats one order. |
| `bsharp test x.bs --explore 2` | Visits every order with up to two interruptions. |
| `bsharp test x.bs --threads` | Uses real threads and real time. |

This one passes in the usual order and fails in others, because another task can run between the read and the write:

<!-- part -->
```csharp
test "adds twice"
{
    var n = new Atomic<int>(0);
    scope { for (int i = 0; i < 2; i++) fork { n.Store(n.Load() + 1); }; }
    Assert.Equal(2, n.Load());
}
```

## Only what a change affects

`bsharp test --affected` leaves out the tests that already passed and that no change since can reach. It follows the code each test runs, through functions, types and values, so a change to one function repeats the tests that use it and no others. A test that failed runs until it passes. Files and other things outside the program are not followed: a test that reads them needs the plain command when they change.

## Memory

Debug builds and tests count what is allocated, and a program that ends with memory still in use says so. `--sanitize` adds the address and undefined behaviour sanitizers of Clang, and `--sanitize-threads` the one for data races.
