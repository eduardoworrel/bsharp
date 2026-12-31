# System.Collections.Generic

## Dictionary<K, V>

Hash table that keeps insertion order. Keys and values sit in two dense arrays; a separate index finds them.

```csharp
class Dictionary<K, V> : IEnumerable<(view K Key, view V Value)>, IEquatable<Dictionary<K, V>>, IHashable, ICloneable<Dictionary<K, V>>, IShaped<Dictionary<K, V>>
{
    Dictionary();
    Dictionary(int capacity);
    int Count { get; }
    bool IsEmpty { get; }
    bool ContainsKey(K key);
    bool ContainsValue(V value);
    /// Reading or changing in place needs an existing key: a missing one ends the program, so use `Get` when it may be absent.
    /// Assigning replaces the value or adds the key, cloning it; `Set` adds it by `move`.
    ref V this[K key] { get; set; }
    Option<view V> Get(K key);
    /// Adds a new key. A key that already exists ends the program; use `TryAdd` or `Set` when it may.
    mut void Add(move K key, move V value);
    /// Adds the pair and returns true, or changes nothing if the key exists.
    mut bool TryAdd(move K key, move V value);
    /// Adds the key or replaces its value.
    mut void Set(move K key, move V value);
    /// The value of a key, after adding it with `initial` if it was missing: `counts.GetOrAdd(word, 0)++`.
    mut ref V GetOrAdd(move K key, move V initial);
    /// As `GetOrAdd`, with a key that is only borrowed: it is cloned the first time it appears.
    mut ref V GetOrAddClone(K key, move V initial);
    mut bool Remove(K key);
    /// Removes a key and returns its value, with ownership.
    mut Option<V> Take(K key);
    /// Removes the pairs that pass the test.
    mut void RemoveAll(Func<K, V, bool> test);
    mut void Clear();
    /// Makes room for `capacity` pairs without further growth.
    mut void Reserve(int capacity);
    Seq<(view K Key, view V Value)> Iter();
    DictionaryEnumerator<K, V> GetEnumerator();
    Seq<view K> Keys();
    Seq<view V> Values();
    /// Empties the dictionary into a sequence that owns the pairs.
    move Seq<(K Key, V Value)> Drain();
    Dictionary<K, V> Clone();
    /// Same pairs, in any order.
    bool Equals(Dictionary<K, V> other);
    ulong Hash();
    string ToString();
}
```

## DictionaryEnumerator<K, V>

```csharp
struct DictionaryEnumerator<K, V>
{
    mut bool MoveNext();
    (view K Key, view V Value) Current { get; }
}
```

## Folder<A, T>

Folds an item into a running value; both are owned.

```csharp
delegate A Folder<A, T>(move A total, move T item);
```

## Grouping<K, T>

Items of one group.

```csharp
class Grouping<K, T> : IEnumerable<view T>, ICloneable<Grouping<K, T>>
{
    readonly K Key;
    readonly List<T> Items;
    Grouping(move K key, move List<T> items);
    Seq<view T> Iter();
    ListEnumerator<T> GetEnumerator();
    Grouping<K, T> Clone();
    string ToString();
}
```

## HashSet<T>

Unique items in insertion order.

```csharp
class HashSet<T> : IEnumerable<view T>, IEquatable<HashSet<T>>, IHashable, ICloneable<HashSet<T>>, IShaped<HashSet<T>>
{
    HashSet();
    HashSet(int capacity);
    int Count { get; }
    bool IsEmpty { get; }
    bool Contains(T item);
    /// True if the item was not there yet.
    mut bool Add(move T item);
    mut void AddRange(move Seq<T> items);
    mut bool Remove(T item);
    mut void RemoveAll(Func<T, bool> test);
    mut void Clear();
    mut void Reserve(int capacity);
    bool IsSubsetOf(HashSet<T> other);
    bool IsSupersetOf(HashSet<T> other);
    bool Overlaps(HashSet<T> other);
    Seq<view T> Iter();
    HashSetEnumerator<T> GetEnumerator();
    /// Empties the set into a sequence that owns the items.
    move Seq<T> Drain();
    HashSet<T> Clone();
    /// Same items, in any order.
    bool Equals(HashSet<T> other);
    ulong Hash();
    string ToString();
}
```

## HashSetEnumerator<T>

```csharp
struct HashSetEnumerator<T>
{
    mut bool MoveNext();
    view T Current { get; }
}
```

