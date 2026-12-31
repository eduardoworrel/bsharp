using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace BSharp.Migrate;

/// <summary>What C# types mean for ownership.</summary>
internal static class Shapes
{
    /// <summary>B# copies these on its own.</summary>
    public static bool Copied(ITypeSymbol? t) => t switch
    {
        null => false,
        { TypeKind: TypeKind.Enum } => true,
        { SpecialType: >= SpecialType.System_Boolean and <= SpecialType.System_Double or SpecialType.System_Void } => true,
        ITypeParameterSymbol p => p.HasUnmanagedTypeConstraint,
        INamedTypeSymbol { IsValueType: true } n when Full(n) is "System.DateTime" or "System.TimeSpan" or "System.Guid" => true,
        INamedTypeSymbol { IsValueType: true } n => n.IsTupleType ? n.TupleElements.All(e => Copied(e.Type)) : n.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T ? Copied(n.TypeArguments[0]) : InSource(n) && Fields(n).All(f => Copied(f.Type)),
        _ => false,
    };

    /// <summary>A second copy cannot be told from the first: nothing in it ever changes, and it is not compared by identity.</summary>
    public static bool Immutable(ITypeSymbol? t) => Immutable(t, []);
    private static bool Immutable(ITypeSymbol? t, HashSet<ITypeSymbol> seen)
    {
        if (t is null) return false;
        if (Copied(t) || t.SpecialType == SpecialType.System_String) return true;
        if (t is not INamedTypeSymbol n || !seen.Add(t)) return t is INamedTypeSymbol && seen.Contains(t);
        if (n.IsTupleType) return n.TupleElements.All(e => Immutable(e.Type, seen));
        if (n.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T) return Immutable(n.TypeArguments[0], seen);
        if (!InSource(n)) return false;
        // The fields of a structure are copied by every assignment, so they may change.
        if (n.TypeKind == TypeKind.Struct) return Fields(n).All(f => Immutable(f.Type, seen));
        return n is { IsRecord: true, TypeKind: TypeKind.Class, IsAbstract: false } && n.BaseType!.SpecialType == SpecialType.System_Object
            && Fields(n).All(f => (f.IsReadOnly || f.AssociatedSymbol is IPropertySymbol { SetMethod: null or { IsInitOnly: true } }) && Immutable(f.Type, seen));
    }

    public static bool InSource(ISymbol s) => s.OriginalDefinition.DeclaringSyntaxReferences.Length > 0;
    public static IEnumerable<IFieldSymbol> Fields(INamedTypeSymbol t) => t.GetMembers().OfType<IFieldSymbol>().Where(f => !f.IsStatic && !f.IsConst);
    public static string Full(ISymbol s) => SymbolNames.Full(s);

    /// <summary>Whether `ToString()` says something other than the name of the type.</summary>
    public static bool HasText(ITypeSymbol t)
    {
        for (var b = t; b is { SpecialType: not (SpecialType.System_Object or SpecialType.System_ValueType) }; b = b.BaseType)
            if (b.GetMembers("ToString").OfType<IMethodSymbol>().Any(m => m.Parameters.IsEmpty && (!m.IsImplicitlyDeclared || b.IsRecord))) return true;
        return false;
    }

    public static bool Is(this ITypeSymbol? t, string full) => t is not null && Full(t) == full;
    public static bool Derives(ITypeSymbol? t, ITypeSymbol from)
    {
        for (; t != null; t = t.BaseType) if (SymbolEqualityComparer.Default.Equals(t, from)) return true;
        return false;
    }

    /// <summary>`Task&lt;T>` gives T, `Task` gives void; anything else gives null.</summary>
    public static ITypeSymbol? Awaited(ITypeSymbol? t, Compilation c) => t is INamedTypeSymbol n && Full(n) is "System.Threading.Tasks.Task" or "System.Threading.Tasks.ValueTask"
        ? ((INamedTypeSymbol)t).Arity == 1 ? ((INamedTypeSymbol)t).TypeArguments[0] : c.GetSpecialType(SpecialType.System_Void) : null;

    public static ExpressionSyntax Bare(ExpressionSyntax e)
    {
        while (true)
            switch (e)
            {
                case ParenthesizedExpressionSyntax p: e = p.Expression; break;
                case PostfixUnaryExpressionSyntax { RawKind: (int)Microsoft.CodeAnalysis.CSharp.SyntaxKind.SuppressNullableWarningExpression } x: e = x.Operand; break;
                default: return e;
            }
    }
}
