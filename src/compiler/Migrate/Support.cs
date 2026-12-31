using System.Text;

namespace BSharp.Migrate;

/// <summary>Declarations that C# programs expect from .NET and B# leaves out. Only what a program uses is written.</summary>
internal static class Support
{
    private const string Namespace = "System.";
    // Name, base and the message of .NET.
    private static readonly (string Name, string Base, string Message)[] s_exceptions =
    [
        ("ApplicationException", "Exception", "Error in the application."),
        ("SystemException", "Exception", "System error."),
        ("ArgumentException", "Exception", "Value does not fall within the expected range."),
        ("ArgumentNullException", "ArgumentException", "Value cannot be null."),
        ("ArgumentOutOfRangeException", "ArgumentException", "Specified argument was out of the range of valid values."),
        ("ArithmeticException", "Exception", "Overflow or underflow in the arithmetic operation."),
        ("DivideByZeroException", "ArithmeticException", "Attempted to divide by zero."),
        ("OverflowException", "ArithmeticException", "Arithmetic operation resulted in an overflow."),
        ("FormatException", "Exception", "One of the identified items was in an invalid format."),
        ("IndexOutOfRangeException", "Exception", "Index was outside the bounds of the array."),
        ("InvalidCastException", "Exception", "Specified cast is not valid."),
        ("InvalidOperationException", "Exception", "Operation is not valid due to the current state of the object."),
        ("KeyNotFoundException", "Exception", "The given key was not present in the dictionary."),
        ("NotImplementedException", "Exception", "The method or operation is not implemented."),
        ("NotSupportedException", "Exception", "Specified method is not supported."),
        ("NullReferenceException", "Exception", "Object reference not set to an instance of an object."),
        ("TimeoutException", "Exception", "The operation has timed out."),
        ("UnauthorizedAccessException", "Exception", "Attempted to perform an unauthorized operation."),
    ];

    private static readonly Dictionary<string, (string[] Needs, string Text)> s_functions = new()
    {
        ["Expect"] = ([], """
                /// What a query found, where C# throws `InvalidOperationException` if there is nothing. Here it ends the program.
                public static T Expect<T>(move this Option<T> found, string otherwise = "Sequence contains no elements") => (move found) ?? Stop<T>(otherwise);
                private static T Stop<T>(string why) { System.Runtime.CompilerServices.Rt.Panic(why); while (true) { } }
            """),
        ["Unhandled"] = ([], """
                /// What .NET does with an exception that nothing catches: a message, without the stack here, and the exit code of a program that was aborted.
                public static int Unhandled(string type, string message)
                {
                    var error = Console.OpenStandardError();
                    _ = error.Write($"Unhandled exception. {type}: {message}\n");
                    return 134;
                }
            """),
        ["ExpectNumber"] = (["Expect"], """
                /// An average, where C# throws `InvalidOperationException` if there is nothing. Here it ends the program.
                public static double Expect(this double? number) => number ?? Stop<double>("Sequence contains no elements");
            """),
        ["OrNull"] = ([], """
                /// What a query found, or null.
                public static view T? OrNull<T>(this Option<view T> found) where T : class => found is Some(var x) ? x : null;
            """),
        ["TryInt"] = ([], """
                /// `int.TryParse`: spaces around the number are fine.
                public static Option<int> TryInt(string? text) => text != null && int.Parse(text.Trim()) is { IsOk: true } r ? Option.Some(r.Value) : Option.None<int>();
            """),
        ["TryLong"] = ([], """
                /// `long.TryParse`: spaces around the number are fine.
                public static Option<long> TryLong(string? text) => text != null && long.Parse(text.Trim()) is { IsOk: true } r ? Option.Some(r.Value) : Option.None<long>();
            """),
        ["Digits"] = ([], """
                /// The commas between thousands that .NET accepts, taken out.
                private static string Digits(string text)
                {
                    int comma = text.LastIndexOf(','), point = text.IndexOf('.');
                    return comma >= 0 && (point < 0 || comma < point) ? text.Trim().Replace(",", "") : text.Trim().Clone();
                }
            """),
        ["TryDouble"] = (["Digits"], """
                /// `double.TryParse`, with the rules of the invariant culture.
                public static Option<double> TryDouble(string? text) => text != null && double.Parse(Digits(text)) is { IsOk: true } r ? Option.Some(r.Value) : Option.None<double>();
            """),
        ["TryDecimal"] = (["Digits"], """
                /// `decimal.TryParse`, with the rules of the invariant culture.
                public static Option<decimal> TryDecimal(string? text) => text != null && decimal.Parse(Digits(text)) is { IsOk: true } r ? Option.Some(r.Value) : Option.None<decimal>();
            """),
        ["ParseInt"] = (["TryInt", "FormatException"], """
                /// `int.Parse`. A number that does not fit is also a `FormatException`.
                public static int ParseInt(string text) fails FormatException => TryInt(text) ?? fail new FormatException($"The input string '{text}' was not in a correct format.");
            """),
        ["ParseLong"] = (["TryLong", "FormatException"], """
                /// `long.Parse`. A number that does not fit is also a `FormatException`.
                public static long ParseLong(string text) fails FormatException => TryLong(text) ?? fail new FormatException($"The input string '{text}' was not in a correct format.");
            """),
        ["ParseDouble"] = (["TryDouble", "FormatException"], """
                /// `double.Parse`, with the rules of the invariant culture.
                public static double ParseDouble(string text) fails FormatException => TryDouble(text) ?? fail new FormatException($"The input string '{text}' was not in a correct format.");
            """),
        ["ParseDecimal"] = (["TryDecimal", "FormatException"], """
                /// `decimal.Parse`, with the rules of the invariant culture.
                public static decimal ParseDecimal(string text) fails FormatException => TryDecimal(text) ?? fail new FormatException($"The input string '{text}' was not in a correct format.");
            """),
    };

