using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using NullableAnnotation = Microsoft.CodeAnalysis.NullableAnnotation;

namespace BSharp.Dotnet;

/// <summary>How a value crosses between B# and .NET.</summary>
internal enum Via
{
    /// <summary>Number, `bool` or `char`, by value.</summary>
    Plain,
    Enum,
    Text,
    /// <summary>A .NET object: its reference.</summary>
    Object,
    /// <summary>Anything else: a pointer to the B# value, read and written by `M&lt;T&gt;` of Bridge.cs.</summary>
    Slot,
    /// <summary>Span over the elements of a B# array, without a copy.</summary>
    Span,
    /// <summary>B# closure.</summary>
    Callback,
}

/// <summary>Correspondence between .NET types and the B# types that stand for them.</summary>
internal sealed partial class DotnetBinder
{
    /// <summary>Why the last conversion to a B# type failed.</summary>
    private string _why = "";

    private static readonly SymbolDisplayFormat CsFormat = SymbolDisplayFormat.FullyQualifiedFormat.WithMiscellaneousOptions(SymbolDisplayMiscellaneousOptions.UseSpecialTypes | SymbolDisplayMiscellaneousOptions.EscapeKeywordIdentifiers);
    private static string Cs(ITypeSymbol t) => t.ToDisplayString(CsFormat);

    private static bool IsPlain(ITypeSymbol t) => t.SpecialType is SpecialType.System_Boolean or SpecialType.System_Char or >= SpecialType.System_SByte and <= SpecialType.System_UInt64 or SpecialType.System_Single or SpecialType.System_Double;
    private static bool IsNativeInt(ITypeSymbol t) => t.SpecialType is SpecialType.System_IntPtr or SpecialType.System_UIntPtr;

