using System.Collections.Immutable;
using System.Globalization;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace BSharp;

/// <summary>
/// Proves refinements. A walk over the graph keeps, for each variable, the numbers it may hold and the conditions known to be true of it;
/// comparisons and calls to the refinement's `Check` narrow them on each side of a branch. An implicit conversion to a refined type compiles
/// only when its condition is proved. An explicit one is checked while the program runs, unless it can never succeed.
/// </summary>
public sealed class Refinements
{
    // ---- values ----

    /// <summary>The numbers between two ends. No end: unknown, and for a floating-point number it may also not be a number.</summary>
    private readonly record struct Range(decimal? Lo, decimal? Hi, bool LoOpen = false, bool HiOpen = false)
    {
        public static readonly Range All = new(null, null);
        public static Range Of(decimal v) => new(v, v);
        public bool IsAll => Lo is null && Hi is null;
        public bool IsEmpty => Lo > Hi || Lo == Hi && Lo is not null && (LoOpen || HiOpen);
        public decimal? Single => Lo == Hi && !LoOpen && !HiOpen ? Lo : null;
        public Range And(Range o)
        {
            var (lo, lop) = Lo is null || o.Lo > Lo ? (o.Lo, o.LoOpen) : (Lo, Lo == o.Lo ? LoOpen || o.LoOpen : LoOpen);
            var (hi, hop) = Hi is null || o.Hi < Hi ? (o.Hi, o.HiOpen) : (Hi, Hi == o.Hi ? HiOpen || o.HiOpen : HiOpen);
            return new(lo, hi, lop, hop);
        }
        public Range Or(Range o)
        {
            var (lo, lop) = Lo is null || o.Lo is null ? (null, false) : Lo < o.Lo ? (Lo, LoOpen) : Lo > o.Lo ? (o.Lo, o.LoOpen) : (Lo, LoOpen && o.LoOpen);
            var (hi, hop) = Hi is null || o.Hi is null ? (null, false) : Hi > o.Hi ? (Hi, HiOpen) : Hi < o.Hi ? (o.Hi, o.HiOpen) : (Hi, HiOpen && o.HiOpen);
            return new(lo, hi, lop, hop);
        }
        public bool Within(Range o) => (o.Lo is null || Lo > o.Lo || Lo == o.Lo && (LoOpen || !o.LoOpen)) && (o.Hi is null || Hi < o.Hi || Hi == o.Hi && (HiOpen || !o.HiOpen));
    }

    private static Range TypeRange(Ty t) => t.Bare switch
    {
        { Kind: TyKind.Int, Signed: true, Bits: var b } => new(-(decimal)Math.Pow(2, b - 1), b == 64 ? long.MaxValue : (1L << b - 1) - 1),
        { Kind: TyKind.Int, Bits: var b } => new(0, b == 64 ? ulong.MaxValue : (1UL << b) - 1),
        { Kind: TyKind.Char } => new(0, 0x10FFFF),
        _ => Range.All,
    };

    private static bool Tracked(Ty t) => t.Bare.Kind is TyKind.Int or TyKind.Char or TyKind.Float or TyKind.String or TyKind.Bool || Refined(t);
    private static bool Refined(Ty t) => t.Bare is { Kind: TyKind.Struct, Def: { } d } && d.IsRefinement();

    private static decimal? Number(object? v)
    {
        switch (v)
        {
            case sbyte or byte or short or ushort or int or uint or long or ulong: return Convert.ToDecimal(v, CultureInfo.InvariantCulture);
            case char c: return c;
            case float f: v = (double)f; break;
        }
        // Only numbers that both forms hold exactly, so that two different ones never look the same.
        return v is double d && Math.Abs(d) < 1e15 && (decimal)d is var m && (double)m == d ? m : null;
    }

    private static Range Arithmetic(string op, Range a, Range b)
    {
        try
        {
            switch (op)
            {
                case "+": return new(a.Lo + b.Lo, a.Hi + b.Hi);
                case "-": return new(a.Lo - b.Hi, a.Hi - b.Lo);
                case "*" when a is { Lo: { } p, Hi: { } q } && b is { Lo: { } r, Hi: { } s }:
                    var all = new[] { p * r, p * s, q * r, q * s };
                    return new(all.Min(), all.Max());
                case "/" when a is { Lo: { } p, Hi: { } q } && b is { Lo: > 0 and var r, Hi: { } s }:
                    var some = new[] { p / r, p / s, q / r, q / s };
                    return new(decimal.Truncate(some.Min()), decimal.Truncate(some.Max()));
                case "%" when a is { Lo: { } p, Hi: { } q } && b is { Lo: { } r, Hi: { } s }:
                    var most = Math.Max(Math.Abs(r), Math.Abs(s)) - 1;
                    return new(p >= 0 ? 0 : Math.Max(p, -most), q <= 0 ? 0 : Math.Min(q, most));
                case "&" when b.Lo >= 0 || a.Lo >= 0:
                    return new(0, b.Lo >= 0 && a.Lo >= 0 ? Math.Min(a.Hi ?? decimal.MaxValue, b.Hi ?? decimal.MaxValue) : b.Lo >= 0 ? b.Hi : a.Hi);
                case ">>" when a is { Lo: { } p, Hi: { } q } && b.Single is >= 0 and < 64 and { } by:
                    var over = (decimal)(1UL << (int)by);
                    return new(decimal.Floor(p / over), decimal.Floor(q / over));
            }
        }
        catch (OverflowException) { }
        return Range.All;
    }

