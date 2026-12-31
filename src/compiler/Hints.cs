using Microsoft.CodeAnalysis;

namespace BSharp;

/// <summary>What to write for a .NET name that B# does not have, shown under the error C# gives for it.</summary>
internal static class Hints
{
    private static readonly Dictionary<string, string> s_names = new()
    {
        ["TryParse"] = "`Parse(text)` gives a value or an error: `int.Parse(text) ?? 0`, or `try { int n = int.Parse(text)?; } catch (FormatError e) { … }`",
        ["TryGetValue"] = "`map.Get(key)` lends the value: `if (map.Get(key) is Some(var value))`",
        ["GetValueOrDefault"] = "`map.Get(key)` lends the value: `if (map.Get(key) is Some(var value))`",
        ["FirstOrDefault"] = "`First()` gives an `Option<T>`: `xs.First() ?? other`, or `if (xs.First() is Some(var x))`",
        ["LastOrDefault"] = "`Last()` gives an `Option<T>`: `xs.Last() ?? other`, or `if (xs.Last() is Some(var x))`",
        ["SingleOrDefault"] = "`Single()` gives an `Option<T>`",
        ["ElementAtOrDefault"] = "`ElementAt(i)` gives an `Option<T>`",
        ["TryPop"] = "`Pop()` gives an `Option<T>`: `if (stack.Pop() is Some(var x))`",
        ["TryDequeue"] = "`Dequeue()` gives an `Option<T>`: `if (queue.Dequeue() is Some(var x))`",
        ["TryPeek"] = "`Peek()` gives an `Option<T>`: `if (queue.Peek() is Some(var x))`",
        ["GetType"] = "there is no reflection: use a `switch` on the value, a type parameter or `@derive`",
        ["GetHashCode"] = "a key implements `IHashable`, with `ulong Hash()`; `Structural.Hash(value)` gives the hash of any value",
        ["ReferenceEquals"] = "each value has one owner, so two names are never the same object by accident: compare the contents with `==`",
        ["Delay"] = "`Task.Sleep(TimeSpan.FromSeconds(1.0))` waits without stopping the other tasks",
        ["WhenAll"] = "`all { A(), B() }` runs calls at the same time and gives a tuple; `scope { foreach (var x in xs) fork F(x); }` waits for any number",
        ["WhenAny"] = "`race { A(), B() }` gives the first to finish; `any { … }?` gives the first success",
        ["Run"] = "`fork F(x)` starts a task",
        ["Result"] = "`(move task).Join()` waits and gives the result",
        ["Wait"] = "`(move task).Join()` waits and gives the result",
        ["ConfigureAwait"] = "there is no `await`: `fork` starts a task and `Join()` waits for it",
        ["CancellationToken"] = "cancelling reaches every task of a `scope`: waits end early, and `Task.IsCancelled` tells the rest",
        ["CancellationTokenSource"] = "cancelling reaches every task of a `scope`: waits end early, and `Task.IsCancelled` tells the rest",
        ["Interlocked"] = "use `Atomic<T>`",
        ["Monitor"] = "use `Mutex<T>`",
        ["SemaphoreSlim"] = "`scope (8) { … }` runs at most 8 tasks at once",
        ["ConcurrentDictionary"] = "use a `Mutex<Dictionary<K, V>>`",
        ["ConcurrentQueue"] = "use a `Channel<T>`",
        ["BlockingCollection"] = "use a `Channel<T>`",
        ["Lazy"] = "keep an `Option<T>` and fill it when it is first needed",
        ["WeakReference"] = "an object has one owner; others hold a `view`, or both use `Shared<T>`",
        ["Span"] = "a part of an array is a `view T[]`: `array[1..3]`",
        ["ReadOnlySpan"] = "a part of an array is a `view T[]`: `array[1..3]`",
        ["Memory"] = "a part of an array is a `view T[]`: `array[1..3]`",
        ["AsSpan"] = "a part of an array is a `view T[]`: `array[1..3]`",
        ["ICollection"] = "use `List<T>`, or `IEnumerable<view T>` for anything that can be read in order",
        ["IList"] = "use `List<T>`",
        ["IReadOnlyList"] = "use `List<T>`, or `T[]` for a borrowed array: a parameter without `mut` is already read-only",
        ["IReadOnlyCollection"] = "use `List<T>`: a parameter without `mut` is already read-only",
        ["IDictionary"] = "use `Dictionary<K, V>`",
        ["IReadOnlyDictionary"] = "use `Dictionary<K, V>`: a parameter without `mut` is already read-only",
        ["LinkedList"] = "use `Queue<T>`, which adds and takes at both ends, or `List<T>`",
        ["Convert"] = "write `(int)x` for numbers, `int.Parse(text)` for text and `value.ToString()` for the other way",
        ["Activator"] = "there is no reflection: pass a function that makes the value",
        ["GC"] = "there is no garbage collector: each value is freed when its owner's scope ends",
        ["ElapsedMilliseconds"] = "`watch.Elapsed().TotalMilliseconds`",
    };

