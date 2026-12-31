# How B# differs from C#

B# keeps C#'s syntax, types, generics, classes, interfaces, records, patterns and overload rules. This page lists what changes.

## Ownership

Every value has one owner and is freed when the owner's scope ends. `string`, arrays and classes are not shared references.

```csharp
static int Count(List<string> xs) => xs.Count;           // borrows, read-only
static void Fill(mut List<string> xs) { xs.Add("a"); }   // borrows, exclusive
static void Keep(move List<string> xs) { }               // takes ownership

Fill(mut list);
Keep(move list);     // using `list` after this does not compile
```

- `var b = a;` borrows when `a` is a place. Write `move a` or `a.Clone()` to own.
- Returning a local moves it. A function that returns a borrow says `view T`.
- A property whose body gives what the object holds, `Name => _name`, lends it. One that computes, `Full => $"{First} {Last}"`, gives a new value. An abstract, virtual or interface property lends, unless it is marked `[Owned]`.
- A getter that changes the object is `mut get`.
- A method that changes `this` is marked `mut`; one that consumes it is marked `move`.
- `~T()` runs at a known point: the end of scope, in reverse order of declaration.
- A new value inside the condition of an `if`, `while`, `for`, `?:` or `switch` ends when the condition is decided, so `if (m.Lock().Value > 1) { … }` does not hold the lock in the body. It stays when a variable of the condition borrows from it, as in `if (m.TryLock() is Some(var guard))`.
- Numbers, `bool`, `char`, enums, views and structs made only of these are copied.

## Errors

There are no exceptions. A function declares its errors; the caller handles or propagates them.

```csharp
static int Port(string text) fails FormatError => int.Parse(text)?;
int p = Port("80") ?? 8080;
try { Use(Port(s)?); } catch (FormatError e) { … }
```

`catch` takes the errors of a class and of the classes derived from it, `when` can refuse one, and `throw;` sends it on as the type it was raised with, so the function lists that type in `fails`.

Ignoring a result that may be an error does not compile. Out-of-range indexes, overflow and division by zero end the program.

## Services

```csharp
service Clock { long Now(); }
layer SystemClock : Clock { … }
static void Log(string s) needs Clock { … Clock.Now() … }
provide (new SystemClock()) { Log("start"); }
```

Calling a function whose service is neither declared nor provided does not compile.

## Types

- `enum Shape { Circle(double R), Empty }` is a sum type; `switch` over it must be complete.
- `type Port = int where value > 0 && value < 65536;` checks constants at compile time and other values when converted.
- `char` is a full Unicode scalar and `string` is UTF-8: `Length` and indexes count bytes, `foreach` gives characters.
- Arithmetic is checked by default; use `unchecked` to wrap.
- A number of any type is `T` with `where T : unmanaged, INumber<T>`: it has `T.Zero`, `T.One`, `T.FromInt(2)`, arithmetic and comparisons.
- Dereferencing a `T?` that was not tested is an error.
- Null is checked in every part of a type, and each finding is an error: `List<string?>` is not a `List<string>`, an override cannot return a `T?` its base did not promise, and `fail` needs a value. A `view T` stands for a `view T?`, and the other way around once it was compared with null.
- An object whose type has no `?` is always there: `new C[3]`, `default` of a struct that holds a `C`, `null!` and a constructor that looks at a member before setting it do not compile. Neither does generic code that starts something with `default!` or `new T[n]`, when `T` is such an object. A generic method that is called through an interface or a base class cannot do it for its own `T` at all, because its callers do not see it. Text and arrays start empty. What was learned from `x != null` is forgotten when a `mut` method, a borrow or an inner function may have changed `x`.
- `x!` is checked while the program runs, and ends it with a message if nothing is there.
- An extension changes an object only if it says so: `this mut List<T> xs`, or `extension(mut List<T> xs)`. Without `mut`, the receiver is a read-only borrow, as in any other parameter.
- `new T()` with `where T : new()` calls the constructor of the type each caller chose, with no reflection.

## Collections and arrays

- `[a, ..xs]` builds arrays, lists, sets and what takes them. Items that have an owner are moved out of a list given with `..move xs` or `..xs.Clone()`; from a borrowed one that is an error (`BS1007`).
- Collections lend their items, so `List<string>` is an `IEnumerable<view string>`, not an `IEnumerable<string>`. `List<Cat>` and `Cat[]` also go where an `IEnumerable<view Animal>` is expected. Interfaces with `out T` and `in T` convert between classes and interfaces; `string` and arrays are not `object`s inside, so they do not. `Cat[]` is not an `Animal[]`.
- `array[1..3]` is a view of the array, not a copy: the array cannot change while it is used. `.Clone()` gives an array of its own. `text[1..3]` is a new text.
- `"..."u8` is a `view byte[]` over bytes that the program holds, not a `ReadOnlySpan<byte>`.
- `==` compares arrays, tuples and records by what they hold.
- `T[,]`, up to eight dimensions, keep their items in one block and are printed as nested lists.
- `new { X = 1, Name = "p" }` is a tuple with names: at most 7 members, no `ToString` with the names.
- The clauses of `from x in xs where … select …` call the methods of `Seq<T>`, so they run as the result is read. `xs.SelectMany(f)` and `xs.Join(ys, …)` called as methods take a `Seq`: write `ys.Iter()`.
- A `switch` with an arm for each name of a plain enum is complete; another number, made with a cast, ends the program. `Enum.GetValues<T>()`, `GetNames`, `Parse`, `IsDefined` and `HasFlag` exist, and a `[Flags]` value is written as `Read, Run`.

## Derived traits

`@derive(...)` before a type asks the compiler to write the obvious code for it. A member that cannot take part is an error at the member.