    private static bool? Compare(string op, Range a, Range b)
    {
        // Below, at most, for sure.
        bool less = a.Hi < b.Lo || a.Hi == b.Lo && a.Hi is not null && (a.HiOpen || b.LoOpen), more = b.Hi < a.Lo || b.Hi == a.Lo && b.Hi is not null && (b.HiOpen || a.LoOpen);
        bool most = a.Hi <= b.Lo, least = b.Hi <= a.Lo;
        return op switch
        {
            "<" => less ? true : least ? false : null,
            "<=" => most ? true : more ? false : null,
            ">" => more ? true : most ? false : null,
            ">=" => least ? true : less ? false : null,
            "==" => less || more ? false : a.Single is { } x && a.Single == b.Single ? true : null,
            _ => less || more ? true : a.Single is { } x && a.Single == b.Single ? false : null,
        };
    }

    private static string Opposite(string op) => op switch { "<" => ">=", "<=" => ">", ">" => "<=", ">=" => "<", "==" => "!=", _ => "==" };
    private static string Mirror(string op) => op switch { "<" => ">", "<=" => ">=", ">" => "<", ">=" => "<=", _ => op };

    // ---- state ----

    /// <summary>What a true or false variable says about another.</summary>
    private abstract record Cond;
    private sealed record Comparison(string Op, string? A, Range Ra, string? B, Range Rb, bool Real) : Cond;
    private sealed record Fact(string Key, string Text) : Cond;
    private sealed record Checked(string Key, IMethodSymbol Check) : Cond;
    private sealed record Not(Cond Of) : Cond;

    // Keys name places: `3.name` is a field of local 3, `^` marks a step into an object or through a reference, `#` is the length of a text or an array.
    private sealed record State(ImmutableDictionary<string, Range> Ranges, ImmutableDictionary<string, ImmutableHashSet<string>> Facts, ImmutableDictionary<string, object> Constants,
        ImmutableDictionary<string, string> Same, ImmutableDictionary<int, Cond> Conds)
    {
        public static readonly State Empty = new(ImmutableDictionary<string, Range>.Empty, ImmutableDictionary<string, ImmutableHashSet<string>>.Empty, ImmutableDictionary<string, object>.Empty,
            ImmutableDictionary<string, string>.Empty, ImmutableDictionary<int, Cond>.Empty);
    }

    private readonly MirBody _b;
    private readonly List<Diag> _diags;
    private readonly HashSet<int> _borrowed = [];
    private readonly SortedSet<decimal> _steps = [0, 1, -1];
    private State _s = State.Empty;
    private bool _reporting;

    private Refinements(MirBody b, List<Diag> diags) { _b = b; _diags = diags; }

    public static void Check(MirBody body, List<Diag> diags)
    {
        if (body.Blocks.Any(b => b.Stmts.Any(s => s is SRefine))) new Refinements(body, diags).Run();
        foreach (var c in body.Closures.Concat(body.Functions)) Check(c, diags);
    }

    private static string? Key(MirBody b, Place p)
    {
        if (p.Static != null) return null;
        var k = p.Local.ToString(CultureInfo.InvariantCulture);
        var cur = b.Locals[p.Local].Ty;
        foreach (var x in p.Projs)
        {
            if (x.Kind == ProjKind.Index) return null;
            k += (cur.Bare.IsObject || x.Kind is ProjKind.Deref or ProjKind.Capture ? "^" : "") + x.Kind switch { ProjKind.Field => "." + x.Name, ProjKind.Case => ".case" + x.Index, ProjKind.Capture => ".c" + x.Index, _ => ".*" };
            cur = x.Ty;
        }
        return k;
    }
    private string? Key(Place p) => Key(_b, p);

    private static bool Below(string key, string of) => key.StartsWith(of, StringComparison.Ordinal) && (key.Length == of.Length || key[of.Length] is '.' or '^' or '#');

    private void Forget(Func<string, bool> gone)
    {
        var s = _s;
        foreach (var k in s.Ranges.Keys) if (gone(k)) s = s with { Ranges = s.Ranges.Remove(k) };
        foreach (var k in s.Facts.Keys) if (gone(k)) s = s with { Facts = s.Facts.Remove(k) };
        foreach (var k in s.Constants.Keys) if (gone(k)) s = s with { Constants = s.Constants.Remove(k) };
        foreach (var (k, o) in s.Same) if (gone(k) || gone(o)) s = s with { Same = s.Same.Remove(k) };
        foreach (var (k, c) in s.Conds) if (gone(k.ToString(CultureInfo.InvariantCulture)) || Mentions(c)) s = s with { Conds = s.Conds.Remove(k) };
        _s = s;
        bool Mentions(Cond c) => c switch { Comparison x => x.A is { } a && gone(a) || x.B is { } b && gone(b), Fact f => gone(f.Key), Checked f => gone(f.Key), Not n => Mentions(n.Of), _ => true };
    }

