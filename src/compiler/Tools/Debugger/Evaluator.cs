using System.Globalization;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace BSharp.Tools;

/// <summary>
/// Evaluates B# expressions by reading the program's memory: names, members, indexing, operators and patterns on cases.
/// It never runs code of the program, so an evaluation cannot change it. A property works when it is one such expression.
/// </summary>
internal sealed class Evaluator(Inspector inspector, Func<string, Value?> lookup)
{
    private int _depth;

    public Value Evaluate(string text)
    {
        var e = SyntaxFactory.ParseExpression(text, options: Frontend.ParseOptions, consumeFullText: true);
        if (e.GetDiagnostics().FirstOrDefault(d => d.Severity == DiagnosticSeverity.Error) is { } d) throw new DebugError(d.GetMessage(CultureInfo.InvariantCulture));
        return Eval(e);
    }

    private Value Eval(ExpressionSyntax e)
    {
        switch (e)
        {
            case ParenthesizedExpressionSyntax p: return Eval(p.Expression);
            case CheckedExpressionSyntax c: return Eval(c.Expression); // `move x` in a watch reads x
            case LiteralExpressionSyntax l: return Value.Of(l.Token.Value switch { char c => new Rune(c), int or uint or long or short or byte => Convert.ToInt64(l.Token.Value), float f => (double)f, var v => v });
            case ThisExpressionSyntax: return lookup("this") ?? throw new DebugError("there is no `this` here");
            case IdentifierNameSyntax n: return Name(n.Identifier.ValueText);
            case MemberAccessExpressionSyntax m: return Member(m);
            case ElementAccessExpressionSyntax { ArgumentList.Arguments: [var a] } x: 
                var indexed = Eval(x.Expression);
                return !indexed.IsConstant && inspector.Entries(indexed) is { } d ? Entry(d.Keys, d.Values, Eval(a.Expression)) : Index(indexed, Number(Eval(a.Expression)));
            case PrefixUnaryExpressionSyntax u: return Unary(u.OperatorToken.Text, Eval(u.Operand));
            case BinaryExpressionSyntax b: return Binary(b);
            case ConditionalExpressionSyntax c: return Eval(Truth(Eval(c.Condition)) ? c.WhenTrue : c.WhenFalse);
            case IsPatternExpressionSyntax p: return Value.Of(Matches(Eval(p.Expression), p.Pattern));
            case PostfixUnaryExpressionSyntax { OperatorToken.Text: "!" } s: return Eval(s.Operand);
            case CastExpressionSyntax c when c.Type is PredefinedTypeSyntax: return Cast(c.Type.ToString(), Eval(c.Expression));
            case InvocationExpressionSyntax: throw new DebugError("functions cannot be called while debugging");
            case AssignmentExpressionSyntax { OperatorToken.Text: "=" } a:
                var target = Eval(a.Left);
                inspector.Assign(target, inspector.Scalar(Eval(a.Right)));
                return target;
        }
        throw new DebugError($"`{e}` cannot be evaluated while debugging");
    }

    private Value Name(string name)
    {
        if (lookup(name) is { } v) return v;
        if (lookup("this") is { } self && TryMember(self, name) is { } m) return m;
        throw new DebugError($"`{name}` is not visible here");
    }

    private Value Member(MemberAccessExpressionSyntax m)
    {
        var name = m.Name.Identifier.ValueText;
        // Color.Red, Type.staticField
        if (m.Expression is IdentifierNameSyntax { Identifier.ValueText: var owner } && lookup(owner) is null && (lookup("this") is not { } self || TryMember(self, owner) is null))
        {
            foreach (var t in inspector.Info.Types.Values)
                if (t.Kind == "enum" && t.Name == owner && t.Values.FirstOrDefault(v => v.Value == name) is { Key: { } key }) return Value.Of(long.Parse(key, CultureInfo.InvariantCulture));
            if (lookup(owner + "." + name) is { } s) return s;
        }
        var target = Eval(m.Expression);
        return TryMember(target, name) ?? throw new DebugError($"`{inspector.TypeName(target)}` has no member `{name}` that can be read");
    }

