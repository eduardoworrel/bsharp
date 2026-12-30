# System.Threading.Tasks

## CancelSource

Cancels work from outside its scope: another task, a signal, a button.

```csharp
class CancelSource
{
    void Cancel();
    bool IsCancelled { get; }
    /// Runs `body` here; cancelling the source cancels it and the tasks it forks.
    T Run<T>(Func<T> body);
}
```

## ConcurrentAttribute

Parameter: a function called by several tasks at once. It cannot change what it captures.

```csharp
class ConcurrentAttribute : Attribute { }
```

## HoldsBorrowsAttribute

Type: keeps borrows its type does not show, and uses them when it is freed.

```csharp
class HoldsBorrowsAttribute : Attribute { }
```

## Parallel

Work on every processor. The function runs on several tasks at once, so it cannot change what it captures.

```csharp
static class Parallel
{
    /// Tasks that can really run at the same time.
    static int Width { get; }
    /// Calls `body` for start..end, in blocks taken by whoever is free.
    static void For(int start, int end, [Concurrent] Action<int> body);
    static void ForEach<T>(List<T> items, [Concurrent] Action<T> body);
    static void ForEach<T>(T[] items, [Concurrent] Action<T> body);
    /// Changes every element in place; each one belongs to a single call.
    static void Update<T>(mut List<T> items, [Concurrent] MutAction<T> body);
    /// The results, in the order of the items.
    static List<R> Map<T, R>(List<T> items, [Concurrent] Func<T, R> body);
    static List<R> Map<T, R>(T[] items, [Concurrent] Func<T, R> body);
}
```

## ShareableAttribute

Type: every value may be used by several tasks at once.

```csharp
class ShareableAttribute : Attribute { }
```

## Task

What `fork`, `all`, `race` and `any` become.

```csharp
static class Task
{
    static Task<T> Fork<T>([Task] move Func<T> body);
    static Task<Unit> Fork([Task] move Action body);
    /// Maximum number of statement forks running at once in the current `scope`.
    static void Limit(int tasks);
    /// The current task was asked to stop.
    static bool IsCancelled { get; }
    /// Waits; returns false at once if the task is cancelled. Virtual time in tests.
    static bool Sleep(TimeSpan time);
    static bool Sleep(int milliseconds);
    /// Lets another task run (only matters to the deterministic scheduler).
    static void Yield();
    /// Monotonic clock, for measuring. Virtual in tests.
    static TimeSpan Elapsed { get; }
    /// Runs `body` in its own task. If the time runs out, cancels it, waits for it to stop and fails.
    static T WithTimeout<T>(TimeSpan limit, [Task] move Func<T> body) fails TimeoutError;
    static T WithTimeout<T, E>(TimeSpan limit, [Task] move Func<Result<T, E>> body) fails E, TimeoutError;
    /// `all { … }`: runs them together and waits for all.
    static (T1, T2) All<T1, T2>([Task] move Func<T1> f1, [Task] move Func<T2> f2);
    /// The first error cancels the others.
    static (T1, T2) All<T1, T2, E>([Task] move Func<Result<T1, E>> f1, [Task] move Func<Result<T2, E>> f2) fails E;
    /// `race { … }`: the first to finish gives the value and cancels the others.
    static T Race<T>([Task] move Func<T> f1, [Task] move Func<T> f2);
    /// `any { … }`: the first success cancels the others; if all fail, the first error in order.
    static T Any<T, E>([Task] move Func<Result<T, E>> f1, [Task] move Func<Result<T, E>> f2) fails E;
    /// `all { … }`: runs them together and waits for all.
    static (T1, T2, T3) All<T1, T2, T3>([Task] move Func<T1> f1, [Task] move Func<T2> f2, [Task] move Func<T3> f3);
    /// The first error cancels the others.
    static (T1, T2, T3) All<T1, T2, T3, E>([Task] move Func<Result<T1, E>> f1, [Task] move Func<Result<T2, E>> f2, [Task] move Func<Result<T3, E>> f3) fails E;
    /// `race { … }`: the first to finish gives the value and cancels the others.
    static T Race<T>([Task] move Func<T> f1, [Task] move Func<T> f2, [Task] move Func<T> f3);
    /// `any { … }`: the first success cancels the others; if all fail, the first error in order.
    static T Any<T, E>([Task] move Func<Result<T, E>> f1, [Task] move Func<Result<T, E>> f2, [Task] move Func<Result<T, E>> f3) fails E;
    /// `all { … }`: runs them together and waits for all.
    static (T1, T2, T3, T4) All<T1, T2, T3, T4>([Task] move Func<T1> f1, [Task] move Func<T2> f2, [Task] move Func<T3> f3, [Task] move Func<T4> f4);
    /// The first error cancels the others.
    static (T1, T2, T3, T4) All<T1, T2, T3, T4, E>([Task] move Func<Result<T1, E>> f1, [Task] move Func<Result<T2, E>> f2, [Task] move Func<Result<T3, E>> f3, [Task] move Func<Result<T4, E>> f4) fails E;
    /// `race { … }`: the first to finish gives the value and cancels the others.
    static T Race<T>([Task] move Func<T> f1, [Task] move Func<T> f2, [Task] move Func<T> f3, [Task] move Func<T> f4);
    /// `any { … }`: the first success cancels the others; if all fail, the first error in order.
    static T Any<T, E>([Task] move Func<Result<T, E>> f1, [Task] move Func<Result<T, E>> f2, [Task] move Func<Result<T, E>> f3, [Task] move Func<Result<T, E>> f4) fails E;
}
```

## Task<T>

A running task, made by `fork work()`. Its value is taken with `Join`. A task never outlives the variable that
holds it: when that goes out of scope, it waits. So a task can borrow what its creator owns.

```csharp
class Task<T>
{
    bool IsFinished { get; }
    /// Asks the task to stop: its waits end early and `Task.IsCancelled` becomes true. It still has to be joined.
    void Cancel();
    /// Waits for the task and takes its value.
    move T Join();
}
```

## TaskAttribute

Parameter: a function run once by another task. It may borrow, because the task ends before its borrows do.

```csharp
class TaskAttribute : Attribute { }
```

## TaskScope

Node of the cancellation tree behind `scope { }`, `all`, `race` and `any`.

```csharp
class TaskScope
{
    TaskScope();
    mut void Cancel();
    mut void Spawn([Task] move Action body);
    mut void Spawn<T>([Task] move Func<T> body);
}
```

## TimeoutError

Error of `Task.WithTimeout`.

```csharp
class TimeoutError
{
    string ToString();
}
```