    private Range RangeOf(string key, Ty? t) => _s.Ranges.TryGetValue(key, out var r) ? r : key[^1] == '#' ? new(0, int.MaxValue) : t is null ? Range.All : TypeRange(t);

    private string Root(string key) => _s.Same.GetValueOrDefault(key, key);

    /// <summary>Everything known to be equal to the key, itself included.</summary>
    private List<string> Equals(string key)
    {
        var root = Root(key);
        var l = new List<string> { root };
        foreach (var (k, o) in _s.Same) if (o == root) l.Add(k);
        return l;
    }

    private bool Narrow(string key, Range to, Ty? t)
    {
        foreach (var k in Equals(key))
        {
            var r = RangeOf(k, t).And(to);
            if (r.IsEmpty) return false;
            _s = _s with { Ranges = _s.Ranges.SetItem(k, r) };
        }
        return true;
    }

    private void Know(string key, string text)
    {
        foreach (var k in Equals(key)) _s = _s with { Facts = _s.Facts.SetItem(k, (_s.Facts.GetValueOrDefault(k) ?? []).Add(text)) };
    }

    // ---- predicates ----

    private static IOperation? Predicate(IMethodSymbol check)
    {
        var syntax = SymbolFacts.Syntax(check);
        if (syntax is null || Models.For(syntax.SyntaxTree).GetOperation(syntax) is not IMethodBodyOperation { ExpressionBody: { } body }) return null;
        return body.Operations.FirstOrDefault() switch { IReturnOperation r => r.ReturnedValue, IExpressionStatementOperation s => s.Operation, _ => null };
    }

    private static IMethodSymbol CheckOf(Ty refined) => refined.Bare.Def!.GetMembers("Check").OfType<IMethodSymbol>().First();

    private static IOperation Bare(IOperation op) => op switch { IParenthesizedOperation p => Bare(p.Operand), IConversionOperation { OperatorMethod: null } c => Bare(c.Operand), _ => op };
    private static bool IsLength(IOperation op) => op is IPropertyReferenceOperation { Property.Name: "Length", Instance: { } i } && Bare(i) is IParameterReferenceOperation;
    private static string Name(BinaryOperatorKind k) => k switch
    {
        BinaryOperatorKind.LessThan => "<", BinaryOperatorKind.LessThanOrEqual => "<=", BinaryOperatorKind.GreaterThan => ">", BinaryOperatorKind.GreaterThanOrEqual => ">=",
        BinaryOperatorKind.Equals => "==", BinaryOperatorKind.NotEquals => "!=", BinaryOperatorKind.Add => "+", BinaryOperatorKind.Subtract => "-", BinaryOperatorKind.Multiply => "*",
        BinaryOperatorKind.Divide => "/", BinaryOperatorKind.Remainder => "%", BinaryOperatorKind.And => "&", BinaryOperatorKind.RightShift => ">>", _ => "",
    };
    private static bool Compares(string op) => op is "<" or "<=" or ">" or ">=" or "==" or "!=";

    /// <summary>A call as text, the same whether it is written in a predicate or in the program: `$` is the value it is about.</summary>
    private static string? CallText(IInvocationOperation i)
    {
        var parts = new List<string> { Ty.SymbolId(i.TargetMethod.OriginalDefinition).ToString(CultureInfo.InvariantCulture) };
        foreach (var a in i.Arguments.OrderBy(a => a.Parameter?.Ordinal).Select(a => a.Value).Prepend(i.Instance))
        {
            if (a is null) continue;
            if (Bare(a) is IParameterReferenceOperation) parts.Add("$");
            else if (a.ConstantValue is { HasValue: true, Value: var v }) parts.Add(Constant(v));
            else return null;
        }
        return string.Join('|', parts);
    }
    private static string Constant(object? v) => v is null ? "null" : v is string s ? "\"" + s : Convert.ToString(v, CultureInfo.InvariantCulture)!;

    private Range Value(IOperation op, string key, Ty t)
    {
        op = Bare(op);
        if (op.ConstantValue is { HasValue: true, Value: var v }) return Number(v) is { } n ? Range.Of(n) : Range.All;
        return op switch
        {
            IParameterReferenceOperation => RangeOf(key, t),
            _ when IsLength(op) => RangeOf(key + "#", Ty.I32).And(new(0, null)),
            IUnaryOperation { OperatorKind: UnaryOperatorKind.Minus } u => Arithmetic("-", Range.Of(0), Value(u.Operand, key, t)),
            // Floating-point results are rounded, so only whole numbers are followed through sums.
            IBinaryOperation b when Ty.Of(b.Type).Kind == TyKind.Int => Arithmetic(Name(b.OperatorKind), Value(b.LeftOperand, key, t), Value(b.RightOperand, key, t)) is var r && r.Within(TypeRange(Ty.Of(b.Type))) && !r.IsAll ? r : TypeRange(Ty.Of(b.Type)),
            _ => op.Type is { } ot ? TypeRange(Ty.Of(ot)) : Range.All,
        };
    }

