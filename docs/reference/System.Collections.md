# System.Collections

## IEnumerable

Marks types that `foreach` and collection expressions accept. Walk them through `IEnumerable<T>`.

```csharp
interface IEnumerable
{
    IEnumerator GetEnumerator();
}
```

## IEnumerator

```csharp
interface IEnumerator
{
    bool MoveNext();
    object Current { get; }
}
```
