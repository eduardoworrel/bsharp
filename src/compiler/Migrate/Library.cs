using Microsoft.CodeAnalysis;

namespace BSharp.Migrate;

/// <summary>What is known about each .NET member that a program may use: whether B# has the same one, and where the two differ.</summary>
internal static class Library
{
    // One line for each type: members that do the same in B#. A letter after `~` says what differs:
    // p: positions and lengths of text count bytes; c: text is put in the order of characters and not of a language; s: the sort keeps equal items in order.
    private const string Same = """
        System.Object: ToString Equals .ctor
        System.String: Length~p this[]~p Substring~p IndexOf~p LastIndexOf~p Insert~p Remove~p Trim TrimStart TrimEnd ToUpper ToLower ToUpperInvariant ToLowerInvariant Contains StartsWith EndsWith Replace PadLeft PadRight IsNullOrEmpty IsNullOrWhiteSpace Concat Equals Join Format Empty Compare~c CompareTo~c CompareOrdinal Split ToCharArray ToString op_Equality op_Inequality .ctor
        System.Char: IsDigit IsLetter IsLetterOrDigit IsUpper IsLower IsWhiteSpace IsPunctuation IsSymbol IsControl IsNumber ToUpper ToLower ToUpperInvariant ToLowerInvariant ToString Equals CompareTo
        System.Boolean: ToString Equals Parse TryParse
        System.Int32: Parse TryParse ToString Equals CompareTo MaxValue MinValue
        System.Int64: Parse TryParse ToString Equals CompareTo MaxValue MinValue
        System.Double: Parse TryParse ToString Equals CompareTo MaxValue MinValue NaN PositiveInfinity NegativeInfinity Epsilon IsNaN IsInfinity
        System.Decimal: Parse TryParse ToString Equals CompareTo Round Floor Ceiling Truncate MaxValue MinValue Zero One op_*
        System.Byte: ToString MaxValue MinValue CompareTo
        System.SByte: ToString MaxValue MinValue CompareTo
        System.Int16: ToString MaxValue MinValue CompareTo
        System.UInt16: ToString MaxValue MinValue CompareTo
        System.UInt32: ToString MaxValue MinValue CompareTo
        System.UInt64: ToString MaxValue MinValue CompareTo
        System.Single: ToString MaxValue MinValue CompareTo NaN IsNaN PositiveInfinity NegativeInfinity
        System.Enum: ToString HasFlag GetValues GetNames Parse IsDefined
        System.Nullable: HasValue Value GetValueOrDefault .ctor
        System.Math: PI E Tau Min Max Clamp Abs Sign CopySign DivRem BigMul Floor Ceiling Truncate Round Sqrt Cbrt Exp Log Log2 Log10 Pow FusedMultiplyAdd Sin Cos Tan Asin Acos Atan Sinh Cosh Tanh Asinh Acosh Atanh Atan2
        System.Console: Write WriteLine ReadLine
        System.Exception: Message .ctor
        System.IDisposable: Dispose
        System.IComparable: CompareTo
        System.IEquatable: Equals
        System.Func: Invoke
        System.Action: Invoke
        System.Predicate: Invoke
        System.Array: Length GetLength Rank GetUpperBound GetLowerBound Empty Sort~s Reverse Fill IndexOf Copy Exists TrueForAll FindIndex BinarySearch
        System.TimeSpan: FromSeconds FromMilliseconds FromMinutes FromHours FromDays TotalSeconds TotalMilliseconds TotalMinutes TotalHours TotalDays Zero
        System.DateTime: Year Month Day Hour Minute Second AddDays AddMonths AddYears AddHours AddMinutes AddSeconds DayOfWeek UtcNow .ctor op_*
        System.Diagnostics.Debug: Assert
        System.Index: op_Implicit .ctor
        System.Range: .ctor
        System.Text.StringBuilder: .ctor Append AppendLine Insert~p Remove~p Replace Clear Length~p ToString
        System.Collections.Generic.List: .ctor Count this[] Add AddRange Clear Insert RemoveAt RemoveRange Remove RemoveAll Contains IndexOf FindIndex BinarySearch~c Reverse Sort~s ForEach ToArray Find FindAll Exists TrueForAll
        System.Collections.Generic.IReadOnlyList: this[]
        System.Collections.Generic.IReadOnlyCollection: Count
        System.Collections.Generic.IList: this[] Insert RemoveAt IndexOf
        System.Collections.Generic.ICollection: Count Add Remove Contains Clear
        System.Collections.Generic.IDictionary: this[] Add Remove ContainsKey TryGetValue Keys Values
        System.Collections.Generic.IReadOnlyDictionary: this[] ContainsKey TryGetValue Keys Values
        System.Collections.Generic.Dictionary: .ctor Count this[] Add Remove Clear ContainsKey ContainsValue TryGetValue TryAdd Keys Values
        System.Collections.Generic.CollectionExtensions: GetValueOrDefault
        System.Collections.Generic.KeyValuePair: Key Value
        System.Collections.Generic.HashSet: .ctor Count Add Remove Contains Clear IsSubsetOf IsSupersetOf Overlaps
        System.Collections.Generic.Queue: .ctor Count Enqueue Dequeue Peek TryDequeue TryPeek Clear
        System.Collections.Generic.Stack: .ctor Count Push Pop Peek TryPop TryPeek Clear
        System.Collections.Generic.PriorityQueue: .ctor Count Enqueue~h Dequeue~h TryDequeue~h Clear
        System.Collections.Generic.SortedDictionary: .ctor~c Count this[] Add Remove Clear ContainsKey TryGetValue
        System.Collections.Generic.SortedSet: .ctor~c Count Add Remove Contains Clear Min Max
        System.Linq.Enumerable: Where Select Take Skip TakeWhile SkipWhile Concat Append Prepend Distinct Union Intersect Except Order~c OrderDescending~c OrderBy~c OrderByDescending~c ThenBy~c ThenByDescending~c Reverse ToList ToArray ToHashSet ToDictionary Count Any All Contains First Last Single FirstOrDefault LastOrDefault Min Max MinBy MaxBy Sum Average Range Repeat Empty SequenceEqual Zip Chunk GroupBy Aggregate SelectMany TakeLast SkipLast DistinctBy AsEnumerable
        System.Linq.IGrouping: Key
        System.Threading.Tasks.Task: Delay FromResult CompletedTask
        """;