    /// <summary>Whether the predicate is always true, never true, or neither, for what is known of the value.</summary>
    private bool? Holds(IOperation op, string key, Ty t)
    {
        op = Bare(op);
        switch (op)
        {
            case { ConstantValue: { HasValue: true, Value: bool c } }: return c;
            case IUnaryOperation { OperatorKind: UnaryOperatorKind.Not } u: return !Holds(u.Operand, key, t);
            case IBinaryOperation { OperatorKind: BinaryOperatorKind.ConditionalAnd or BinaryOperatorKind.And } b: return Both(Holds(b.LeftOperand, key, t), Holds(b.RightOperand, key, t));
            case IBinaryOperation { OperatorKind: BinaryOperatorKind.ConditionalOr or BinaryOperatorKind.Or } b: return !Both(!Holds(b.LeftOperand, key, t), !Holds(b.RightOperand, key, t));
            case IBinaryOperation b when Compares(Name(b.OperatorKind)): return Compare(Name(b.OperatorKind), Value(b.LeftOperand, key, t), Value(b.RightOperand, key, t));
            case IIsPatternOperation p: return Matches(p.Pattern, Value(p.Value, key, t));
            case IInvocationOperation i when CallText(i) is { } text && _s.Facts.TryGetValue(key, out var facts): return facts.Contains(text) ? true : facts.Contains("!" + text) ? false : null;
        }
        return null;
    }
    private static bool? Both(bool? a, bool? b) => a == false || b == false ? false : a == true && b == true ? true : null;

    private static bool? Matches(IPatternOperation p, Range v) => p switch
    {
        IConstantPatternOperation { Value.ConstantValue: { HasValue: true, Value: var c } } when Number(c) is { } n => Compare("==", v, Range.Of(n)),
        IRelationalPatternOperation { Value.ConstantValue: { HasValue: true, Value: var c } } r when Number(c) is { } n => Compare(Name(r.OperatorKind), v, Range.Of(n)),
        INegatedPatternOperation n => !Matches(n.Pattern, v),
        IBinaryPatternOperation { OperatorKind: BinaryOperatorKind.And } b => Both(Matches(b.LeftPattern, v), Matches(b.RightPattern, v)),
        IBinaryPatternOperation b => !Both(!Matches(b.LeftPattern, v), !Matches(b.RightPattern, v)),
        _ => null,
    };

    /// <summary>Learns what a predicate that came out true, or false, says about the value.</summary>
    private void Learn(IOperation op, string key, Ty t, bool truth)
    {
        op = Bare(op);
        bool real = t.Bare.Kind == TyKind.Float;
        void Is(IOperation what, string cmp, decimal n)
        {
            if (!truth) { if (real && cmp != "!=") return; cmp = Opposite(cmp); }
            if (Bare(what) is IParameterReferenceOperation) Narrow(key, Bound(cmp, n, real, RangeOf(key, t)), t);
            else if (IsLength(Bare(what))) Narrow(key + "#", Bound(cmp, n, false, RangeOf(key + "#", Ty.I32)), Ty.I32);
        }
        void Pattern(IOperation what, IPatternOperation p, bool yes)
        {
            switch (p)
            {
                case INegatedPatternOperation n: Pattern(what, n.Pattern, !yes); break;
                case IBinaryPatternOperation b when b.OperatorKind == BinaryOperatorKind.And == yes: Pattern(what, b.LeftPattern, yes); Pattern(what, b.RightPattern, yes); break;
                case IConstantPatternOperation { Value.ConstantValue: { HasValue: true, Value: var c } } when Number(c) is { } n && yes == truth: Is(what, "==", n); break;
                case IRelationalPatternOperation { Value.ConstantValue: { HasValue: true, Value: var c } } r when Number(c) is { } n && yes == truth: Is(what, Name(r.OperatorKind), n); break;
            }
        }
        switch (op)
        {
            case IUnaryOperation { OperatorKind: UnaryOperatorKind.Not } u: Learn(u.Operand, key, t, !truth); break;
            case IBinaryOperation { OperatorKind: BinaryOperatorKind.ConditionalAnd or BinaryOperatorKind.And } b when truth: Learn(b.LeftOperand, key, t, true); Learn(b.RightOperand, key, t, true); break;
            case IBinaryOperation { OperatorKind: BinaryOperatorKind.ConditionalOr or BinaryOperatorKind.Or } b when !truth: Learn(b.LeftOperand, key, t, false); Learn(b.RightOperand, key, t, false); break;
            case IBinaryOperation b when Compares(Name(b.OperatorKind)):
                if (b.RightOperand.ConstantValue is { HasValue: true, Value: var r } && Number(r) is { } rn) Is(b.LeftOperand, Name(b.OperatorKind), rn);
                else if (b.LeftOperand.ConstantValue is { HasValue: true, Value: var l } && Number(l) is { } ln) Is(b.RightOperand, Mirror(Name(b.OperatorKind)), ln);
                break;
            case IIsPatternOperation p: Pattern(p.Value, p.Pattern, truth); break;
            case IInvocationOperation i when CallText(i) is { } text: Know(key, truth ? text : "!" + text); break;
        }
    }

