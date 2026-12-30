# System.Threading

## Atomic<T>

Number, bool or enum changed without a lock.

```csharp
class Atomic<T> where T : unmanaged
{
    Atomic(T value);
    T Load();
    void Store(T value);
    /// Stores and returns the previous value.
    T Exchange(T value);
    /// Stores `value` if the current one is `expected`; returns whether it did.
    bool CompareExchange(T expected, T value);
    /// Adds (wrapping) and returns the previous value.
    T Add(T value);
}
```

## Channel<T>

First-in, first-out queue between tasks. With a capacity, `Send` waits for room.

```csharp
class Channel<T>
{
    /// `capacity` 0 has no limit.
    Channel(int capacity = 0);
    /// Waits for room. Fails when the channel is closed or the task cancelled.
    void Send(move T item) fails ChannelClosed;
    /// Gives the item back when there is no room or the channel is closed.
    Option<T> TrySend(move T item);
    /// Waits for an item. None when the channel is closed and empty, or the task cancelled.
    Option<T> Receive();
    /// Same, with a time limit.
    Option<T> Receive(TimeSpan limit);
    Option<T> TryReceive();
    /// No more items go in; those inside can still be received.
    void Close();
    bool IsClosed { get; }
    int Count { get; }
}
```

## ChannelClosed

The channel was closed.

```csharp
class ChannelClosed
{
    string ToString();
}
```

## Latch

Opens when it has been signalled `count` times, and stays open.

```csharp
class Latch
{
    Latch(int count);
    void Signal();
    /// False if the task is cancelled first.
    bool Wait();
    bool Wait(TimeSpan limit);
}
```

## MutAction<T>

```csharp
delegate void MutAction<T>(mut T value);
```

## MutFunc<T, R>

```csharp
delegate R MutFunc<T, R>(mut T value);
```

## Mutex<T>

A value that one task at a time may use.

```csharp
class Mutex<T>
{
    Mutex(move T value);
    /// Locks until the guard goes out of scope: `var g = m.Lock(); g.Value.Add(1);`.
    MutexGuard<T> Lock();
    Option<MutexGuard<T>> TryLock();
    R With<[Owned] R>(MutFunc<T, R> body);
    void With(MutAction<T> body);
    move T IntoInner();
}
```

## MutexGuard<T>

```csharp
class MutexGuard<T>
{
    ref T Value { get; }
}
```

## Semaphore

Permits: `Acquire` waits while there are none.

```csharp
class Semaphore
{
    Semaphore(int permits);
    /// False if the task is cancelled first.
    bool Acquire();
    bool Acquire(TimeSpan limit);
    void Release(int permits = 1);
}
```

## Shared<T>

One value with several owners, freed by the last. Read-only: put a `Mutex` or `Atomic` inside to change it.

```csharp
class Shared<T>
{
    Shared(move T value);
    view T Value { get; }
    /// Another owner of the same value.
    Shared<T> Share();
}
```