    private static ITypeSymbol? SpanElement(ITypeSymbol t, out bool readOnly)
    {
        readOnly = t is { Name: "ReadOnlySpan" };
        return t is INamedTypeSymbol { Name: "Span" or "ReadOnlySpan", Arity: 1, ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true } } n ? n.TypeArguments[0] : null;
    }

    private static bool IsNullable(ITypeSymbol t, out ITypeSymbol value)
    {
        value = t.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T ? ((INamedTypeSymbol)t).TypeArguments[0] : t;
        return !ReferenceEquals(value, t);
    }

    /// <summary>The way a value of a type written in a .NET signature travels, or null when it cannot.</summary>
    private Via? ViaOf(ITypeSymbol t)
    {
        if (IsPlain(t) || IsNativeInt(t)) return Via.Plain;
        if (t.SpecialType == SpecialType.System_String) return Via.Text;
        if (t.TypeKind == TypeKind.Enum) return Via.Enum;
        if (SpanElement(t, out var readOnly) is { } e)
        {
            if (readOnly && e.SpecialType == SpecialType.System_Char) return Via.Text;
            return IsPlain(e) && e.SpecialType is not SpecialType.System_Char ? Via.Span : No($"it uses `{t.ToDisplayString()}`");
        }
        if (t.TypeKind == TypeKind.Delegate) return Via.Callback;
        if (t is IArrayTypeSymbol or ITypeParameterSymbol) return Via.Slot;
        if (IsNullable(t, out var v)) return v is ITypeParameterSymbol ? No("it uses a nullable type parameter") : IsPlain(v) || v.TypeKind == TypeKind.Enum ? Via.Slot : Via.Object;
        return t is INamedTypeSymbol or IDynamicTypeSymbol ? Via.Object : No($"it uses `{t.ToDisplayString()}`");
    }
    private Via? No(string why) { _why = why; return null; }

    private string? Fail(string why) { _why = why; return null; }

    /// <summary>The B# type for a .NET type; binds the types it mentions. Null (and <see cref="_why"/>) when there is none.</summary>
    private string? Bs(ITypeSymbol t, bool nullable = true)
    {
        var mark = nullable && t.NullableAnnotation == NullableAnnotation.Annotated && !t.IsValueType ? "?" : "";
        if (IsPlain(t)) return t.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat);
        switch (t)
        {
            case { SpecialType: SpecialType.System_IntPtr }: return "long";
            case { SpecialType: SpecialType.System_UIntPtr }: return "ulong";
            case { SpecialType: SpecialType.System_String }: return "string" + mark;
            case { SpecialType: SpecialType.System_Object } or IDynamicTypeSymbol: return "global::Dotnet.DotnetObject" + mark;
            case { SpecialType: SpecialType.System_Void }: return "void";
            case ITypeParameterSymbol p: return Name(p) + (nullable && t.NullableAnnotation == NullableAnnotation.Annotated ? "?" : "");
            case IArrayTypeSymbol a:
                if (!a.IsSZArray) return Fail("it uses a multidimensional array");
                if (a.ElementType is IArrayTypeSymbol) return Fail("it uses an array of arrays");
                if (IsNativeInt(a.ElementType)) return Fail("it uses an array of native integers");
                return Bs(a.ElementType) is { } e ? e + "[]" + mark : null;
        }
        if (SpanElement(t, out _) is { } s) return s.SpecialType == SpecialType.System_Char ? "string" : Bs(s) + "[]";
        if (t is not INamedTypeSymbol n) return Fail($"it uses `{t.ToDisplayString()}`");
        if (IsNullable(n, out var v)) return Bs(v) is { } x ? x + "?" : null;
        if (n.IsRefLikeType) return Fail($"it uses the stack-only type `{n.ToDisplayString()}`");
        if (n.TypeKind == TypeKind.Error) return Fail($"it uses `{n.ToDisplayString()}`, whose library is not referenced");
        for (var c = n; c != null; c = c.ContainingType) if (c.DeclaredAccessibility != Accessibility.Public) return Fail($"it uses `{n.ToDisplayString()}`, which is not public");
        if (n.IsStatic) return Fail("it uses a static class as a type");
        if (n.TypeKind == TypeKind.Delegate) return Delegate(n);
        var args = FlatArgs(n);
        if (args.Count > 6) return Fail("it has more than six type arguments");
        var texts = new List<string>();
        foreach (var a in args)
        {
            if (IsNativeInt(a) || a.TypeKind is TypeKind.Delegate or TypeKind.Pointer) return Fail($"it uses `{n.ToDisplayString()}`");
            if (Bs(a) is not { } text) return null;
            texts.Add(text);
        }
        Need(n.OriginalDefinition);
        return Path(n.OriginalDefinition, texts) + mark;
    }

    private static List<ITypeSymbol> FlatArgs(INamedTypeSymbol n)
    {
        var r = n.ContainingType is { } c ? FlatArgs(c) : [];
        for (int i = 0; i < n.TypeArguments.Length; i++) r.Add(n.TypeArguments[i].WithNullableAnnotation(n.TypeArgumentNullableAnnotations[i]));
        return r;
    }

    private static List<ITypeParameterSymbol> FlatParams(INamedTypeSymbol n)
    {
        var r = n.ContainingType is { } c ? FlatParams(c) : [];
        r.AddRange(n.TypeParameters);
        return r;
    }

    private const string Prefix = "global::Dotnet";

    private static string Path(INamedTypeSymbol def, List<string> args)
    {
        var parts = new List<string>();
        int end = args.Count;
        for (var t = def; t != null; t = t.ContainingType)
        {
            parts.Insert(0, Id(t.Name) + (t.Arity == 0 ? "" : "<" + string.Join(", ", args.GetRange(end - t.Arity, t.Arity)) + ">"));
            end -= t.Arity;
        }
        for (var ns = def.ContainingNamespace; ns is { IsGlobalNamespace: false }; ns = ns.ContainingNamespace) parts.Insert(0, Id(ns.Name));
        return Prefix + "." + string.Join(".", parts);
    }

    /// <summary>Path with every type parameter left open, for `typeof`.</summary>
    private static string OpenCs(INamedTypeSymbol def)
    {
        var parts = new List<string>();
        for (var t = def; t != null; t = t.ContainingType) parts.Insert(0, "@" + t.Name + (t.Arity == 0 ? "" : "<" + new string(',', t.Arity - 1) + ">"));
        for (var ns = def.ContainingNamespace; ns is { IsGlobalNamespace: false }; ns = ns.ContainingNamespace) parts.Insert(0, "@" + ns.Name);
        return "global::" + string.Join(".", parts);
    }

    // ---- delegates ----

    private readonly SortedSet<string> _delegates = new(StringComparer.Ordinal);

    /// <summary>Whether closures passed to the member being written may use `?`. The error travels through .NET as the exception it is.</summary>
    private bool _fallible;

    /// <summary>
    /// A closure's result is `Result&lt;R, DotnetException&gt;` when C# can still choose the overload: with a sibling that takes
    /// another closure in the same place, or a type to infer from the result, the plain type is needed.
    /// </summary>
    private static bool CanFail(IMethodSymbol m) => !m.Parameters.Select((p, i) => (p, i)).Any(x => InvokeOf(x.p.Type) is { ReturnsVoid: false } mine
        && m.ContainingType.GetMembers(m.Name).OfType<IMethodSymbol>().Any(o => !SymbolEqualityComparer.Default.Equals(o, m) && o.Parameters.Length > x.i && InvokeOf(o.Parameters[x.i].Type) is { } other && other.Parameters.Length == mine.Parameters.Length));
    private static IMethodSymbol? InvokeOf(ITypeSymbol t) => t is INamedTypeSymbol { TypeKind: TypeKind.Delegate } d ? d.DelegateInvokeMethod : null;
    private static bool IsInferred(ITypeSymbol t) => t switch
    {
        ITypeParameterSymbol { TypeParameterKind: TypeParameterKind.Method } => true,
        IArrayTypeSymbol a => IsInferred(a.ElementType),
        INamedTypeSymbol n => FlatArgs(n).Any(IsInferred),
        _ => false,
    };
    private bool ReturnsResult(IMethodSymbol invoke) => _fallible && !invoke.ReturnsVoid && !IsInferred(invoke.ReturnType);

    /// <summary>The B# closure type that .NET receives as a delegate.</summary>
    private string? Delegate(INamedTypeSymbol n)
    {
        if (n.DelegateInvokeMethod is not { } m) return Fail($"it uses `{n.ToDisplayString()}`");
        var ps = new List<string>();
        foreach (var p in m.Parameters)
        {
            if (p.RefKind != RefKind.None || ViaOf(p.Type) is null or Via.Span or Via.Callback || SpanElement(p.Type, out _) != null) return Fail($"the callback `{n.ToDisplayString()}` takes an argument that B# cannot receive");
            if (Bs(p.Type) is not { } text) return null;
            ps.Add(text);
        }
        if (ps.Count > 16) return Fail("the callback has more than 16 parameters");
        string? ret = null;
        if (!m.ReturnsVoid)
        {
            if (m.RefKind != RefKind.None || ViaOf(m.ReturnType) is null or Via.Span or Via.Callback || SpanElement(m.ReturnType, out _) != null) return Fail($"the callback `{n.ToDisplayString()}` returns a value that B# cannot give");
            if ((ret = Bs(m.ReturnType)) is null) return null;
            if (ReturnsResult(m)) ret = $"global::System.Result<{ret}, global::Dotnet.DotnetException>";
        }
        var name = ret is null ? "Action" : "Func";
        if (ps.Count <= 3) name = "global::System." + name;
        else
        {
            // The base library stops at three parameters.
            var ts = Enumerable.Range(1, ps.Count).Select(i => "T" + i).ToList();
            _delegates.Add($"    public delegate {(ret is null ? "void" : "R")} {name}<{string.Join(", ", ret is null ? ts : ts.Append("R"))}>({string.Join(", ", ts.Select((x, i) => $"{x} a{i}"))});\n");
            name = Prefix + "." + name;
        }
        var all = ret is null ? ps : ps.Append(ret).ToList();
        return name + (all.Count == 0 ? "" : "<" + string.Join(", ", all) + ">");
    }

    // ---- names ----

    /// <summary>Type parameters of the member being written that would clash with those of its type.</summary>
    private readonly Dictionary<ITypeParameterSymbol, string> _renamed = new(SymbolEqualityComparer.Default);
    private string Name(ITypeParameterSymbol p) => _renamed.TryGetValue(p.OriginalDefinition, out var s) ? s : Id(p.Name);

    // Words that B# gives a meaning to, besides the keywords of C#.
    private static readonly HashSet<string> s_words = ["mut", "move", "view", "needs", "fails", "fail", "provide", "service", "layer", "defer", "errdefer", "scope", "fork", "race", "type", "test", "value", "args", "where", "field", "record", "union", "file", "required", "var", "when", "with", "and", "or", "not", "await", "async", "yield", "nameof", "extension", "partial", "get", "set", "init", "add", "remove", "global", "alias", "dynamic", "notnull", "unmanaged", "managed"];
    private static string Id(string name) => SyntaxFacts.GetKeywordKind(name) != SyntaxKind.None ? "@" + name : name;
    private static string Parameter(string name, int i) => name.Length == 0 ? "a" + i : s_words.Contains(name) || name.StartsWith("__") ? name + "_" : Id(name);
}