## IEnumerable<T>

Something that can be walked any number of times. `foreach` and every query method accept it.

```csharp
interface IEnumerable<out T> : System.Collections.IEnumerable
{
    /// Starts a new walk.
    Seq<T> Iter();
    SeqOwner<T> GetEnumerator();
}
```

## IEnumerator<T>

```csharp
interface IEnumerator<T> { }
```

## List<T>

```csharp
class List<T> : IEnumerable<view T>, IEquatable<List<T>>, IHashable, ICloneable<List<T>>, IComparable<List<T>>, IShaped<List<T>>
{
    List();
    List(int capacity);
    int Count { get; }
    int Capacity { get; }
    bool IsEmpty { get; }
    ref T this[int index] { get; }
    mut void Reserve(int capacity);
    mut void Add(move T item);
    mut void Insert(int index, move T item);
    /// Takes the item out and returns it, with ownership.
    mut T RemoveAt(int index);
    mut Option<T> Pop();
    /// Removes `count` items starting at a position.
    mut void RemoveRange(int index, int count);
    /// Removes the items that pass the test and says how many they were.
    mut int RemoveAll(Func<T, bool> test);
    /// Removes the first item equal to this one.
    mut bool Remove(T item);
    /// Adds every item of a sequence: `a.AddRange(b.Iter())` for views, `a.AddRange(b.Drain())` to move them.
    mut void AddRange(move Seq<T> items);
    int IndexOf(T item);
    int FindIndex(Func<T, bool> test);
    bool Contains(T item);
    /// Position of an item in a sorted list, or the complement (`~`) of where it would go.
    int BinarySearch(T item);
    mut void Clear();
    mut void Reverse();
    mut void Swap(int i, int j);
    /// Sorts by the natural order. The sort is stable.
    mut void Sort();
    /// Sorts by a function that returns a negative number when the first item comes before the second, and zero when either may. The sort is stable.
    mut void Sort(Func<T, T, int> compare);
    ListEnumerator<T> GetEnumerator();
    Seq<view T> Iter();
    /// Empties the list into a sequence that owns the items.
    move Seq<T> Drain();
    /// Moves the items to an array.
    move T[] ToArray();
    List<T> Clone();
    bool Equals(List<T> other);
    ulong Hash();
    /// Item by item; a list that is the start of another comes first.
    int CompareTo(List<T> other);
    string ToString();
}
```

## ListEnumerator<T>

```csharp
struct ListEnumerator<T>
{
    ListEnumerator(view List<T> list);
    mut bool MoveNext();
    ref T Current { get; }
}
```

## Mapper<T, R>

Transforms an item it owns. What it returns cannot borrow from an owned item.

```csharp
delegate R Mapper<T, R>(move T item);
```

## OrderedSeq<T>

A sorted sequence, which can take more criteria for ties.

```csharp
class OrderedSeq<T> : Seq<T>
{
    move OrderedSeq<T> ThenBy<K>(move Func<T, K> key);
    move OrderedSeq<T> ThenByDescending<K>(move Func<T, K> key);
}
```

## Pairing<A, B, R>

Makes one value of two.

```csharp
delegate R Pairing<A, B, R>(move A first, move B second);
```

## PriorityQueue<T, P>

Gives back the item with the lowest priority value first; equal priorities come out in the order they went in.

```csharp
class PriorityQueue<T, P> : ICloneable<PriorityQueue<T, P>>
{
    PriorityQueue();
    int Count { get; }
    bool IsEmpty { get; }
    mut void Enqueue(move T item, move P priority);
    mut void EnqueueRange(move Seq<(T Item, P Priority)> pairs);
    mut Option<T> Dequeue();
    /// Next item and its priority, with ownership of both.
    mut Option<(T Item, P Priority)> DequeueEntry();
    /// Removes every item the function accepts; the others keep their order.
    mut void RemoveAll(Func<T, P, bool> test);
    /// Next item and its priority, without removing it.
    Option<(view T Item, view P Priority)> Peek();
    mut void Clear();
    /// Every item and its priority, in no particular order. `Drain` gives them in order.
    Seq<(view T Item, view P Priority)> Iter();
    /// Empties the queue into a sequence that owns the items, in the order `Dequeue` gives.
    move Seq<T> Drain();
    PriorityQueue<T, P> Clone();
}
```

## Queue<T>

First in, first out. A ring buffer that also works from both ends.