    /// <summary>The numbers left after a comparison with n, whole numbers with closed ends.</summary>
    private static Range Bound(string op, decimal n, bool real, Range now) => op switch
    {
        "<" => real ? new(null, n, false, true) : new(null, n - 1), "<=" => new(null, n),
        ">" => real ? new(n, null, true) : new(n + 1, null), ">=" => new(n, null), "==" => Range.Of(n),
        _ => real ? Range.All : now.Lo == n ? new(n + 1, null) : now.Hi == n ? new(null, n - 1) : Range.All,
    };

    private void LearnType(Ty refined, string key)
    {
        var check = CheckOf(refined);
        Know(key, "check|" + Ty.SymbolId(check));
        if (Predicate(check) is { } p) Learn(p, key, refined.Bare.OwnFields[0].Type, true);
    }

    // ---- operands ----

    /// <summary>A place that holds the inside of a refined value obeys its type, whatever wrote it.</summary>
    private void Enter(Place p, string key)
    {
        if (p.Projs is not [.., { Kind: ProjKind.Field, Name: "f_Value" }]) return;
        var owner = p.Projs.Length == 1 ? _b.Locals[p.Local].Ty : p.Projs[^2].Ty;
        if (Refined(owner)) LearnType(owner, key);
    }

    private (string? Key, Range Range) Read(Operand o)
    {
        if (o.Use == Use.Const) return (null, Number(o.Value) is { } n ? Range.Of(n) : TypeRange(o.Ty));
        if (Key(o.Place!) is not { } k) return (null, TypeRange(o.Ty));
        Enter(o.Place!, k);
        return (Root(k), RangeOf(k, o.Ty));
    }

    private void Assign(Place to, Rvalue v)
    {
        var key = Key(to);
        // Reads come first: `x = x + 1`.
        Range? range = null, size = null;
        string? same = null;
        object? constant = null;
        ImmutableHashSet<string>? facts = null;
        Cond? cond = null;
        var ty = to.Ty;
        bool copiesFields = false;
        switch (v)
        {
            case RUse { Value: { Use: Use.Const } o }: constant = o.Value; range = Read(o).Range; break;
            case RUse { Value: { Use: Use.Copy or Use.Share or Use.Move } o } when Tracked(o.Ty) && Key(o.Place!) is { } from:
                Enter(o.Place!, from);
                if (Refined(o.Ty)) copiesFields = true;
                else
                {
                    range = _s.Ranges.TryGetValue(from, out var known) ? known : null;
                    facts = _s.Facts.GetValueOrDefault(from);
                    constant = _s.Constants.GetValueOrDefault(from);
                    if (o.Use != Use.Move) same = Root(from);
                    if (o.Place!.IsLocal) cond = _s.Conds.GetValueOrDefault(o.Place.Local);
                    size = _s.Ranges.TryGetValue(from + "#", out var len) || _s.Ranges.TryGetValue(Root(from + "#"), out len) ? len : null;
                }
                break;
            // A copy of a text says what the text says.
            case RCall { Method.Def: { Name: "Clone", ContainingType.SpecialType: SpecialType.System_String }, Args: [{ Place: { } from }] } when Key(from) is { } text:
                Enter(from, text);
                facts = _s.Facts.GetValueOrDefault(text);
                constant = _s.Constants.GetValueOrDefault(text);
                size = _s.Ranges.TryGetValue(Root(text + "#"), out var z) ? z : null;
                break;
            case RBin b when Compares(b.Op) && b.OperandTy.Bare.Kind is TyKind.Int or TyKind.Char or TyKind.Float or TyKind.Enum:
                var (ka, ra) = Read(b.A);
                var (kb, rb) = Read(b.B);
                cond = new Comparison(b.Op, ka, ra, kb, rb, b.OperandTy.Bare.Kind == TyKind.Float);
                break;
            case RBin b when b.Ty.Bare.Kind == TyKind.Int:
                var r = Arithmetic(b.Op, Read(b.A).Range, Read(b.B).Range);
                range = b.Checked ? r.And(TypeRange(b.Ty)) : r is { Lo: not null, Hi: not null } && r.Within(TypeRange(b.Ty)) ? r : null;
                if (range is { IsEmpty: true }) range = null;
                break;
            case RUn { Op: "-" } u when u.Ty.Bare.Kind == TyKind.Int: range = Arithmetic("-", Range.Of(0), Read(u.A).Range).And(TypeRange(u.Ty)); if (range is { IsEmpty: true }) range = null; break;
            case RUn { Op: "!" } u when u.A.Place is { IsLocal: true } p && _s.Conds.TryGetValue(p.Local, out var c): cond = new Not(c); break;
            case RCast c when c.Ty.Bare.Kind is TyKind.Int or TyKind.Char && c.A.Ty.Bare.Kind is TyKind.Int or TyKind.Char:
                var (kc, rc) = Read(c.A);
                if (rc.Within(TypeRange(c.Ty))) { range = rc; same = kc; }
                else if (c.Checked && !rc.And(TypeRange(c.Ty)).IsEmpty) range = rc.And(TypeRange(c.Ty));
                break;
            case RCast c when c.Ty.Bare.Kind == TyKind.Float && c.A.Ty.Bare.Kind == TyKind.Int && Read(c.A).Range is { Lo: > -1000000, Hi: < 1000000 } small: range = small; break;
            case RArrayLength a: range = new(0, int.MaxValue); if (Key(a.Array) is { } ka2) same = ka2 + "#"; break;
            case RNative { Name: "$strlen", Args: [{ Place: { } str }] }: range = new(0, int.MaxValue); if (Key(str) is { } kt) { Enter(str, kt); same = Root(kt) + "#"; } break;
            case RCall call: range = CallRange(call); cond = CallCond(call.Method.Def, call.Args); Called(call); break;
            case RNative n: cond = NativeCond(n); if (n.Name[0] != '$') Called(v); break;
            case RInvoke or RRaw: Called(v); break;
        }
        if (same != null && range is null or { } && same != null && _s.Ranges.TryGetValue(same, out var better)) range = range is { } g ? g.And(better) : better;
        var fields = copiesFields ? _s : null;
        var fieldsFrom = copiesFields ? Key(((RUse)v).Value.Place!) : null;
        After();
        if (key is null || Hidden(to.Local)) return;
        if (fields != null)
        {
            var (a, b) = (fieldsFrom! + ".f_Value", key + ".f_Value");
            if (fields.Ranges.TryGetValue(a, out var x)) _s = _s with { Ranges = _s.Ranges.SetItem(b, x) };
            if (fields.Facts.TryGetValue(a, out var y)) _s = _s with { Facts = _s.Facts.SetItem(b, y) };
            return;
        }
        if (range is { IsEmpty: false } rr) _s = _s with { Ranges = _s.Ranges.SetItem(key, rr) };
        if (facts != null) _s = _s with { Facts = _s.Facts.SetItem(key, facts) };
        if (constant is string s) size = Range.Of(System.Text.Encoding.UTF8.GetByteCount(s));
        if (size is { } known2) _s = _s with { Ranges = _s.Ranges.SetItem(key + "#", known2) };
        if (constant != null) _s = _s with { Constants = _s.Constants.SetItem(key, constant) };
        if (same != null && !Below(same, key) && !Hidden(int.Parse(same.TakeWhile(char.IsDigit).ToArray(), CultureInfo.InvariantCulture)))
        {
            _s = _s with { Same = _s.Same.SetItem(key, same) };
            // The length of a copied text is the length of the text.
            if (ty.Bare.Kind == TyKind.String) _s = _s with { Same = _s.Same.SetItem(key + "#", Root(same + "#")) };
        }
        if (cond != null && to.IsLocal) _s = _s with { Conds = _s.Conds.SetItem(to.Local, cond) };

        void After()
        {
            if (key is null || key.Contains('^')) Written(to);
            if (key != null) Forget(k => Below(k, key));
        }
    }

