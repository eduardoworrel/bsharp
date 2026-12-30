# Collections and queries

`List`, `Dictionary`, `HashSet`, `SortedDictionary`, `SortedSet`, `Queue`, `Stack` and `PriorityQueue` own what they hold. Items go in by `move` and come out through `RemoveAt`, `Pop`, `Dequeue`, `Take` or `Drain`. All of them have a deep `Clone()`, and all except `PriorityQueue` print their contents and compare and hash by content.

```csharp
var ages = new Dictionary<string, int> { { "ann", 30 } };
ages["bob"] = 25;                      // adds or replaces; a new key is cloned
ages["bob"]++;                         // changes in place; the key must exist
int c = ages.Get("carl") is Some(var a) ? a : 0;
counts.GetOrAddClone(word, 0)++;
foreach (var (name, age) in ages) { … }
```

| Collection | Notes |
|---|---|
| `Dictionary<K, V>`, `HashSet<T>` | Keep insertion order while nothing is removed. Equality ignores order. Any type can be a key: contents for values, records and collections, identity for other classes unless they implement `IEquatable` and `IHashable`. |
| `SortedDictionary<K, V>`, `SortedSet<T>` | Walk in key order. `First`, `Last`, `AtLeast`, `Above`, `AtMost` and `Below` find the nearest entry; `From`, `Until`, `Range` and `Descending` walk a part. |
| `Queue<T>` | Ring buffer; also `EnqueueFirst` and `DequeueLast`. |
| `Stack<T>` | Walks from the newest item. |
| `PriorityQueue<T, P>` | Lowest priority value first; ties leave in arrival order. `Drain` gives the items in order. |

The order of a sorted collection is the key's own `IComparable`, or its parts for tuples and records. For another order, use a key type of yours that implements `IComparable`.

A missing key in `ages[name]`, a repeated key in `Add` and an index out of range end the program. Use `Get`, `TryAdd` or `Set` when that can happen.

A type with `@derive(Json)` can hold any of them except `PriorityQueue`. The dictionaries become objects and the others arrays; reading an object that repeats a key is an error.

## Queries

Every collection and array has the LINQ methods. They are lazy, and items are views, so nothing is copied:

```csharp
var names = people.Where(p => p.Age > 20)
                  .OrderBy(p => p.Age)
                  .Select(p => p.Name.Clone())
                  .ToList();
```

- A query borrows its source. Changing the collection while the query or its views are in use does not compile.
- `Select(p => p.Name)` needs an owned result: write `p.Name.Clone()`, or `(view string)p.Name` to keep a view.
- `First`, `Last`, `Single`, `Min`, `Max` and `ElementAt` return `Option<T>`; `Average` returns `double?`.
- Query syntax works too: `from p in people where p.Age > 30 select p.Age`. A query kept in a variable is moved into the method that reads it: `string.Join(",", move q)`.

`Seq<T>` is one walk, read once. Methods that return a sequence consume it, so a sequence kept in a variable is moved: `(move q).Take(3)`. Methods that produce a result (`ToList`, `Count`, `First`) read from it in place, and reading can continue afterwards.

| To get a sequence | |
|---|---|
| Views of a collection | `xs.Iter()`, `map.Keys()`, `map.Values()` |
| The items themselves | `(move xs).Drain()` |
| Computed values | `Enumerable.Range`, `Repeat`, `Empty`, `One`, `Unfold` |

A type of your own gets all the methods by implementing `IEnumerable<T>`, whose only required member is `Seq<T> Iter()`. A parameter `IEnumerable<int>` accepts any collection of `int`.

`Array.Sort(mut xs)` sorts an array in place, and `Array.Reverse`, `Fill` and `BinarySearch` complete it. `List<T>` has them as methods.

`Structural.Same`, `Hash`, `CompareTo` and `Clone` do for any type what the collections do for their items.