| Trait | Gives |
|---|---|
| `Eq`, `Ord`, `Hash` | `==`; `<` and the others, member by member and case by case; use as a key. Records and enums with payload have `Eq` and `Hash` already. |
| `Show`, `Clone` | `ToString()` with the contents; `Clone()`. |
| `Json` | `Json.Write(value)` and `Json.Parse<T>(text)`, with `[JsonName]`, `[JsonTag]` and `JsonOptions`. |
| `Args` | `Args.Parse<T>(program, words)`: flags, options, positions, commands and `--help` from the `///` texts. |

`Json` and `Args` are plain library code. A class marked `[ShapeTrait]` can be derived too: it reads `Shape.Of<T>()` and passes an `IShapeWriter` or
`IShapeReader` to `Shape.Write` or `Shape.Read`. `[Derives(typeof(Json))] T` on a type parameter makes callers bring a type that has the trait.

When a value is read, `T?` and `Option<T>` members, parameters with a default and members with an initializer may be absent. `[Skip]` leaves a member out.
Values are built by the constructor whose parameters match the members, and refinements are checked.

## Refinements

`type Port = int where value > 0 && value < 65536;` declares a type whose values meet a condition. A `Port` converts to `int` freely. The other way:

- An implicit conversion compiles only when the condition is proved (`BS4002`). The compiler follows whole numbers through constants, `+ - * / % & >>`, casts, `Math.Min`, `Max`, `Clamp` and `Abs`, loops and comparisons; the length of texts; and any call that also appears in the condition, such as `value.Contains("@")` or `IsDigit(value)`. A value that came out of a refined type obeys that type. A `mut` borrow, or a call that may change the variable, forgets what was known.
- A type whose condition zero does not meet has no default value (`BS4003`): `default(Port)`, `new Port[8]`, a struct made without it, or a constructor that leaves it unset do not compile, also through generics.
- A conversion written out, `(Port)x`, is checked while the program runs. One that can never succeed does not compile (`BS4001`).
- `Port.Check(x)` answers whether the value fits, and proves it where the answer is true.

## Programs and tests

File-level functions are visible everywhere. `static` ones never capture; others in a file with top-level statements are local functions. `test "name" { }` can appear at file level or inside a type.

## Not in B#

`dynamic`, reflection, finalizers that run at arbitrary times, `unsafe` outside the library, exceptions, `async`/`await` (see Tasks), `lock` (use `Mutex<T>`), `event` and `f + g` of two functions (keep a `List<Action<T>>`), `typeof` (use a type parameter, `nameof` or `@derive`). They give `BS9002`.

## Tasks

There is no `async`/`await`. A task is a function running at the same time, and it never outlives the block that started it, so it can borrow what that block owns.

```csharp
var a = fork Sum(xs, 0, 500);                 // Task<long>
var b = fork Sum(xs, 500, 1000);
long total = (move a).Join() + (move b).Join();

scope (8) { foreach (var u in urls) fork Fetch(u); }   // waits for all, at most 8 at once
var (user, posts) = all { LoadUser(id), LoadPosts(id) }?;   // first error cancels the other
var page = race { FromCache(u), FromNetwork(u) };           // first to finish cancels the other
var ok = any { Mirror(1), Mirror(2) }?;                     // first success
var r = Task.WithTimeout(TimeSpan.FromSeconds(2.0), () => Fetch(u))?;
```

- Two tasks cannot change the same variable: the borrow rules apply across tasks. Share with `Mutex<T>`, `Atomic<T>`, `Channel<T>` or `Shared<T>`.
- A `service` belongs to one task at a time. A `shareable service` has no `mut` methods and can be used by many.
- A `static` must be `readonly` and safe to share.
- Constructors and operators can say `needs`, after the parameters: `public Report(string title) needs Clock : base(title) { … }`. They cannot say `fails`: write a static function that returns the value.
- A `mut` method can move a value out of a field, or out of a `mut` parameter, when it puts another there before it ends (`BS1019`): `_items = Sorted(move _items);`.
- `p += 1` on a type with a condition follows the rule of `p = p + 1`: it compiles when the result is proved to meet the condition.
- Statics get their values in the order they are written, but one whose initializer reads another, itself or through the functions it calls, comes after it. In C# it would read zero. A static that needs its own value does not compile (`BS4004`).
- Cancelling is cooperative: waits (`Sleep`, `Receive`, `Send`, sockets) end early, and `Task.IsCancelled` tells the rest.
- WebAssembly has one thread: tasks take turns, and switch where they wait, start or touch an `Atomic` or a lock. A task that only computes keeps the turn. `Task.Yield()` gives it away.

`test` blocks run under a deterministic scheduler with virtual time. A `test` with parameters is a property test. See [testing.md](testing.md).

## Iterators

`yield return` and `yield break` work in functions, methods and local functions that return `Seq<T>`. Another return type is BS8001; code that needs `IEnumerable<T>` calls `Iter()` on what it has.

- Nothing runs until the first item is asked for, and the sequence is walked once.
- An item cannot borrow the iterator's own variables: they change when it goes on. What the iterator borrows from its caller stays protected while the sequence lives.
- An iterator may pass on what another sequence lends, itself included: `foreach (var x in Walk(node.Left)) yield return x;` in a `Seq<view T>` lends the caller's items, not the inner sequence's.
- A sequence dropped halfway frees everything that was alive inside, in the usual order.
- `yield return` may be inside `provide` and `scope`. Whoever walks the sequence is not inside them: they see their own services, and their own scopes. The tasks of the scope go on between items; a sequence dropped halfway cancels them and waits. `yield` does not go inside `defer` or `unsafe`.
