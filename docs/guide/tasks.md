# Tasks

There is no `async` and no `await`. Any function can wait, and `fork` runs a call at the same time as the rest. A task never outlives the block that started it, so it can borrow what that block owns and nothing keeps running unnoticed.

```csharp
static long Sum(int[] xs, int from, int to)
{
    long sum = 0;
    for (int i = from; i < to; i++) sum += xs[i];
    return sum;
}

var xs = new int[1000];
for (int i = 0; i < xs.Length; i++) xs[i] = i;

var left = fork Sum(xs, 0, 500);
var right = fork Sum(xs, 500, 1000);
Console.WriteLine((move left).Join() + (move right).Join());
```

```output
499500
```

## Scopes

`scope` waits for every task started in it. A number limits how many run at once. Leaving the scope early, by an error or `return`, cancels the ones still running and waits for them.

```csharp
using System.Threading;
using System.Threading.Tasks;

var done = new Atomic<int>(0);
scope (4)
{
    for (int i = 0; i < 20; i++) fork { Task.Sleep(1); done.Add(1); };
}
Console.WriteLine(done.Load());
```

```output
20
```

## Several at once

| | |
|---|---|
| `all { a, b }` | Every result, as a tuple. The first error cancels the others. |
| `race { a, b }` | The first to finish. The others are cancelled. |
| `any { a, b }` | The first to succeed. |
| `Task.WithTimeout(time, () => a)` | The result, or `TimeoutError`. |
| `Parallel.Map`, `ForEach`, `For`, `Update` | One function over many items, on every processor. |

```csharp
using System.Threading.Tasks;

static string Ask(string host, int milliseconds) { Task.Sleep(milliseconds); return host.Clone(); }

var (user, posts) = all { Ask("users", 5), Ask("posts", 5) };
Console.WriteLine($"{user} and {posts}");
Console.WriteLine(race { Ask("far", 5000), Ask("near", 5) });
Console.WriteLine(Task.WithTimeout(TimeSpan.FromMilliseconds(20), () => Ask("slow", 5000)) ?? "too late");
```

```output
users and posts
near
too late
```

## Cancelling

Cancelling is a request. Waits end early: `Task.Sleep` returns `false`, a channel stops giving items, a socket fails with an error. A long calculation asks `Task.IsCancelled` from time to time. Destructors and `defer` run as always.

## Sharing

The borrow rules hold between tasks, so two tasks cannot change the same variable:

```csharp
static void Two()
{
    int total = 0;
    scope
    {
        fork { total += 1; };
        fork { total += 2; };      //! BS1004
    }
}
```

To share something that changes, use a type made for it:

| | |
|---|---|
| `Atomic<T>` | A number, `bool` or enum. |
| `Mutex<T>` | Any value, for one task at a time. |
| `Channel<T>` | A queue that hands items from task to task. |
| `Shared<T>` | One value with several owners. |
| `Semaphore`, `Latch`, `CancelSource` | Permits, waiting for a count, stopping work from outside. |

The value inside a `Mutex<T>` is only reachable while it is locked, so it is not possible to forget the lock. `IntoInner` ends the mutex and gives the value back.

```csharp
using System.Threading;

var work = new Channel<int>(capacity: 8);
var sums = new Mutex<List<int>>(new List<int>());
scope
{
    fork { for (int i = 1; i <= 100; i++) _ = work.Send(i); work.Close(); };
    for (int w = 0; w < 3; w++) fork
    {
        int sum = 0;
        while (work.Receive() is Some(var n)) sum += n;
        sums.With((mut s) => s.Add(sum));
    };
}
Console.WriteLine((move sums).IntoInner().Sum());
```

```output
5050
```

A service that several tasks use has to be a `shareable service`. A `static` field must be `readonly` and safe to share.

## Tests

In `test` blocks time is virtual and the order of the tasks can be repeated: see [tests](testing.md).