    private Value? TryMember(Value target, string name)
    {
        if (target.IsConstant) return target.Constant is string s && name == "Length" ? Value.Of((long)Encoding.UTF8.GetByteCount(s)) : null;
        var v = inspector.Bare(target);
        if (v.Type!.Kind == "string") return name == "Length" ? Value.Of(LengthOf(v)) : null;
        if (v.Type.Kind == "array") return name == "Length" ? Value.Of(inspector.Sequence(v)!.Count) : null;
        if (v.Type.IsObject) v = inspector.Object(v) ?? throw new DebugError($"cannot read `{name}`: the value is null");
        if (v.Type!.Def == "System.Nullable") return name switch { "HasValue" => Value.Of(!inspector.IsNull(v)), "Value" => Field(v, "value"), _ => null };
        if (v.Type.Kind == "sum" && inspector.Case(v) is { } c && Field(c, name) is { } payload) return payload;
        if (Field(v, name) is { } f) return f;
        if (!v.Type.Getters.TryGetValue(name, out var getter)) return null;
        if (++_depth > 32) throw new DebugError($"`{name}` does not end");
        // The getter sees the object as `this` and nothing of the current function.
        var self = v.Type.IsObject ? target : v;
        try { return new Evaluator(inspector, n => n == "this" ? self : null) { _depth = _depth }.Evaluate(getter); }
        finally { _depth--; }
    }

    private long LengthOf(Value text) => Encoding.UTF8.GetByteCount(inspector.Text(text) ?? throw new DebugError("the string is null"));

    private static Value? Field(Value v, string name) => v.Type!.Fields.FirstOrDefault(f => f.Name == name) is { } f ? new Value(f.Type, v.Address + (ulong)f.Offset, f.Nullable) : null;

    private Value Entry(Inspector.Items keys, Inspector.Items values, Value key)
    {
        for (long i = 0; i < keys.Count; i++)
        {
            var k = inspector.Element(keys, i);
            if (IsText(k) ? IsText(key) && inspector.Text(k) == inspector.Text(key) : inspector.Scalar(k) is { } x ? x.Equals(inspector.Scalar(key)) : inspector.Show(k, 9) == inspector.Show(key, 9)) return inspector.Element(values, i);
        }
        throw new DebugError($"there is no key {inspector.Show(key)}");
    }

    private Value Index(Value target, long i)
    {
        if (target.IsConstant || inspector.Bare(target).Type!.Kind == "string")
        {
            var bytes = Encoding.UTF8.GetBytes(inspector.Text(target) ?? throw new DebugError("the string is null"));
            return i >= 0 && i < bytes.Length ? Value.Of((long)bytes[i]) : throw new DebugError($"index {i} is out of range for length {bytes.Length}");
        }
        if (inspector.Sequence(target) is not { } s) throw new DebugError($"`{inspector.TypeName(target)}` cannot be indexed while debugging");
        return i >= 0 && i < s.Count ? inspector.Element(s, i) : throw new DebugError($"index {i} is out of range for length {s.Count}");
    }

    // ---- operators ----

    private bool Truth(Value v) => inspector.Scalar(v) is bool b ? b : throw new DebugError("a condition must be a bool");
    private long Number(Value v) => inspector.Scalar(v) is long n ? n : throw new DebugError("an integer is needed here");

    private Value Unary(string op, Value v) => (op, inspector.Scalar(v)) switch
    {
        ("!", bool b) => Value.Of(!b),
        ("-", long n) => Value.Of(-n),
        ("-", double d) => Value.Of(-d),
        ("+", long or double) => v,
        ("~", long n) => Value.Of(~n),
        _ => throw new DebugError($"`{op}` does not apply to `{inspector.TypeName(v)}`"),
    };

