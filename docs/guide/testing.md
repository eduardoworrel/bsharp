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

## Property tests

A test with parameters runs 100 times with values that the runner draws. It says what must be true of any input:

```csharp
using System.Testing;

type PageSize = int where value >= 1 && value <= 50;
static int PageCount(int count, PageSize size) => (count + size - 1) / size;

test "the pages have room for everything, and none is empty" (PageSize size, ushort count)
{
    int pages = PageCount(count, size);
    Assert.True(pages * size >= count);
    Assert.True((pages - 1) * size < count);
}
```

Refinements help here: a `PageSize` is always drawn between 1 and 50. When a case fails, the runner looks for the simplest one that fails in the same way. With `count / size`, which loses a last page that is not full, [this program](../../examples/failing/pages.bs) reports one item on pages of two:

```
  items = [0]
  size = 2
panic: expected [0], got []
  replay: bsharp test examples/failing/pages.bs -k "the pages together are the whole list" --replay bs1_BAEAAAE
```

[property_tests.bs](../../examples/property_tests.bs) has the correct program.

## Models

A model is a design small enough to visit completely: its states, and the events that lead from one to the next. A rule that no state breaks is proved for that design.

```csharp
using System.Testing;

enum Light { Red, Green }
record struct Crossing(Light North, Light East);
enum Event { North, East }

class Crossroads : Model<Crossing, Event>
{
    public override void Start(mut List<Crossing> states) { states.Add(new Crossing(Light.Red, Light.Red)); }
    public override void Actions(Crossing s, mut List<Event> events) { events.Add(Event.North); events.Add(Event.East); }
    public override Option<Crossing> Step(Crossing s, Event e)
    {
        if (e == Event.North) return s.North == Light.Green ? Option.Some(s with { North = Light.Red })
            : s.East == Light.Red ? Option.Some(s with { North = Light.Green }) : Option.None<Crossing>();
        return s.East == Light.Green ? Option.Some(s with { East = Light.Red })
            : s.North == Light.Red ? Option.Some(s with { East = Light.Green }) : Option.None<Crossing>();
    }
    public override string? Check(Crossing s) => s.North == Light.Green && s.East == Light.Green ? "both are green" : null;
}

test "never green both ways" { Assert.Equal(3, Model.Check(new Crossroads()).Count); }
```

[model_checking.bs](../../examples/model_checking.bs) proves that a payment over a network that loses messages is charged once, shows the steps to a double charge when the server forgets, and compares the server's real code with the design.

[Testing and verification](../testing.md) has the rest: drawing your own types, progress and fairness, concurrent objects, and every option.

## Memory

Debug builds and tests count what is allocated, and a program that ends with memory still in use says so. `--sanitize` adds the address and undefined behaviour sanitizers of Clang, and `--sanitize-threads` the one for data races.