    public static bool IsException(string full) => full.StartsWith(Namespace) && s_exceptions.Any(e => e.Name == full[(full.LastIndexOf('.') + 1)..] && full.LastIndexOf('.') is 6 or 26);
    /// <summary>The message that .NET gives an exception made without one.</summary>
    public static string? Message(string name) => s_exceptions.FirstOrDefault(e => e.Name == name).Message;

    /// <summary>The declarations for these names and for what they use.</summary>
    public static string Write(IEnumerable<string> used)
    {
        var all = new HashSet<string>();
        void Add(string name)
        {
            if (!all.Add(name)) return;
            if (s_functions.TryGetValue(name, out var f)) foreach (var n in f.Needs) Add(n);
            else if (s_exceptions.FirstOrDefault(e => e.Name == name) is { Base: not "Exception" and { } b }) Add(b);
        }
        foreach (var n in used) Add(n);
        if (all.Count == 0) return "";

        var s = new StringBuilder("// What this program expects from .NET and B# does not have. Written by `bsharp migrate`.\n");
        foreach (var (name, up, message) in s_exceptions.Where(e => all.Contains(e.Name)))
        {
            bool named = name is "ArgumentNullException" or "ArgumentOutOfRangeException";
            s.Append($"\npublic class {name} : {up}\n{{\n    public {name}() : base(\"{message}\") {{ }}\n");
            s.Append(named ? $"    public {name}(string name) : base($\"{message} (Parameter '{{name}}')\") {{ }}\n" : $"    public {name}(move string message) : base(move message) {{ }}\n");
            if (name == "ArgumentException") s.Append($"    public {name}(string message, string name) : base($\"{{message}} (Parameter '{{name}}')\") {{ }}\n");
            if (named) s.Append($"    public {name}(string name, string message) : base($\"{{message}} (Parameter '{{name}}')\") {{ }}\n");
            if (name == "ArgumentOutOfRangeException") s.Append($"    public {name}(string name, string message, string value) : base($\"{{message}} (Parameter '{{name}}')\\nActual value was {{value}}.\") {{ }}\n");
            s.Append("}\n");
        }
        if (s_functions.Where(f => all.Contains(f.Key)).Select(f => f.Value.Text).ToList() is { Count: > 0 } functions)
            s.Append($"\npublic static class CSharp\n{{\n{string.Join("\n\n", functions)}\n}}\n");
        return s.ToString();
    }
}