    /// <summary>What to do about members that are often used and that B# answers in another way.</summary>
    private static readonly Dictionary<string, string> s_advice = new()
    {
        ["System.DateTime.Now"] = "`DateTime.Now` is the time of this place, and B# dates are in UTC: `Clock.Now() + Clock.UtcOffset(Clock.Now())` gives local time",
        ["System.Random..ctor"] = "`Random` is a service: say `needs Random` and call `Random.Next(1, 7)`; `new SeededRandom(1)` repeats, with other numbers than .NET gives for the same seed",
        ["System.Object.GetHashCode"] = "a key implements `IHashable`, with `ulong Hash()`",
        ["System.Object.GetType"] = "there is no reflection: use a `switch` on the value, or a virtual property with the name",
        ["System.Object.ReferenceEquals"] = "each value has one owner, so compare the contents or an identifier",
        ["System.IO.File.ReadAllText"] = "`File.ReadAllText(path)?` needs the service `FileSystem` and fails with `IoError`",
        ["System.IO.File.WriteAllText"] = "`File.WriteAllText(path, text)?` needs the service `FileSystem` and fails with `IoError`",
        ["System.IO.File.ReadAllLines"] = "`File.ReadAllLines(path)?` gives a `List<string>`, needs the service `FileSystem` and fails with `IoError`",
        ["System.IO.File.Exists"] = "`File.Exists(path)` needs the service `FileSystem`",
        ["System.Threading.Tasks.Task.WhenAll"] = "`all { A(), B() }` runs calls at the same time and gives a tuple; `scope { foreach (var x in xs) fork F(x); }` waits for any number",
    };