```csharp
class Queue<T> : IEnumerable<view T>, IEquatable<Queue<T>>, IHashable, ICloneable<Queue<T>>, IShaped<Queue<T>>
{
    Queue();
    Queue(int capacity);
    int Count { get; }
    bool IsEmpty { get; }
    /// Item by position, counted from the front.
    ref T this[int index] { get; }
    mut void Reserve(int capacity);
    mut void Enqueue(move T item);
    /// Puts an item ahead of the others.
    mut void EnqueueFirst(move T item);
    mut Option<T> Dequeue();
    /// Takes the newest item.
    mut Option<T> DequeueLast();
    Option<view T> Peek();
    mut void Clear();
    Seq<view T> Iter();
    QueueEnumerator<T> GetEnumerator();
    Queue<T> Clone();
    bool Equals(Queue<T> other);
    ulong Hash();
    string ToString();
}
```

## QueueEnumerator<T>

```csharp
struct QueueEnumerator<T>
{
    mut bool MoveNext();
    ref T Current { get; }
}
```

## Seq<T>

One walk over items produced on demand. Methods that return a sequence consume this one, and
nothing runs until items are requested. Collections produce sequences of views, so no item is copied.

```csharp
abstract class Seq<T>
{
    mut bool MoveNext();
    /// The item `MoveNext` found.
    ref T Current { get; }
    /// Takes the next item out, with ownership.
    mut Option<T> Next();
    mut SeqEnumerator<T> GetEnumerator();
    move Seq<T> Where(move Func<T, bool> test);
    move Seq<R> Select<R>(move Mapper<T, R> map);
    move Seq<R> SelectMany<R>(move Mapper<T, Seq<R>> map);
    /// Each item with each of those it leads to: `from a in xs from b in a.Items.Iter() select ...`.
    move Seq<R> SelectMany<U, R>(move Mapper<T, Seq<U>> map, move Pairing<T, U, R> pair);
    move Seq<T> Take(int count);
    move Seq<T> Skip(int count);
    move Seq<T> TakeWhile(move Func<T, bool> test);
    move Seq<T> SkipWhile(move Func<T, bool> test);
    move Seq<T> Concat(move Seq<T> then);
    move Seq<T> Append(move T item);
    move Seq<T> Prepend(move T item);
    /// Pairs items until either side ends.
    move Seq<(T First, U Second)> Zip<U>(move Seq<U> other);
    /// Each item with its position.
    move Seq<(int Index, T Item)> Index();
    /// Lists of `size` items; the last one may be shorter.
    move Seq<List<T>> Chunk(int size);
    /// Drops repeated items, keeping the first. Owned items are cloned to be remembered.
    move Seq<T> Distinct();
    move Seq<T> DistinctBy<K>(move Mapper<T, K> key);
    move Seq<T> Union(move Seq<T> other);
    /// Distinct items that are also in `other`.
    move Seq<T> Intersect(move Seq<T> other);
    /// Distinct items that are not in `other`.
    move Seq<T> Except(move Seq<T> other);
    move Seq<T> Reverse();
    /// Sorts by the natural order. The sort is stable.
    move OrderedSeq<T> Order();
    move OrderedSeq<T> OrderDescending();
    move OrderedSeq<T> OrderBy<K>(move Func<T, K> key);
    move OrderedSeq<T> OrderByDescending<K>(move Func<T, K> key);
    /// Groups in order of first appearance.
    move Seq<Grouping<K, T>> GroupBy<K>(move Mapper<T, K> key);
    /// Every pair of items with the same key.
    move Seq<(T Left, U Right)> Join<U, K>(move Seq<U> right, move Mapper<T, K> leftKey, move Mapper<U, K> rightKey);
    move Seq<R> Join<U, K, R>(move Seq<U> right, move Mapper<T, K> leftKey, move Mapper<U, K> rightKey, move Pairing<T, U, R> pair);
    /// Each item with a list of all those that have its key, which may be empty.
    move Seq<R> GroupJoin<U, K, R>(move Seq<U> right, move Mapper<T, K> leftKey, move Mapper<U, K> rightKey, move Pairing<T, List<U>, R> pair);
    /// Groups of what a function makes of each item.
    move Seq<Grouping<K, V>> GroupBy<K, V>(move Mapper<T, K> key, move Mapper<T, V> value);
    /// How many items have each key.
    move Seq<(K Key, int Count)> CountBy<K>(move Mapper<T, K> key);
    /// All but the last items.
    move Seq<T> SkipLast(int count);
    /// Only the last items.
    move Seq<T> TakeLast(int count);
    /// The items, or one value when there are none.
    move Seq<T> DefaultIfEmpty(move T item);
    mut List<T> ToList();
    mut T[] ToArray();
    mut HashSet<T> ToHashSet();
    mut SortedSet<T> ToSortedSet();
    /// Repeated keys end the program, as in `Dictionary.Add`.
    mut Dictionary<K, V> ToDictionary<K, V>(Mapper<T, K> key, Mapper<T, V> value);
    /// Repeated keys end the program, as in `SortedDictionary.Add`.
    mut SortedDictionary<K, V> ToSortedDictionary<K, V>(Mapper<T, K> key, Mapper<T, V> value);
    mut int Count();
    mut int Count(Func<T, bool> test);
    mut bool Any(Func<T, bool> test);
    mut bool Any();
    mut bool All(Func<T, bool> test);
    mut bool Contains(T item);
    mut void ForEach(Action<T> action);
    mut Option<T> First();
    mut Option<T> First(Func<T, bool> test);
    mut Option<T> Last();
    mut Option<T> ElementAt(int index);
    /// The only item; None when there are none or several.
    mut Option<T> Single();
    /// Smallest item; the first one on a tie.
    mut Option<T> Min();
    mut Option<T> Max();
    mut Option<T> MinBy<K>(Func<T, K> key);
    mut Option<T> MaxBy<K>(Func<T, K> key);
    mut A Aggregate<A>(move A seed, Folder<A, T> step);
    mut N Sum<N>(Func<T, N> value) where N : struct, INumber<N>;
    /// None when there are no items.
    mut double? Average<N>(Func<T, N> value) where N : struct, INumber<N>;
    /// Text of every item with a separator between them.
    mut string Join(string separator);
    /// Same items in the same order.
    mut bool SequenceEqual(move Seq<T> other);
}
```

