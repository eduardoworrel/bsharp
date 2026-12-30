# Collections and queries

`List`, `Dictionary`, `HashSet`, `Queue`, `Stack` and `PriorityQueue` own what they hold. Items go in by `move` and come out through `RemoveAt`, `Pop`, `Dequeue`, `Take` or `Drain`. All of them except `PriorityQueue` print their contents, compare and hash by content, and have a deep `Clone()`.

```csharp
var ages = new Dictionary<string, int> { { "ann", 30 } };
ages["bob"] = 25;                      // adds or replaces; a new key is cloned
ages["bob"]++;                         // changes in place; the key must exist
int c = ages.Get("carl") is Some(var a) ? a : 0;
counts.GetOrAdd(word.Clone(), 0)++;
foreach (var (name, age) in ages) { … }
```

| Collection | Notes |
|---|---|
| `Dictionary<K, V>`, `HashSet<T>` | Keep insertion order while nothing is removed. Equality ignores order. Any type can be a key: contents for values, records and collections, identity for other classes unless they implement `IEquatable` and `IHashable`. |
| `Queue<T>` | Ring buffer; also `EnqueueFirst` and `DequeueLast`. |
| `Stack<T>` | Walks from the newest item. |
| `PriorityQueue<T, P>` | Lowest priority value first; ties leave in arrival order. |

A missing key in `ages[name]`, a repeated key in `Add` and an index out of range end the program. Use `Get`, `TryAdd` or `Set` when that can happen.

A type with `@derive(Json)` can hold any of them except `PriorityQueue`. A `Dictionary` becomes an object and the others an array; reading an object that repeats a key is an error.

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
- There is no query syntax (`from x in xs`).

`Seq<T>` is one walk, read once. Methods that return a sequence consume it, so a sequence kept in a variable is moved: `(move q).Take(3)`. Methods that produce a result (`ToList`, `Count`, `First`) read from it in place, and reading can continue afterwards.

| To get a sequence | |
|---|---|
| Views of a collection | `xs.Iter()`, `map.Keys()`, `map.Values()` |
| The items themselves | `(move xs).Drain()` |
| Computed values | `Enumerable.Range`, `Repeat`, `Empty`, `One`, `Unfold` |

A type of your own gets all the methods by implementing `IEnumerable<T>`, whose only required member is `Seq<T> Iter()`. A parameter `IEnumerable<view int>` accepts any collection of `int`.

`Structural.Same`, `Hash`, `CompareTo` and `Clone` do for any type what the collections do for their items.