    /// <summary>What to write for this name.</summary>
    public static string? Name(string name) => s_names.GetValueOrDefault(name);

    /// <summary>The text of a C# error with the words of B#: `view T` and `mut`.</summary>
    public static string InWords(string text)
    {
        text = text.Replace("with the 'ref' keyword", "with `mut`");
        for (int at; (at = text.IndexOf("View<", StringComparison.Ordinal)) >= 0 && (at == 0 || !char.IsLetterOrDigit(text[at - 1]));)
        {
            int depth = 1, end = at + 5;
            while (end < text.Length && depth > 0) depth += text[end++] switch { '<' => 1, '>' => -1, _ => 0 };
            if (depth > 0) break;
            text = $"{text[..at]}view {text[(at + 5)..(end - 1)]}{text[end..]}";
        }
        const string lending = ".implicit operator view ";
        if (text.StartsWith("Possible null reference argument for parameter 'value' in 'view ") && text.IndexOf(lending, StringComparison.Ordinal) is > 0 and var to)
            text = $"This value may be null, and `view {text[(to + lending.Length)..text.LastIndexOf('(')]}` always has one.";
        return text;
    }

    public static string? For(Diagnostic d, string message)
    {
        if (d.Id is "CS0029" or "CS0266" or "CS1503" && message.Contains("to 'System.Collections.Generic.IEnumerable<") && !message.Contains("IEnumerable<System.View<")) return "collections lend their items: write `IEnumerable<view T>`";
        // The functions of `Array` are visible through an array, where they do nothing but confuse.
        if ((d.Id == "CS1501" && message.Contains(" 0 ") || d.Id == "CS7036" && message.Contains("'Array.")) && d.Location.SourceTree is { } at && at.GetRoot().FindNode(d.Location.SourceSpan) is { } node
            && node.FirstAncestorOrSelf<Microsoft.CodeAnalysis.CSharp.Syntax.MemberAccessExpressionSyntax>() is { Name.Identifier.Text: ("Sort" or "Reverse" or "Fill" or "Clear" or "IndexOf" or "BinarySearch" or "Resize") and var f } access)
            return $"for an array, write `Array.{f}({(f is "IndexOf" or "BinarySearch" ? "" : "mut ")}{access.Expression}{(f is "Sort" or "Reverse" or "Clear" ? "" : ", …")})`";
        if (d.Id is not ("CS1061" or "CS0117" or "CS0103" or "CS0246" or "CS0144" or "CS0234") || d.Location.SourceTree is not { } tree) return null;
        var name = tree.GetText().ToString(d.Location.SourceSpan);
        if (d.Id == "CS0144") return name.StartsWith("new Random") ? "`Random` is a service: say `needs Random` and call `Random.Next(1, 7)`; `new SeededRandom(1)` gives a repeatable one" : null;
        int cut = name.IndexOfAny(['<', '(', ' ']);
        if (cut > 0) name = name[..cut];
        if (name == "Now" && message.Contains("DateTime")) return "the time comes from a service: say `needs Clock` and call `Clock.Now()`";
        return s_names.GetValueOrDefault(name);
    }
}