## SeqEnumerator<T>

`foreach` over a sequence that lives elsewhere.

```csharp
struct SeqEnumerator<T>
{
    mut bool MoveNext();
    ref T Current { get; }
}
```

## SeqOwner<T>

`foreach` over a sequence created for the loop.

```csharp
struct SeqOwner<T>
{
    SeqOwner(move Seq<T> seq);
    mut bool MoveNext();
    ref T Current { get; }
}
```

## SortedDictionary<K, V>

Keys in order. The order is the key's own (`IComparable<K>`, or its parts for tuples and records).
Entries sit in small sorted blocks, so walking is as fast as an array and a change moves few of them.

```csharp
class SortedDictionary<K, V> : IEnumerable<(view K Key, view V Value)>, IEquatable<SortedDictionary<K, V>>, IHashable, ICloneable<SortedDictionary<K, V>>, IShaped<SortedDictionary<K, V>>
{
    SortedDictionary();
    int Count { get; }
    bool IsEmpty { get; }
    bool ContainsKey(K key);
    /// Reading or changing in place needs an existing key: a missing one ends the program, so use `Get` when it may be absent.
    /// Assigning replaces the value or adds the key, cloning it; `Set` adds it by `move`.
    ref V this[K key] { get; set; }
    Option<view V> Get(K key);
    /// Entry with the lowest key.
    Option<(view K Key, view V Value)> First();
    /// Entry with the highest key.
    Option<(view K Key, view V Value)> Last();
    /// Lowest entry whose key is `key` or above.
    Option<(view K Key, view V Value)> AtLeast(K key);
    /// Lowest entry whose key is above `key`.
    Option<(view K Key, view V Value)> Above(K key);
    /// Highest entry whose key is `key` or below.
    Option<(view K Key, view V Value)> AtMost(K key);
    /// Highest entry whose key is below `key`.
    Option<(view K Key, view V Value)> Below(K key);
    /// Adds a new key. A key that already exists ends the program; use `TryAdd` or `Set` when it may.
    mut void Add(move K key, move V value);
    /// Adds the pair and returns true, or changes nothing if the key exists.
    mut bool TryAdd(move K key, move V value);
    /// Adds the key or replaces its value.
    mut void Set(move K key, move V value);
    /// The value of a key, after adding it with `initial` if it was missing: `counts.GetOrAdd(word, 0)++`.
    mut ref V GetOrAdd(move K key, move V initial);
    mut void AddRange(move Seq<(K Key, V Value)> pairs);
    mut bool Remove(K key);
    /// Removes a key and returns its value, with ownership.
    mut Option<V> Take(K key);
    /// Removes and returns the entry with the lowest key.
    mut Option<(K Key, V Value)> TakeFirst();
    /// Removes and returns the entry with the highest key.
    mut Option<(K Key, V Value)> TakeLast();
    /// Removes every entry the function accepts.
    mut void RemoveAll(Func<K, V, bool> test);
    mut void Clear();
    Seq<(view K Key, view V Value)> Iter();
    /// From the highest key to the lowest.
    Seq<(view K Key, view V Value)> Descending();
    /// Entries whose keys are `from` or above.
    Seq<(view K Key, view V Value)> From(K from);
    /// Entries whose keys are below `to`.
    Seq<(view K Key, view V Value)> Until(K to);
    /// Entries whose keys are `from` or above and below `to`.
    Seq<(view K Key, view V Value)> Range(K from, K to);
    SortedEnumerator<K, V> GetEnumerator();
    Seq<view K> Keys();
    Seq<view V> Values();
    /// Empties the dictionary into a sequence that owns the pairs, in order.
    move Seq<(K Key, V Value)> Drain();
    SortedDictionary<K, V> Clone();
    bool Equals(SortedDictionary<K, V> other);
    ulong Hash();
    string ToString();
}
```