    private Value Binary(BinaryExpressionSyntax b)
    {
        var op = b.OperatorToken.Text;
        if (op == "&&") return Value.Of(Truth(Eval(b.Left)) && Truth(Eval(b.Right)));
        if (op == "||") return Value.Of(Truth(Eval(b.Left)) || Truth(Eval(b.Right)));
        var left = Eval(b.Left);
        if (op == "is") return Value.Of(b.Right is LiteralExpressionSyntax { Token.Text: "null" } ? inspector.IsNull(left) : IsCase(left, b.Right));
        if (op == "??") return inspector.IsNull(left) ? Eval(b.Right) : left;
        var right = Eval(b.Right);
        if (op is "==" or "!=")
        {
            if (left is { IsConstant: true, Constant: null } || right is { IsConstant: true, Constant: null }) return Value.Of((inspector.IsNull(left) == inspector.IsNull(right)) == (op == "=="));
            if (IsText(left) && IsText(right)) return Value.Of((inspector.Text(left) == inspector.Text(right)) == (op == "=="));
        }
        if (op == "+" && (IsText(left) || IsText(right))) return Value.Of(Plain(left) + Plain(right));
        object? x = inspector.Scalar(left), y = inspector.Scalar(right);
        if (x is Rune r) x = (long)r.Value;
        if (y is Rune q) y = (long)q.Value;
        try
        {
            return Value.Of((x, y) switch
            {
                (bool p, bool s) => op switch { "==" => p == s, "!=" => p != s, "&" => p & s, "|" => p | s, "^" => p ^ s, _ => throw Bad() },
                (long p, long s) => op switch
                {
                    "+" => checked(p + s), "-" => checked(p - s), "*" => checked(p * s), "/" => p / s, "%" => p % s, "&" => p & s, "|" => p | s, "^" => p ^ s, "<<" => p << (int)s, ">>" => p >> (int)s,
                    "==" => p == s, "!=" => p != s, "<" => p < s, "<=" => p <= s, ">" => p > s, ">=" => p >= s, _ => throw Bad(),
                },
                (long or ulong or double, long or ulong or double) => (Convert.ToDouble(x), Convert.ToDouble(y)) is var (p, s) ? op switch
                {
                    "+" => p + s, "-" => p - s, "*" => p * s, "/" => p / s, "%" => p % s, "==" => p == s, "!=" => p != s, "<" => p < s, "<=" => p <= s, ">" => p > s, ">=" => p >= s, _ => throw Bad(),
                } : null,
                _ => throw Bad(),
            });
        }
        catch (DivideByZeroException) { throw new DebugError("division by zero"); }
        catch (OverflowException) { throw new DebugError("arithmetic overflow"); }
        DebugError Bad() => new($"`{op}` does not apply to `{inspector.TypeName(left)}` and `{inspector.TypeName(right)}`");
    }

    private bool IsText(Value v) => v.IsConstant ? v.Constant is string : inspector.Bare(v).Type!.Kind == "string";
    private string Plain(Value v) => IsText(v) ? inspector.Text(v) ?? "" : inspector.Scalar(v) is Rune r ? r.ToString() : inspector.Show(v);

    private Value Cast(string type, Value v)
    {
        var x = inspector.Scalar(v) switch { Rune r => r.Value, var o => o } ?? throw new DebugError($"`{inspector.TypeName(v)}` cannot be converted to {type}");
        return Value.Of(type switch
        {
            "double" or "float" => Convert.ToDouble(x),
            "char" => new Rune(Convert.ToInt32(x)),
            _ => x is double d ? (long)d : Convert.ToInt64(x),
        });
    }

    // ---- patterns ----

    private bool IsCase(Value v, SyntaxNode name)
    {
        v = inspector.Bare(v);
        var last = name.GetLastToken().ValueText;
        if (v.Type?.Kind == "sum") return inspector.Case(v)?.Type!.Name.Split('.')[^1] == last;
        if (v.Type?.IsObject == true) return inspector.Object(v)?.Type!.Name.Split('<')[0] == last;
        throw new DebugError($"`is {name}` does not apply to `{inspector.TypeName(v)}`");
    }

    private bool Matches(Value v, PatternSyntax pattern) => pattern switch
    {
        UnaryPatternSyntax u => !Matches(v, u.Pattern),
        ParenthesizedPatternSyntax p => Matches(v, p.Pattern),
        BinaryPatternSyntax b => b.OperatorToken.Text == "and" ? Matches(v, b.Left) && Matches(v, b.Right) : Matches(v, b.Left) || Matches(v, b.Right),
        ConstantPatternSyntax { Expression: LiteralExpressionSyntax { Token.Text: "null" } } => inspector.IsNull(v),
        ConstantPatternSyntax { Expression: NameSyntax n } => IsCase(v, n),
        ConstantPatternSyntax c => Equals(inspector.Scalar(v) ?? inspector.Text(v), inspector.Scalar(Eval(c.Expression))),
        TypePatternSyntax t => IsCase(v, t.Type),
        DiscardPatternSyntax or VarPatternSyntax => true,
        RecursivePatternSyntax { Type: { } t } r => IsCase(v, t) && (r.PositionalPatternClause is not { } ps || inspector.Case(inspector.Bare(v)) is { } c && ps.Subpatterns.Zip(c.Type!.Fields).All(x => Matches(new Value(x.Second.Type, c.Address + (ulong)x.Second.Offset), x.First.Pattern))),
        _ => throw new DebugError($"the pattern `{pattern}` cannot be evaluated while debugging"),
    };
}