    /// <summary>Something else may change the variable through a reference that was taken to it.</summary>
    private bool Hidden(int local) => _borrowed.Contains(local);

    /// <summary>A write through an object or a reference may change the same field seen by another path.</summary>
    private void Written(Place to)
    {
        var field = to.Projs is [.., { Kind: ProjKind.Field } f] ? "." + f.Name : null;
        Forget(k => k.Contains('^') && (field is null || k.Contains(field)));
    }

    private void Called(Rvalue v)
    {
        // Changing anything takes a `mut` borrow, so a call without one leaves all as it was.
        if (Checker.Operands(v).Any(o => o.Use is Use.Mut or Use.RefMut or Use.Move || o.Ty.IsBorrow && o.Ty.Mut || o.Ty.Bare.Kind is TyKind.Delegate or TyKind.Pointer || o.Ty.Bare.HoldsViews) || v is RInvoke) Forget(k => k.Contains('^'));
        foreach (var o in Checker.Operands(v)) if (o.Use is Use.Mut or Use.RefMut or Use.Move && Key(o.Place!) is { } key) Forget(k => Below(k, key));
    }

    private Range? CallRange(RCall c)
    {
        if (c.Method.Def.ContainingType is not { Name: "Math" } t || t.ContainingNamespace?.Name != "System" || c.Ty.Kind != TyKind.Int) return null;
        var a = c.Args.Select(x => Read(x).Range).ToList();
        if (a.Any(x => x.Lo is null || x.Hi is null)) return null;
        return c.Method.Def.Name switch
        {
            "Min" => new(Math.Min(a[0].Lo!.Value, a[1].Lo!.Value), Math.Min(a[0].Hi!.Value, a[1].Hi!.Value)),
            "Max" => new(Math.Max(a[0].Lo!.Value, a[1].Lo!.Value), Math.Max(a[0].Hi!.Value, a[1].Hi!.Value)),
            "Clamp" when a.Count == 3 => new(a[1].Lo, a[2].Hi),
            "Abs" => new(a[0].Lo > 0 ? a[0].Lo : a[0].Hi < 0 ? -a[0].Hi : 0, Math.Max(Math.Abs(a[0].Lo!.Value), Math.Abs(a[0].Hi!.Value))),
            _ => null,
        };
    }

