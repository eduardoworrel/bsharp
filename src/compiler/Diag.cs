using System.Globalization;
using Microsoft.CodeAnalysis;

namespace BSharp;

public sealed record Diag(string Id, Location Location, string Message, string? Hint = null, IReadOnlyList<(Location, string)>? Notes = null)
{
    public static Diag Create(string id, Location at, params object?[] args) => Msg.Create(id, at, args);
    public override string ToString() => $"{Id}: {Message}";
}

internal static class Places
{
    /// <summary>Where the text of a node is. Tokens that only the compiler sees may come first, before the spaces of the line.</summary>
    public static Location Where(this SyntaxNode n)
    {
        var first = n.GetFirstToken();
        while (first.Span.IsEmpty && first.SpanStart < n.Span.End) { var next = first.GetNextToken(); if (next == first || next.RawKind == 0) break; first = next; }
        return first.SpanStart > n.SpanStart && first.SpanStart < n.Span.End ? Location.Create(n.SyntaxTree, Microsoft.CodeAnalysis.Text.TextSpan.FromBounds(first.SpanStart, n.Span.End)) : n.GetLocation();
    }
}

/// <summary>B#'s own diagnostics.</summary>
public static class Msg
{

    private static readonly Dictionary<string, (string Text, string? Hint)> s_all = new()
    {
        ["BS1001"] = ("use of `{0}` after move", "assign a new value before using it, or move a `.Clone()`"),
        ["BS1002"] = ("cannot mutate `{0}`: it is a read-only borrow", "declare the parameter or method `mut`, or use the place that owns the value, as in `mut order.Total`"),
        ["BS1003"] = ("cannot move out of `{0}`: it is borrowed here", "take it by `move`, use `.Clone()`, or, where it is lent as `mut`, put another value there with `Memory.Replace`"),
        ["BS1004"] = ("`{0}` cannot be changed while {1} borrows it", "finish using {1} first, or keep a `.Clone()`"),
        ["BS1005"] = ("`{0}` cannot be read while {1} borrows it with `mut`", null),
        ["BS1006"] = ("this value borrows `{0}`, which does not live long enough", "use an owned value (`.Clone()`), or `move () => ...` in a stored function"),
        ["BS1007"] = ("an owned value is required here, but `{0}` is only borrowed", "write `move {0}` to transfer it or `{0}.Clone()` to duplicate it"),
        ["BS1008"] = ("arguments use `{0}` as `mut` and in another way at the same time", null),
        ["BS1009"] = ("`{0}` can only be passed as `mut` if it is a mutable place", null),
        ["BS1010"] = ("cannot move an element out of `{0}`", "use `RemoveAt`, `Memory.Replace` or `.Clone()`"),
        ["BS1011"] = ("a `move` function cannot take `{0}`: it is only borrowed here", "capture a `.Clone()`, or drop `move` to borrow"),
        ["BS1013"] = ("`{1}` cannot give back `{0}`: it may borrow what the call protects", "return an owned value with `.Clone()`"),
        ["BS1014"] = ("`{0}` keeps or returns a borrow that the method it implements does not show", "return an owned value, or declare the parameter or result as `view` in the base"),
        ["BS1015"] = ("`{0}` gives back a value that may hold borrows, and `{1}` does not say so", "mark `{1}` with `[HoldsBorrows]`"),
        ["BS1016"] = ("this value is new, and `{0}` declares a property that gives a borrow", "mark that declaration `[Owned]`: then every version of it gives a new value"),
        ["BS1017"] = ("`{0}` gives a borrow of the value it keeps, and its declaration asks for a new value", "write the getter, as in `get => field.Clone();`"),
        ["BS1018"] = ("`{0}` is only lent for this call, so the function cannot keep it", "keep `{0}.Clone()`, or write the type of the function with a borrow, as in `Action<view T>`"),
        ["BS1019"] = ("`{0}` was moved out of something that is only lent, and has no value when the function ends", "give it another value on every way out, also when a call fails, or use `Memory.Replace(mut {0}, other)`"),
        ["BS2001"] = ("`{0}` needs service `{1}`, which `{2}` does not declare", "add `needs {1}` to the signature or use `provide`"),
        ["BS2002"] = ("`{0}` does not implement any service", null),
        ["BS2003"] = ("`{0}` declares `needs {1}`, which `{2}` does not", "whoever calls `{2}` has no `{1}` to give: add `needs {1}` there, or make the object with what it uses"),
        ["BS2004"] = ("the program starts at `{0}`, so nobody can give it `{1}`", "drop `needs {1}` and give the service inside, with `provide`"),
        ["BS3001"] = ("error `{0}` is not listed in `fails` of `{1}`", "add `fails {0}` or handle it with `??`, `catch` or `switch`"),
        ["BS3002"] = ("this result may be an error and is being ignored", "use `?` to propagate it or `??` to supply a value"),
        ["BS3003"] = ("`?` only works on Option and Result", null),
        ["BS4001"] = ("{0} does not satisfy refinement `{1}`", null),
        ["BS4006"] = ("a constructor of `{1}` uses {0} before setting it", "set it first, or in the declaration; calling a method counts, because it may read every member"),
        ["BS4005"] = ("{0} needs a value: a `{1}` is always there", "give it where it is made, or use `{1}?` for one that may be missing"),
        ["BS4003"] = ("{0} needs a value: `{1}` has no default, because zero does not satisfy its condition", "give it a value where it is made, or use `{1}?`"),
        ["BS4004"] = ("`{0}` has no value yet when its own initializer reads it", "compute it from something else, or read it later"),
        ["BS4002"] = ("`{0}` may not satisfy refinement `{1}`{2}", "compare it or call `{1}.Check` first, or write `({1})...` to check it while the program runs"),
        ["BS5001"] = ("missing cases: {0}", null),
        ["BS6001"] = ("this task is not kept, so it needs a `scope` that waits for it", "put the `fork` inside a `scope`, or write `var task = fork ...`"),
        ["BS6002"] = ("`{0}` cannot be shared between tasks: {1}", "give each task its own value, or use `Mutex<T>`, `Atomic<T>` or `Channel<T>`"),
        ["BS6003"] = ("several tasks call this function at once, so it cannot change `{0}`", "use `Mutex<T>` or `Atomic<T>`, or return a value from each call"),
        ["BS6004"] = ("static `{0}` can be changed by any task", "make it `readonly`, use `Mutex<T>` or `Atomic<T>`, or pass the state as a service"),
        ["BS6005"] = ("`{0}` implements shareable service `{1}`, so it cannot be `mut`", "keep the changing state in `Mutex<T>` or `Atomic<T>`"),
        ["BS7001"] = ("`{0}` cannot be derived for `{1}`: {2}", null),
        ["BS7002"] = ("`{0}` cannot be used here because `{1}` is not derived: {2}", "add `@derive({1})` to the type"),
        ["BS7003"] = ("`{0}` is not a trait", "derive `Eq`, `Ord`, `Hash`, `Show`, `Clone` or a type marked `[ShapeTrait]`, such as `Json`"),
        ["BS7004"] = ("`{0}` has no formats", "write a value whose type implements `IFormattable`, or implement `ToString(string format)`"),
        ["BS8001"] = ("an iterator returns `Seq<T>`", "`Seq<T>` is one walk over the items; a type that can be walked many times implements `IEnumerable<T>` and starts one in `Iter()`"),
        ["BS8501"] = ("package `{0}` uses `{1}`, which needs the service `{2}`, and the project does not grant it", "add \"{2}\" to `services` of `{0}` in bsharp.toml, or to `{0}` in [grants], if you trust it"),
        ["BS8502"] = ("package `{0}` uses `{1}`: only the base library may use native code and raw memory", null),
        ["BS9002"] = ("`{0}` is not part of B#", "{1}"),
        ["BS9001"] = ("not implemented in code generation yet: {0}", null),
    };

    public static Diag Create(string id, Location at, params object?[] args)
    {
        var m = s_all[id];
        var hint = m.Hint;
        return new Diag(id, at, string.Format(CultureInfo.InvariantCulture, m.Text, args), hint is null ? null : string.Format(CultureInfo.InvariantCulture, hint, args));
    }

    public static IEnumerable<string> Ids => s_all.Keys;
}