## SortedEnumerator<K, V>

```csharp
struct SortedEnumerator<K, V>
{
    mut bool MoveNext();
    (view K Key, view V Value) Current { get; }
}
```

## SortedSet<T>

Unique items in their own order.

```csharp
class SortedSet<T> : IEnumerable<view T>, IEquatable<SortedSet<T>>, IHashable, ICloneable<SortedSet<T>>, IShaped<SortedSet<T>>
{
    SortedSet();
    int Count { get; }
    bool IsEmpty { get; }
    bool Contains(T item);
    Option<view T> First();
    Option<view T> Last();
    /// Lowest item that is `item` or above.
    Option<view T> AtLeast(T item);
    /// Lowest item above `item`.
    Option<view T> Above(T item);
    /// Highest item that is `item` or below.
    Option<view T> AtMost(T item);
    /// Highest item below `item`.
    Option<view T> Below(T item);
    /// True if the item was not there yet.
    mut bool Add(move T item);
    mut void AddRange(move Seq<T> items);
    mut bool Remove(T item);
    mut void RemoveAll(Func<T, bool> test);
    mut Option<T> TakeFirst();
    mut Option<T> TakeLast();
    mut void Clear();
    bool IsSubsetOf(SortedSet<T> other);
    bool IsSupersetOf(SortedSet<T> other);
    bool Overlaps(SortedSet<T> other);
    Seq<view T> Iter();
    Seq<view T> Descending();
    /// Items that are `from` or above.
    Seq<view T> From(T from);
    /// Items below `to`.
    Seq<view T> Until(T to);
    /// Items that are `from` or above and below `to`.
    Seq<view T> Range(T from, T to);
    SortedSetEnumerator<T> GetEnumerator();
    /// Empties the set into a sequence that owns the items, in order.
    move Seq<T> Drain();
    SortedSet<T> Clone();
    bool Equals(SortedSet<T> other);
    ulong Hash();
    string ToString();
}
```

## SortedSetEnumerator<T>

```csharp
struct SortedSetEnumerator<T>
{
    mut bool MoveNext();
    view T Current { get; }
}
```

## Stack<T>

Last in, first out. Walks from the newest item to the oldest.

```csharp
class Stack<T> : IEnumerable<view T>, IEquatable<Stack<T>>, IHashable, ICloneable<Stack<T>>, IShaped<Stack<T>>
{
    Stack();
    Stack(int capacity);
    int Count { get; }
    bool IsEmpty { get; }
    mut void Push(move T item);
    mut Option<T> Pop();
    Option<view T> Peek();
    mut void Clear();
    Seq<view T> Iter();
    StackEnumerator<T> GetEnumerator();
    Stack<T> Clone();
    bool Equals(Stack<T> other);
    ulong Hash();
    string ToString();
}
```

## StackEnumerator<T>

```csharp
struct StackEnumerator<T>
{
    mut bool MoveNext();
    ref T Current { get; }
}
```

## Step<S, T>

One step of `Enumerable.Unfold`: the next item and the state after it, or None to stop.

```csharp
delegate Option<(T, S)> Step<S, T>(move S state);
```