    private Cond? CallCond(IMethodSymbol m, ImmutableArray<Operand> args)
    {
        if (m.ReturnType.SpecialType != SpecialType.System_Boolean || args.IsEmpty) return null;
        if (m.Name == "Check" && m.ContainingType.IsRefinement() && args[0].Place is { } subject && Key(subject) is { } sk) return new Checked(Root(sk), m);
        string? key = null;
        var parts = new List<string> { Ty.SymbolId(m.OriginalDefinition).ToString(CultureInfo.InvariantCulture) };
        foreach (var a in args)
        {
            if (a.Use == Use.Const) { parts.Add(Constant(a.Value)); continue; }
            if (Key(a.Place!) is not { } k) return null;
            if (_s.Constants.TryGetValue(k, out var c)) { parts.Add(Constant(c)); continue; }
            if (key != null && key != Root(k) || a.Use is Use.Mut or Use.RefMut) return null;
            key = Root(k);
            parts.Add("$");
        }
        return key is null ? null : new Fact(key, string.Join('|', parts));
    }

    private Cond? NativeCond(RNative n) => null;

    // ---- walk ----

    private void Assume(Cond c, bool truth, ref bool possible)
    {
        switch (c)
        {
            case Not n: Assume(n.Of, !truth, ref possible); break;
            case Fact f: Know(f.Key, truth ? f.Text : "!" + f.Text); break;
            case Checked k:
                if (truth) Know(k.Key, "check|" + Ty.SymbolId(k.Check));
                if (Predicate(k.Check) is { } p) Learn(p, k.Key, Signature.ParamTy(k.Check.Parameters[0]).Bare, truth);
                break;
            case Comparison x:
                var op = x.Op;
                if (!truth) { if (x.Real && op != "!=") return; op = Opposite(op); }
                // What was known at the comparison and what has been learnt since both hold.
                var a = x.A != null && _s.Ranges.TryGetValue(x.A, out var na) ? na.And(x.Ra) : x.Ra;
                var b = x.B != null && _s.Ranges.TryGetValue(x.B, out var nb) ? nb.And(x.Rb) : x.Rb;
                if (!x.Real && Compare(op, a, b) == false) { possible = false; return; }
                if (x.A != null) possible &= Narrow(x.A, Limit(op, b, a, x.Real).And(a), null);
                if (x.B != null) possible &= Narrow(x.B, Limit(Mirror(op), a, b, x.Real).And(b), null);
                break;
        }
        static Range Limit(string op, Range other, Range now, bool real) => op switch
        {
            "<" or "<=" when other.Hi is { } h => Bound(op, h, real, now),
            ">" or ">=" when other.Lo is { } l => Bound(op, l, real, now),
            "==" => other,
            "!=" when other.Single is { } n => Bound("!=", n, real, now),
            _ => Range.All,
        };
    }

    private void Walk(Block b)
    {
        foreach (var s in b.Stmts)
            switch (s)
            {
                case SAssign { To: { } to } a: Assign(to, a.Value); break;
                case SAssign a: if (a.Value is RCall or RInvoke or RRaw || a.Value is RNative { Name: not ['$', ..] }) Called(a.Value); break;
                case SDrop d: if (Key(d.Place) is { } k) Forget(x => Below(x, k)); break;
                case SDead d: Forget(x => Below(x, d.Local.ToString(CultureInfo.InvariantCulture))); break;
                case SRefine r: Prove(r); break;
            }
    }

    private void Prove(SRefine r)
    {
        if (!_reporting || Key(r.Value) is not { } key) return;
        var check = CheckOf(r.Type);
        var t = r.Value.Ty;
        bool? holds = _s.Facts.TryGetValue(key, out var facts) && facts.Contains("check|" + Ty.SymbolId(check)) ? true : null;
        if (holds is null && Constant() is { } c) holds = ConstantPredicate.Holds(check, c);
        if (holds is null && Predicate(check) is { } p) holds = Holds(p, key, t);
        if (holds == false) _diags.Add(Diag.Create("BS4001", r.At!.Where(), r.At.ToString(), r.Type));
        else if (holds is null && !r.Explicit) _diags.Add(Diag.Create("BS4002", r.At!.Where(), r.At.ToString(), r.Type, Known()));

        object? Constant() => _s.Constants.TryGetValue(key, out var v) ? v : _s.Ranges.TryGetValue(key, out var x) && x.Single is { } one && t.Bare.Kind == TyKind.Int ? Convert.ToInt64(Math.Clamp(one, long.MinValue, long.MaxValue)) is var l && l == one ? l : null : null;
        string Known()
        {
            bool text = t.Bare.Kind == TyKind.String;
            var x = text ? RangeOf(key + "#", Ty.I32) : RangeOf(key, t);
            var all = text ? new Range(0, int.MaxValue) : TypeRange(t);
            if (x.Lo == all.Lo && x.Hi == all.Hi || x.IsAll) return "";
            var what = text ? "its length" : "it";
            string N(decimal? d) => d!.Value.ToString(CultureInfo.InvariantCulture);
            return x.Lo is null || x.Lo == all.Lo ? $": {what} may be anything up to {N(x.Hi)}" : x.Hi is null || x.Hi == all.Hi ? $": {what} may be anything from {N(x.Lo)}" : $": {what} may be from {N(x.Lo)} to {N(x.Hi)}";
        }
    }

