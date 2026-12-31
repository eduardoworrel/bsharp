using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace BSharp.Migrate;

// Places that turn a value into text, and arithmetic that C# lets wrap around.
internal sealed partial class Converter
{
    private readonly HashSet<SyntaxNode> _tight = [];
    /// <summary>Operations on whole numbers that would stop the program if they overflowed.</summary>
    public int Arithmetic { get; private set; }

    /// <summary>`e` is about to be written as text.</summary>
    private void Shown(ExpressionSyntax e, string? format = null)
    {
        if (Type(e) is not { } t) return;
        if (t.SpecialType == SpecialType.System_Boolean)
        {
            if (model.GetConstantValue(e) is { HasValue: true, Value: bool b }) { Edits.Replace(e, b ? "\"True\"" : "\"False\""); return; }
            bool loose = e is ConditionalExpressionSyntax or AssignmentExpressionSyntax;
            Edits.Before(e, loose ? "((" : "(");
            Edits.After(e, $"{(loose ? ")" : "")} ? \"True\" : \"False\")");
            _tight.Add(e);
            return;
        }
        if (Reads(t, format) is { } how) Check("text", e, how);
        else if (t is ITypeParameterSymbol || t.SpecialType == SpecialType.System_Object) Check("text-of-any", e, "text made from a value of any type: `true` is written `true` and not `True`, and lists show their items", mark: false);
        else if (format is { Length: > 0 } && char.ToUpperInvariant(format[0]) is 'C' or 'P' && format.Length <= 3 && Shapes.Copied(t) | t.SpecialType == SpecialType.System_Decimal)
            Check("text", e, $"the format `{format}` depends on the language of the machine in C#; B# always writes {(char.ToUpperInvariant(format[0]) == 'P' ? "`25.6%`, without a space" : "the same")}");
    }

    private static string? Reads(ITypeSymbol t, string? format)
    {
        if (t.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T) return ((INamedTypeSymbol)t).TypeArguments[0].SpecialType == SpecialType.System_Boolean ? "`true` and `false` are written in lower case; C# writes `True` and `False`" : null;
        if (t.Is("System.TimeSpan")) return "B# writes `5400s`, and C# writes `01:30:00`";
        if (t is INamedTypeSymbol { IsTupleType: true } tuple) return tuple.TupleElements.Any(x => x.Type.SpecialType == SpecialType.System_Boolean) ? "`true` and `false` are written in lower case; C# writes `True` and `False`" : null;
        if (IsCollection(t)) return "B# writes the items; C# writes the name of the type";
        if (t.Is("System.DateTime") && format is null) return "B# writes `2026-12-31T10:20:30`; C# follows the language of the machine";
        for (var b = t; b != null; b = b.BaseType) if (b.Is("System.Exception")) return Shapes.HasText(t) && Shapes.InSource(t) ? null : "B# writes only the message; C# also writes the type and the stack";
        if (t is INamedTypeSymbol { TypeKind: TypeKind.Class or TypeKind.Struct or TypeKind.Interface } n && Shapes.InSource(n) && !Shapes.HasText(n) && (n.ContainingType != null || !n.ContainingNamespace.IsGlobalNamespace || n.TypeKind == TypeKind.Interface || n.Arity > 0))
            return n.TypeKind == TypeKind.Interface ? null : $"`{n.Name}` has no `ToString`: B# writes `{n.Name}` and C# writes `{n.ToDisplayString()}`";
        return null;
    }

    public override void VisitInterpolation(InterpolationSyntax n)
    {
        Shown(n.Expression, n.FormatClause?.FormatStringToken.ValueText);
        base.VisitInterpolation(n);
    }

    // ---- operators ----

    private static bool Whole(ITypeSymbol? t) => t?.SpecialType is >= SpecialType.System_SByte and <= SpecialType.System_UInt64;
    private static bool Unsigned(ITypeSymbol? t) => t?.SpecialType is SpecialType.System_UInt32 or SpecialType.System_UInt64;
    private static bool Adds(SyntaxNode n) => n.Kind() is SyntaxKind.AddExpression or SyntaxKind.SubtractExpression or SyntaxKind.MultiplyExpression or SyntaxKind.AddAssignmentExpression or SyntaxKind.SubtractAssignmentExpression or SyntaxKind.MultiplyAssignmentExpression;

    private readonly HashSet<SyntaxNode> _wrapped = [];
    /// <summary>Whether the code around a node already says what to do about overflow.</summary>
    private bool Settled(SyntaxNode n)
    {
        if (isChecked) return true;
        for (SyntaxNode? p = n; p != null; p = p.Parent) if (p is CheckedExpressionSyntax or CheckedStatementSyntax || _wrapped.Contains(p)) return true;
        return false;
    }

    /// <summary>Numbers that are meant to wrap around: without a sign, or a variable that is multiplied by a constant again and again.</summary>
    private bool Wraps(ExpressionSyntax e)
    {
        if (!Adds(e) || !Whole(Type(e)) || model.GetConstantValue(e).HasValue) return false;
        if (Unsigned(Type(e))) return true;
        return e is BinaryExpressionSyntax && e.FirstAncestorOrSelf<AssignmentExpressionSyntax>() is { Left: IdentifierNameSyntax v } a && a.Right.Span.Contains(e.Span)
            && a.Right.DescendantNodesAndSelf().OfType<BinaryExpressionSyntax>().Any(m => m.IsKind(SyntaxKind.MultiplyExpression) && (Same(m.Left, v) && Constant(m.Right) || Same(m.Right, v) && Constant(m.Left)));
        bool Same(ExpressionSyntax x, IdentifierNameSyntax v) => Shapes.Bare(x) is IdentifierNameSyntax i && i.Identifier.ValueText == v.Identifier.ValueText;
        bool Constant(ExpressionSyntax x) => model.GetConstantValue(x).HasValue;
    }

    private void Number(ExpressionSyntax e)
    {
        if (!Adds(e) || !Whole(Type(e)) || model.GetConstantValue(e).HasValue || Settled(e)) return;
        if (!Wraps(e)) { Arithmetic++; return; }
        SyntaxNode around = e;
        if (e.FirstAncestorOrSelf<AssignmentExpressionSyntax>() is { Parent: ExpressionStatementSyntax s } && (e is AssignmentExpressionSyntax || !e.Ancestors().TakeWhile(x => x != s).Any(x => x is AnonymousFunctionExpressionSyntax))) around = s;
        _wrapped.Add(around);
        Edits.Before(around, around is StatementSyntax ? "unchecked { " : "unchecked(");
        Edits.After(around, around is StatementSyntax ? " }" : ")");
    }

    public override void VisitBinaryExpression(BinaryExpressionSyntax n)
    {
        if (n.IsKind(SyntaxKind.AddExpression) && Type(n)?.SpecialType == SpecialType.System_String)
        {
            if (Type(n.Left)?.SpecialType != SpecialType.System_String) Shown(n.Left);
            if (Type(n.Right)?.SpecialType != SpecialType.System_String) Shown(n.Right);
        }
        else Number(n);
        if (n.Kind() is SyntaxKind.EqualsExpression or SyntaxKind.NotEqualsExpression && IsCollection(Type(n.Left)) && IsCollection(Type(n.Right)))
            Decide("equality", n, "`==` compares the items in B#, and asks in C# whether both are the same object", "say what you want: `==` for the items, or compare an identifier");
        base.VisitBinaryExpression(n);
    }

    public override void VisitAssignmentExpression(AssignmentExpressionSyntax n)
    {
        if (Symbol(n.Left) is IEventSymbol) { Decide("event", n, "B# has no events", "keep a `List<Action<T>>` and call each one"); return; }
        if (Type(n.Left)?.TypeKind == TypeKind.Delegate && n.Kind() is SyntaxKind.AddAssignmentExpression or SyntaxKind.SubtractAssignmentExpression) { Decide("event", n, "functions cannot be added together in B#", "keep a `List<Action<T>>` and call each one"); return; }
        if (n.IsKind(SyntaxKind.AddAssignmentExpression) && Type(n.Left)?.SpecialType == SpecialType.System_String && Type(n.Right)?.SpecialType != SpecialType.System_String) Shown(n.Right);
        if (Symbol(n.Left) is IPropertySymbol { Name: "Length" } length && length.ContainingType.Is("System.Text.StringBuilder") && n.Left is MemberAccessExpressionSyntax { Expression: var builder } && n.Parent is ExpressionStatementSyntax)
        {
            Positions(n.Left);
            if (n.IsKind(SyntaxKind.SimpleAssignmentExpression)) Edits.Replace(n, builder.Span, ".Truncate(", n.Right.Span, ")");
            else Edits.Replace(n, builder.Span, ".Truncate(", builder.Span, ".Length ", n.OperatorToken.Text[..^1], " ", n.Right.Span, ")");
            Visit(n.Right);
            return;
        }
        if (n.IsKind(SyntaxKind.SimpleAssignmentExpression) && Symbol(n.Left) is var name && (name is ILocalSymbol l && facts.MutLocal.Contains(l) || name is IParameterSymbol { RefKind: RefKind.None } p && facts.Mut(p)))
        {
            // `c = mut c.Next` goes on to another place; `c = new …` would put something in the place that the name stands for.
            if (name is ILocalSymbol && facts.IsPlace(n.Right)) Edits.Before(n.Right, "mut ");
            else Decide("ownership", n, $"`{name.Name}` stands here for a place that belongs to somebody else, and this would put another value in that place; in C# only the variable changes", "use another variable for the new value");
        }
        Order(n);
        Number(n);
        base.VisitAssignmentExpression(n);
    }

    public override void VisitPostfixUnaryExpression(PostfixUnaryExpressionSyntax n) { if (Whole(Type(n.Operand)) && !Settled(n)) Arithmetic++; base.VisitPostfixUnaryExpression(n); }

    public override void VisitCastExpression(CastExpressionSyntax n)
    {
        // C# cuts off what does not fit; B# would end the program.
        if (Whole(Type(n)) && Type(n.Expression) is { } from && Whole(from) && !model.GetConstantValue(n).HasValue && !Settled(n) && !Fits(from.SpecialType, Type(n)!.SpecialType))
        {
            _wrapped.Add(n);
            Edits.Before(n, "unchecked(");
            Edits.After(n, ")");
        }
        else if (Whole(Type(n)) && Type(n.Expression)?.SpecialType is SpecialType.System_Double or SpecialType.System_Single or SpecialType.System_Decimal && !model.GetConstantValue(n).HasValue && !Settled(n)) Arithmetic++;
        base.VisitCastExpression(n);
    }

    private static bool Fits(SpecialType from, SpecialType to)
    {
        static (int Bits, bool Signed) Of(SpecialType t) => t switch
        {
            SpecialType.System_SByte => (8, true), SpecialType.System_Byte => (8, false), SpecialType.System_Int16 => (16, true), SpecialType.System_UInt16 => (16, false),
            SpecialType.System_Int32 => (32, true), SpecialType.System_UInt32 => (32, false), SpecialType.System_Int64 => (64, true), _ => (64, false),
        };
        var (a, b) = (Of(from), Of(to));
        return a.Signed == b.Signed ? a.Bits <= b.Bits : !a.Signed && a.Bits < b.Bits;
    }

    public override void VisitElementAccessExpression(ElementAccessExpressionSyntax n)
    {
        if (Type(n.Expression)?.SpecialType == SpecialType.System_String && Type(n)?.SpecialType == SpecialType.System_Char)
        {
            Positions(n);
            // A byte can be compared with a letter of ASCII as it is.
            var other = n.Parent is BinaryExpressionSyntax b && b.Kind() is SyntaxKind.EqualsExpression or SyntaxKind.NotEqualsExpression or SyntaxKind.LessThanExpression or SyntaxKind.LessThanOrEqualExpression or SyntaxKind.GreaterThanExpression or SyntaxKind.GreaterThanOrEqualExpression
                ? ((BinaryExpressionSyntax)n.Parent).Left == n ? ((BinaryExpressionSyntax)n.Parent).Right : ((BinaryExpressionSyntax)n.Parent).Left : null;
            if (other is null || model.GetConstantValue(other) is not { HasValue: true, Value: < '\u0080' })
            {
                bool tight = n.Parent is MemberAccessExpressionSyntax or ConditionalAccessExpressionSyntax;
                Edits.Before(n, tight ? "((char)" : "(char)");
                if (tight) Edits.After(n, ")");
            }
        }
        base.VisitElementAccessExpression(n);
    }

    /// <summary>C# works out the place on the left before the value on the right, and B# after.</summary>
    private void Order(AssignmentExpressionSyntax n)
    {
        bool plain = n.IsKind(SyntaxKind.SimpleAssignmentExpression);
        if (plain && Shapes.Bare(n.Left) is IdentifierNameSyntax) return;
        var (left, right) = (Of(n.Left), Of(n.Right));
        if (left.Written.Overlaps(right.Read) || right.Written.Overlaps(left.Read) || left.Calls && (right.Calls || right.Read.Any(s => s is IFieldSymbol or IPropertySymbol)) || right.Changes && left.Read.Any(s => s is IFieldSymbol or IPropertySymbol && (!plain || Index(s))))
            Check("order-of-work", n, "B# works out the right side before the place on the left, and C# after it: here that can change the result", "keep the left index, or the value, in a variable first");

        bool Index(ISymbol s) => n.Left.DescendantNodes().OfType<BracketedArgumentListSyntax>().SelectMany(a => a.DescendantNodes().OfType<SimpleNameSyntax>()).Any(x => SymbolEqualityComparer.Default.Equals(Symbol(x), s));
        (HashSet<ISymbol> Read, HashSet<ISymbol> Written, bool Calls, bool Changes) Of(ExpressionSyntax e)
        {
            var (read, written, calls, changes) = (new HashSet<ISymbol>(SymbolEqualityComparer.Default), new HashSet<ISymbol>(SymbolEqualityComparer.Default), false, false);
            foreach (var x in e.DescendantNodesAndSelf(x => x is not AnonymousFunctionExpressionSyntax))
                switch (x)
                {
                    case SimpleNameSyntax when Symbol(x) is ILocalSymbol or IParameterSymbol or IFieldSymbol { IsConst: false } or IPropertySymbol: read.Add(Symbol(x)!); break;
                    case AssignmentExpressionSyntax a: Write(a.Left); break;
                    case PostfixUnaryExpressionSyntax { RawKind: (int)SyntaxKind.PostIncrementExpression or (int)SyntaxKind.PostDecrementExpression } u: Write(u.Operand); break;
                    case PrefixUnaryExpressionSyntax { RawKind: (int)SyntaxKind.PreIncrementExpression or (int)SyntaxKind.PreDecrementExpression } u: Write(u.Operand); break;
                    case ArgumentSyntax { RefKindKeyword.RawKind: not 0 } r: Write(r.Expression); break;
                    case InvocationExpressionSyntax i when Symbol(i) is IMethodSymbol m && (Shapes.InSource(m) || m.MethodKind == MethodKind.DelegateInvoke || Library.IsMut(m) || Shapes.Full(m.ContainingType) == "System.Console"):
                        calls = true;
                        changes |= m.MethodKind == MethodKind.DelegateInvoke || facts.Mutates(m) || m.Parameters.Any(facts.Mut);
                        break;
                }
            return (read, written, calls, changes);
            void Write(ExpressionSyntax place) { if (Symbol(place) is { } s) written.Add(s); }
        }
    }

    private void Positions(SyntaxNode at)
    {
        // Whether a text is empty, or has something in it, does not depend on what is counted.
        if (at.Parent is BinaryExpressionSyntax b && (model.GetConstantValue(b.Left == at ? b.Right : b.Left) is { HasValue: true, Value: 0 or -1 } || at.ToString().EndsWith(".Length") is false && at is InvocationExpressionSyntax && model.GetConstantValue(b.Right) is { HasValue: true, Value: 0 or -1 })) return;
        if (at is MemberAccessExpressionSyntax { Expression: var text } && model.GetConstantValue(text) is { HasValue: true, Value: string s } && s.All(char.IsAscii)) return;
        Check("positions", at, "positions and lengths of text count bytes, so letters outside ASCII count more than once");
    }
}
