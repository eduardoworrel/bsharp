# Ownership

Every value has one owner: a variable, a field, an element of a collection. When the owner goes away, the value is freed, at a point you can see in the code. There is no garbage collector and no reference counting, and the compiler rejects programs that would use a value after it is freed.

You write no lifetimes. Three words say what a function does with a parameter:

```csharp
static int Count(List<string> xs) => xs.Count;                  // borrows: may read
static void Fill(mut List<string> xs) { xs.Add("a"); }          // borrows alone: may change
static int Consume(move List<string> xs) => xs.Count;           // owns: frees it at the end

var list = new List<string>();
Fill(mut list);
Console.WriteLine(Count(list));
Console.WriteLine(Consume(move list));
```

```output
1
1
```

`mut` and `move` appear in the call too, so a reader sees what happens to `list` without opening `Fill`.

## Moving

After `move`, the variable is empty until you give it a new value.

```csharp
static void Send(move string text) { }

static void Twice()
{
    string text = "a" + 1;
    Send(move text);
    Send(move text);   //! BS1001
}

static void Again()
{
    string text = "a" + 1;
    Send(move text);
    text = "b";
    Send(move text);
}
```

- Returning a local variable moves it: `return list;`.
- Numbers, `bool`, `char`, enums without payload, views, and structs made only of these are copied, so they never need `move`.
- `.Clone()` makes an independent copy. It is always written out: B# never copies memory behind your back.

## Borrowing

`var b = a;` borrows when `a` is a variable, field or element. Many readers can borrow at the same time; a change needs that nobody else is looking.

```csharp
static void Rename()
{
    var names = new List<string> { "ann", "bob" };
    var first = names[0];
    names.Clear();                  //! BS1004
    Console.WriteLine(first);
}

static void InOrder()
{
    var names = new List<string> { "ann", "bob" };
    var first = names[0];
    Console.WriteLine(first);       // the borrow ends at its last use
    names.Clear();
}
```

This is also why a collection cannot change while a `foreach` walks it: the mistake that throws `InvalidOperationException` in C# does not compile here.

## Views

A function that returns a borrow says so with `view`. The compiler works out which argument the result comes from and keeps that one alive.

```csharp
static view string Domain(string email) => email.SplitOnce("@") is Some(var (_, domain)) ? domain : "";

var email = "ann@example.com";
Console.WriteLine(Domain(email));
```

```output
example.com
```

Nothing is copied: the view points into `email`. A view cannot outlive what it points to:

```csharp
static view string Lost()
{
    string text = " a" + 1;
    return text.Trim();             //! BS1006
}

static string Kept()
{
    string text = " a" + 1;
    return text.Trim().Clone();
}
```

## Methods

A method borrows `this` to read it. One that changes the object is marked `mut`; one that uses it up is marked `move`.

```csharp
class Counter
{
    private int _n;
    public int Value => _n;
    public mut void Add() { _n++; }
    public move int Finish() => _n;
}

static void Read(Counter c)
{
    Console.WriteLine(c.Value);
    c.Add();                        //! BS1002
}

static int Use()
{
    var c = new Counter();
    c.Add();
    return (move c).Finish();
}
```

## The end of a value

`~T()` runs when the owner's scope ends, in the reverse order of declaration. Files, connections and locks close this way, so there is no `using` statement to forget.

```csharp
class Step(string name)
{
    ~Step() { Console.WriteLine($"end {name}"); }
}

var a = new Step("a");
{
    var b = new Step("b");
    var c = new Step("c");
}
Console.WriteLine("after the block");
```

```output
end c
end b
after the block
end a
```

## Functions as values

A lambda borrows the variables it uses. When it outlives them, write `move` so that it takes them along.

```csharp
static Func<string, string> Greeter(string greeting)
{
    string own = greeting.Clone();
    return move name => $"{own}, {name}";
}

Console.WriteLine(Greeter("hello")("ann"));
```

```output
hello, ann
```

## Several owners

Trees, lists and most programs need one owner each. For the cases that do not, `Shared<T>` counts its owners and frees the value with the last one. It is read-only: put a `Mutex<T>` or `Atomic<T>` inside to change it.

```csharp
using System.Threading;

var config = new Shared<string>("port=80".Clone());
var other = config.Share();
Console.WriteLine(other.Value);
```

```output
port=80
```