    public sealed record Entry(char Differs);
    private static readonly Dictionary<string, Entry> s_same = Same.Split('\n').Select(l => l.Split(':', 2))
        .SelectMany(l => l[1].Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(m => m.Split('~')).Select(m => ($"{l[0].Trim()}.{m[0]}", new Entry(m.Length > 1 ? m[1][0] : ' ')))).ToDictionary();

    public static string Name(ISymbol s) => $"{Shapes.Full(s.ContainingType)}.{(s is IPropertySymbol { IsIndexer: true } ? "this[]" : s.MetadataName)}";
    /// <summary>A member whose behaviour was compared, or null.</summary>
    public static Entry? Known(ISymbol s) => s is IPropertySymbol { Name: "Message" } && Support.IsException(Shapes.Full(s.ContainingType)) ? new(' ') : s_same.GetValueOrDefault(Name(s)) ?? (s is IMethodSymbol { MethodKind: MethodKind.UserDefinedOperator or MethodKind.Conversion } ? s_same.GetValueOrDefault(Shapes.Full(s.ContainingType) + ".op_*") : null);
    public static string? Advice(ISymbol s) => s_advice.GetValueOrDefault(Name(s)) ?? Hints.Name(s.Name) ?? Hints.Name(s.ContainingType?.Name ?? "");

    // ---- the B# library itself ----

    private static readonly Dictionary<string, INamedTypeSymbol?> s_types = [];
    public static INamedTypeSymbol? Type(INamedTypeSymbol t)
    {
        t = t.OriginalDefinition;
        var name = t.ContainingNamespace is { IsGlobalNamespace: false } ns ? $"{ns.ToDisplayString()}.{t.MetadataName}" : t.MetadataName;
        lock (s_types) return s_types.TryGetValue(name, out var found) ? found : s_types[name] = ((Compilation)Frontend.Core).GetTypeByMetadataName(name);
    }
    /// <summary>Whether B# has a member with this name, in the same type or for the same type.</summary>
    public static bool Has(ISymbol member) => member.ContainingType is { } t && Type(t) is { } own && Up(own).Any(x => !x.GetMembers(member.Name).IsEmpty);
    public static bool HasNamespace(string name)
    {
        INamespaceSymbol? at = ((Compilation)Frontend.Core).Assembly.GlobalNamespace;
        foreach (var part in name.Split('.')) at = at?.GetNamespaceMembers().FirstOrDefault(n => n.Name == part);
        return at != null;
    }
    private static IEnumerable<INamedTypeSymbol> Up(INamedTypeSymbol t) { for (INamedTypeSymbol? b = t; b != null; b = b.BaseType) yield return b; foreach (var i in t.AllInterfaces) yield return i; }

    /// <summary>Whether the B# version of a .NET method changes the object it is called on.</summary>
    public static bool IsMut(IMethodSymbol? m)
    {
        if (m is null || m.IsStatic || m.ContainingType is not { } t || Shapes.InSource(m)) return false;
        if (Type(t) is null) return Shapes.Full(t) is "System.Collections.Generic.ICollection" or "System.Collections.Generic.IList" or "System.Collections.Generic.IDictionary" && m.Name is "Add" or "Remove" or "Clear" or "Insert" or "RemoveAt";
        return m.Name is "TryPop" or "TryDequeue" || Up(Type(t)!).SelectMany(x => x.GetMembers(m.Name)).OfType<IMethodSymbol>().Any(Signature.IsMut);
    }

    /// <summary>The argument that a static .NET method changes.</summary>
    public static int? Changed(IMethodSymbol m) => m.IsStatic && Shapes.Full(m.ContainingType) == "System.Array" ? m.Name switch { "Sort" or "Reverse" or "Fill" or "Clear" => 0, "Copy" => m.Parameters.Length == 3 ? 1 : 2, _ => null } : null;
}
