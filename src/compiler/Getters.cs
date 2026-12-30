using System.Runtime.CompilerServices;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

namespace BSharp;

/// <summary>
/// What a property gives: a borrow of what the object holds, as `Name => _name`, or a new value with an owner, as `Full => $"{First} {Last}"`.
/// The body decides. A property that a base class or an interface declares gives what the first declaration says, and there `[Owned]` asks for a new value.
/// </summary>
internal static class Getters
{
    private static readonly ConditionalWeakTable<IMethodSymbol, StrongBox<bool>> s_known = [];
    [ThreadStatic] private static HashSet<IMethodSymbol>? s_open;

    public static bool GivesOwned(IMethodSymbol getter)
    {
        getter = getter.OriginalDefinition;
        if (s_known.TryGetValue(getter, out var known)) return known.Value;
        var open = s_open ??= new(SymbolEqualityComparer.Default);
        // A property that reads itself says nothing new about itself.
        if (!open.Add(getter)) return false;
        bool owned;
        try { owned = Find(getter); }
        finally { open.Remove(getter); }
        // While another property is open, the answer may depend on it.
        if (open.Count == 0) s_known.AddOrUpdate(getter, new(owned));
        return owned;
    }

    private static bool Find(IMethodSymbol getter)
    {
        if (getter.AssociatedSymbol is not IPropertySymbol property) return false;
        var type = Ty.Of(getter.ReturnType);
        if (type.IsBorrow) return false;
        // There is no object to borrow from.
        if (property is { IsStatic: true, ContainingType.TypeKind: TypeKind.Interface }) return true;
        if (property.HasAttribute("OwnedAttribute")) return true;
        if (getter.OverriddenMethod is { } over) return GivesOwned(over);
        if (Declared(property) is { } declared) return GivesOwned(declared);
        if (type.IsCopy || getter.IsAbstract || getter.IsExtern || Body(getter) is not { } body) return false;
        return body.DescendantNodesAndSelf(n => n is not (AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax)).Any(n => n switch
        {
            ArrowExpressionClauseSyntax a when a == body => IsNew(a.Expression),
            ReturnStatementSyntax { Expression: { } e } => IsNew(e),
            _ => false,
        });
    }

    /// <summary>The property of a base class or interface that decides for this one.</summary>
    public static IPropertySymbol? DeclaredBy(IMethodSymbol getter)
    {
        var g = getter.OriginalDefinition;
        while (g.OverriddenMethod is { } o) g = o.OriginalDefinition;
        if (g.AssociatedSymbol is IPropertySymbol p && Declared(p) is { } d) g = d.OriginalDefinition;
        return SymbolEqualityComparer.Default.Equals(g, getter.OriginalDefinition) ? null : (IPropertySymbol?)g.AssociatedSymbol;
    }

    /// <summary>The getter of the interface that this one implements.</summary>
    private static IMethodSymbol? Declared(IPropertySymbol p)
    {
        if (p.ExplicitInterfaceImplementations is [var x, ..]) return x.GetMethod;
        if (p.ContainingType.TypeKind == TypeKind.Interface) return null;
        foreach (var i in p.ContainingType.AllInterfaces)
            foreach (var m in i.GetMembers(p.Name))
                if (m is IPropertySymbol { GetMethod: { } g } && SymbolEqualityComparer.Default.Equals(p.ContainingType.FindImplementationForInterfaceMember(m), p)) return g;
        return null;
    }

    private static SyntaxNode? Body(IMethodSymbol getter) => SymbolFacts.Syntax(getter) switch
    {
        AccessorDeclarationSyntax a => (SyntaxNode?)a.Body ?? a.ExpressionBody,
        ArrowExpressionClauseSyntax a => a,
        BasePropertyDeclarationSyntax p => (p as PropertyDeclarationSyntax)?.ExpressionBody ?? (p as IndexerDeclarationSyntax)?.ExpressionBody,
        _ => null,
    };

    private static bool IsNew(ExpressionSyntax e)
    {
        // Most getters read a field, which needs no binding.
        if (e is LiteralExpressionSyntax or ThisExpressionSyntax) return false;
        return Models.For(e.SyntaxTree).GetOperation(e) is { } op && IsNew(op, 0);
    }

    private static bool IsNew(IOperation op, int depth)
    {
        if (depth > 32 || op.ConstantValue.HasValue || op.Type is null || Ty.Of(op.Type) is { IsBorrow: true }) return false;
        switch (op)
        {
            case IParenthesizedOperation p: return IsNew(p.Operand, depth + 1);
            case IConditionalOperation { WhenFalse: { } f } c: return IsNew(c.WhenTrue, depth + 1) || IsNew(f, depth + 1);
            case ICoalesceOperation c: return IsNew(c.Value, depth + 1) || IsNew(c.WhenNull, depth + 1);
            case ISwitchExpressionOperation s: return s.Arms.Any(a => IsNew(a.Value, depth + 1));
            case IConditionalAccessOperation c: return IsNew(c.WhenNotNull, depth + 1);
            case IConversionOperation { OperatorMethod: null } c when c.Conversion.IsIdentity || c.Conversion.IsReference: return IsNew(c.Operand, depth + 1);
            case IPropertyReferenceOperation { Property.GetMethod: { } g }: return GivesOwned(g);
            case ILocalReferenceOperation { Local: { IsRef: false } local }:
                return SymbolFacts.Syntax(local) is VariableDeclaratorSyntax { Initializer.Value: { } v } && IsNew(v);
            default: return Lowering.Category(op) == Lowering.Cat.Own;
        }
    }
}