    private void Run()
    {
        foreach (var b in _b.Blocks)
            foreach (var s in b.Stmts)
            {
                if (s is not SAssign a) continue;
                foreach (var o in Checker.Operands(a.Value))
                {
                    if (o.Use == Use.Const && Number(o.Value) is { } n) { _steps.Add(n); _steps.Add(n - 1); _steps.Add(n + 1); }
                    // A reference that outlives the statement: kept in a variable, inside a function, or returned by a call.
                    if (o.Use is Use.RefMut or Use.Mut && o.Place!.Static is null && Kept(a, o)) _borrowed.Add(o.Place.Local);
                }
            }
        var input = new State?[_b.Blocks.Count];
        var visits = new int[_b.Blocks.Count];
        input[0] = State.Empty;
        var work = new SortedSet<int> { 0 };
        while (work.Count > 0)
        {
            int id = work.Min;
            work.Remove(id);
            visits[id]++;
            foreach (var (to, s) in Leave(_b.Blocks[id], input[id]!))
            {
                if (input[to.Id] is not { } old) { input[to.Id] = s; work.Add(to.Id); }
                else if (Join(old, s, visits[to.Id] > 3) is { } joined) { input[to.Id] = joined; work.Add(to.Id); }
            }
        }
        _reporting = true;
        foreach (var b in _b.Blocks) if (input[b.Id] is { } s) { _s = s; Walk(b); }
    }

    /// <summary>`f(mut x)` lends x only for the call when what comes back cannot hold it.</summary>
    private bool Kept(SAssign a, Operand o)
    {
        if (a.Value is RUse && a.To is { IsLocal: true } t && _b.Locals[t.Local].Kind == LocalKind.Temp)
        {
            // A temporary that only calls receive.
            foreach (var b in _b.Blocks)
                foreach (var s in b.Stmts.OfType<SAssign>())
                    if (s != a && Checker.Operands(s.Value).Any(x => x.Place?.Local == t.Local) && (s.Value is not RCall c || c.Ty.IsBorrow || c.Ty.HoldsViews)) return true;
            return false;
        }
        return a.Value is not RCall call || call.Ty.IsBorrow || call.Ty.HoldsViews;
    }

    private List<(Block, State)> Leave(Block b, State s)
    {
        _s = s;
        Walk(b);
        var end = _s;
        if (b.Term is TBranch { Cond.Place: { IsLocal: true } p } t && end.Conds.TryGetValue(p.Local, out var c))
        {
            var r = new List<(Block, State)>();
            foreach (var truth in new[] { true, false })
            {
                _s = end;
                bool possible = true;
                Assume(c, truth, ref possible);
                if (possible) r.Add((truth ? t.Then : t.Else, _s));
            }
            return r;
        }
        return [.. b.Successors.Select(x => (x, end))];
    }

    /// <summary>What both states say, or null when that is what the first already says.</summary>
    private State? Join(State a, State b, bool widen)
    {
        var ranges = a.Ranges;
        foreach (var (k, r) in a.Ranges)
        {
            if (!b.Ranges.TryGetValue(k, out var o)) { ranges = ranges.Remove(k); continue; }
            var u = r.Or(o);
            if (u == r) continue;
            // In a loop the ends jump to the next constant of the function, so that the walk ends.
            if (widen) u = new(u.Lo == r.Lo ? u.Lo : _steps.Where(x => x <= u.Lo).Select(x => (decimal?)x).LastOrDefault(), u.Hi == r.Hi ? u.Hi : _steps.Where(x => x >= u.Hi).Select(x => (decimal?)x).FirstOrDefault(), u.LoOpen, u.HiOpen);
            ranges = u.IsAll ? ranges.Remove(k) : ranges.SetItem(k, u);
        }
        var facts = a.Facts;
        foreach (var (k, f) in a.Facts)
        {
            var both = b.Facts.TryGetValue(k, out var o) ? f.Intersect(o) : [];
            if (both.Count != f.Count) facts = both.IsEmpty ? facts.Remove(k) : facts.SetItem(k, both);
        }
        var constants = a.Constants;
        foreach (var (k, v) in a.Constants) if (!b.Constants.TryGetValue(k, out var o) || !v.Equals(o)) constants = constants.Remove(k);
        var same = a.Same;
        foreach (var (k, v) in a.Same) if (b.Same.GetValueOrDefault(k) != v) same = same.Remove(k);
        var conds = a.Conds;
        foreach (var (k, v) in a.Conds) if (!v.Equals(b.Conds.GetValueOrDefault(k))) conds = conds.Remove(k);
        return ranges == a.Ranges && facts == a.Facts && constants == a.Constants && same == a.Same && conds == a.Conds ? null : new(ranges, facts, constants, same, conds);
    }
}
