using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace BSharp;

/// <summary>Evaluates a refinement predicate at compile time when its input is a constant.</summary>
internal static class ConstantPredicate
{
    /// <returns>null when the predicate uses something that cannot be evaluated here.</returns>
    public static bool? Holds(IMethodSymbol check, object value)
    {
        var syntax = SymbolFacts.Syntax(check);
        if (syntax is null || Models.For(syntax.SyntaxTree).GetOperation(syntax) is not IMethodBodyOperation { ExpressionBody: { } body }) return null;
        var e = body.Operations.FirstOrDefault() switch { IReturnOperation r => r.ReturnedValue, IExpressionStatementOperation s => s.Operation, _ => null };
        return e is null ? null : Eval(e, value) as bool?;
    }

    private static object? Eval(IOperation op, object x)
    {
        if (op.ConstantValue is { HasValue: true } c) return c.Value;
        switch (op)
        {
            case IParameterReferenceOperation: return x;
            case IParenthesizedOperation p: return Eval(p.Operand, x);
            case IConversionOperation v: return Number(Eval(v.Operand, x));
            case IPropertyReferenceOperation { Property.Name: "Length", Instance: { } s }: return Eval(s, x) is string text ? (decimal)System.Text.Encoding.UTF8.GetByteCount(text) : null;
            case IInvocationOperation { Instance: { } s, Arguments: [{ Value: { } a }] } i when Eval(s, x) is string t && Eval(a, x) is string u:
                return i.TargetMethod.Name switch
                {
                    "Contains" => t.Contains(u, StringComparison.Ordinal), "StartsWith" => t.StartsWith(u, StringComparison.Ordinal), "EndsWith" => t.EndsWith(u, StringComparison.Ordinal), _ => null,
                };
            case IUnaryOperation u:
                return (u.OperatorKind, Eval(u.Operand, x)) switch
                {
                    (UnaryOperatorKind.Not, bool b) => !b,
                    (UnaryOperatorKind.Minus, { } o) when Number(o) is decimal d => -d,
                    _ => null,
                };
            case IIsPatternOperation p when Number(Eval(p.Value, x)) is decimal d: return Matches(p.Pattern, d, x);
            case IBinaryOperation b:
                var l = Eval(b.LeftOperand, x);
                if (b.OperatorKind == BinaryOperatorKind.ConditionalAnd && l is false) return false;
                if (b.OperatorKind == BinaryOperatorKind.ConditionalOr && l is true) return true;
                var r = Eval(b.RightOperand, x);
                if (b.OperatorKind is BinaryOperatorKind.ConditionalAnd or BinaryOperatorKind.ConditionalOr) return r as bool?;
                if (l is null || r is null) return null;
                if (b.OperatorKind == BinaryOperatorKind.Equals && l is not decimal) return Same(l, r);
                if (b.OperatorKind == BinaryOperatorKind.NotEquals && l is not decimal) return !Same(l, r);
                return Number(l) is decimal m && Number(r) is decimal n ? Arithmetic(b.OperatorKind, m, n) : null;
        }
        return null;
    }

    private static bool? Matches(IPatternOperation p, decimal v, object x) => p switch
    {
        IConstantPatternOperation c => Number(Eval(c.Value, x)) is decimal d ? v == d : null,
        IRelationalPatternOperation r => Number(Eval(r.Value, x)) is decimal d ? (bool?)Arithmetic(r.OperatorKind, v, d) : null,
        INegatedPatternOperation n => !Matches(n.Pattern, v, x),
        IBinaryPatternOperation { OperatorKind: BinaryOperatorKind.And } b => Matches(b.LeftPattern, v, x) & Matches(b.RightPattern, v, x),
        IBinaryPatternOperation b => Matches(b.LeftPattern, v, x) | Matches(b.RightPattern, v, x),
        _ => null,
    };

    private static bool Same(object l, object r) => Number(l) is decimal m && Number(r) is decimal n ? m == n : l.Equals(r);

    private static object? Number(object? v) => v switch
    {
        sbyte or byte or short or ushort or int or uint or long or ulong => Convert.ToDecimal(v),
        char c => (decimal)c,
        double d when Math.Abs(d) < 1e27 => (decimal)d,
        float f when Math.Abs(f) < 1e27f => (decimal)f,
        double or float => null,
        _ => v,
    };

    private static object? Arithmetic(BinaryOperatorKind k, decimal a, decimal b)
    {
        try
        {
            return k switch
            {
                BinaryOperatorKind.Add => a + b, BinaryOperatorKind.Subtract => a - b, BinaryOperatorKind.Multiply => a * b,
                BinaryOperatorKind.Remainder when b != 0 => a % b,
                BinaryOperatorKind.Equals => a == b, BinaryOperatorKind.NotEquals => a != b, BinaryOperatorKind.LessThan => a < b,
                BinaryOperatorKind.LessThanOrEqual => a <= b, BinaryOperatorKind.GreaterThan => a > b, BinaryOperatorKind.GreaterThanOrEqual => a >= b,
                _ => null,
            };
        }
        catch (OverflowException) { return null; }
    }
}
