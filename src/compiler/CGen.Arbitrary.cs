using System.Collections.Immutable;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace BSharp;

/// <summary>Test programs, and the functions that draw a value of any type for property tests (runtime/test.c).</summary>
public sealed partial class CGen
{
    /// <summary>Table row and C function of each test, for <see cref="Affected"/>.</summary>
    public readonly List<(string Row, string Entry)> TestEntries = [];

    /// <summary>A program that runs the `test` blocks. One with parameters is a property: its arguments are drawn for each case.</summary>
    public string Tests(IReadOnlyList<(string Name, IMethodSymbol Method)> tests)
    {
        var entries = new StringBuilder();
        for (int i = 0; i < tests.Count; i++)
        {
            var (name, m) = tests[i];
            var f = Function(new MethodRef(m, []));
            bool property = m.Parameters.Length > 0;
            if (property) f = Property(m, f, i);
            // An attribute before a file-level `test` lands on the class that wraps it.
            AttributeData[] attributes = [.. m.GetAttributes(), .. m.ContainingType.GetAttributes()];
            object? Attribute(string a) => attributes.FirstOrDefault(x => x.AttributeClass?.Name == a + "Attribute")?.ConstructorArguments is [{ Kind: not TypedConstantKind.Array } v] ? v.Value : null;
            var replays = attributes.Where(x => x.AttributeClass?.Name == "ReplayAttribute").Select(x => x.ConstructorArguments[0].Value as string ?? "").ToList();
            if (replays.Count > 0) _data.Append($"static const char* const replays{i}[] = {{ {string.Join(", ", replays.Select(CStr))}, 0 }};\n");
            var row = $"{{ {CStr(name)}, (void(*)(void)){f}, {(property ? "true" : "false")}, {Attribute("Trials") ?? 0}, {Attribute("Timeout") ?? 0}, {(Attribute("Skip") is string why ? CStr(why) : "0")}, {(replays.Count > 0 ? "replays" + i : "0")} }}";
            entries.Append("  " + row + ",\n");
            TestEntries.Add((row, f));
        }
        Drain();
        return Finish($"static const bs_test tests[] = {{\n{entries}  {{0}}\n}};\nint main(int argc, char** argv) {{ bs_start(1, argv); bs_statics_init(); int r = bs_test_main(tests, {tests.Count}, argc, argv); bs_statics_drop(); return bs_finish(r); }}\n");
    }

    /// <summary>Draws the arguments, shows them when replaying, and calls the test.</summary>
    private string Property(IMethodSymbol m, string target, int index)
    {
        var name = "property_" + index;
        _protos.Append($"static void {name}(void);\n");
        var sb = new StringBuilder($"static void {name}(void) {{\n");
        var args = new List<string>();
        var drops = new StringBuilder();
        foreach (var p in m.Parameters)
        {
            var declared = Signature.ParamTy(p);
            var t = declared.Kind == TyKind.Ref ? declared.Elem!.Bare : declared.Bare;
            var a = "a" + args.Count;
            if (IsTape(t)) { args.Add(declared.Kind == TyKind.Ref ? $"&{a}" : a); sb.Append($"  bs_obj* {a} = {TapeObject()};\n"); continue; }
            args.Add(declared.Kind == TyKind.Ref ? "&" + a : a);
            sb.Append($"  bs_test_span_begin(3); {C(t)} {a} = {Arbitrary(t)}; bs_test_span_end(3);\n  if (bs_test_showing()) {{ bs_str s = {Show(t, a)}; bs_test_show({StrLit(p.Name)}, s); bs_str_drop(&s); }}\n");
            if (p.RefKind != RefKind.None || !p.IsMoveParam()) drops.Insert(0, t.NeedsDrop ? $"  {Drop(t, "&" + a)};\n" : "");
        }
        _code.Append(sb).Append($"  {target}({string.Join(", ", args)});\n{drops}}}\n");
        return name;
    }

    private static bool IsTape(Ty t) => t.Def is { } d && d.IsIn("System.Testing", "Tape");

    /// <summary>The tape is one per process, so every `Tape` is the same object.</summary>
    private string TapeObject()
    {
        var t = Ty.Of(Frontend.Library.GetTypeByMetadataName("System.Testing.Tape")!);
        var s = ObjectStruct(t);
        if (_made.Add("tape")) _data.Append($"static {s} the_tape = {{ {{ {TypeInfo(t)} }} }};\n");
        return "&the_tape.h";
    }

    // Kinds of span: 1 text, 2 item of a list, 3 argument; types come after. A negative kind is a sum type. The number comes
    // from the name of the type, so that it does not change with the rest of the program.
    private static int SpanKind(Ty t) => (int)(t.ToString().Aggregate(2166136261u, (h, c) => (h ^ c) * 16777619u) % 1000000007u) + 10;

    /// <summary>Expression that draws an owned value of the type.</summary>
    public string Arbitrary(Ty t)
    {
        t = t.Bare;
        switch (t.Kind)
        {
            case TyKind.Bool: return "bs_test_draw_bool()";
            case TyKind.Char: return "bs_test_draw_char()";
            case TyKind.String: return "bs_test_draw_string()";
            case TyKind.Float: return $"(({C(t)})bs_test_draw_double())";
            case TyKind.Int: return Number(t, null, null);
        }
        if (Cannot(t) is { } why) { Errors.Add($"`{t}` cannot be drawn by a property test: {why}"); return C(t).EndsWith('*') ? "0" : $"({C(t)}){{0}}"; }
        return Fn("arb", t, $"{C(t)} $(void)", () =>
        {
            int kind = SpanKind(t) * (t.Kind == TyKind.Sum ? -1 : 1);
            return $"  bs_test_span_begin({kind});\n  {C(t)} r;\n{Draw(t)}  bs_test_span_end({kind});\n  return r;\n";
        }) + "()";
    }

    private static string Number(Ty t, decimal? lo, decimal? hi)
    {
        decimal min = t.Signed ? -(decimal)Math.Pow(2, t.Bits - 1) : 0, max = t.Bits == 64 ? t.Signed ? long.MaxValue : ulong.MaxValue : (decimal)Math.Pow(2, t.Signed ? t.Bits - 1 : t.Bits) - 1;
        if (t.Bits == 64 && t.Signed) min = long.MinValue;
        if (lo > min) min = lo.Value;
        if (hi < max) max = hi.Value;
        string L(decimal d) => d == long.MinValue ? "INT64_MIN" : d + "ll";
        var type = (t.Signed ? "int" : "uint") + t.Bits + "_t";
        return t.Signed ? $"(({type})bs_test_draw_int({L(min)}, {L(max)}))" : $"(({type})bs_test_draw_uint({min}ull, {max}ull))";
    }

    private MethodRef? OwnGenerator(Ty t)
        => t.IsObject || t.Kind is TyKind.Struct or TyKind.Sum or TyKind.Case or TyKind.Enum
            ? Via(t, Ty.Named(TyKind.Interface, Frontend.Library.GetTypeByMetadataName("System.Testing.IArbitrary`1")!, [t]), "Arbitrary") : null;

    /// <summary>`System.Testing.Generators` has one method for each library type that needs its own way.</summary>
    private static MethodRef? LibraryGenerator(Ty t)
        => t.Def is null ? null : Frontend.Library.GetTypeByMetadataName("System.Testing.Generators")!.GetMembers().OfType<IMethodSymbol>()
            .FirstOrDefault(m => m.MethodKind == MethodKind.Ordinary && SymbolEqualityComparer.Default.Equals(m.ReturnType.OriginalDefinition, t.Def.OriginalDefinition)) is { } g ? new MethodRef(g, t.Args) : null;

    private static bool IsPlainData(Ty t) => t.Def!.IsRecord || t.Def.IsSumCase() || t.Def.Name == "ValueTuple" || t.Def.IsSystem("Unit", 0) || t.Derives("Arbitrary")
        || t.Kind == TyKind.Struct && t.Def.GetMembers().OfType<IFieldSymbol>().All(f => f.IsStatic || f.DeclaredAccessibility == Accessibility.Public);

    /// <summary>Null when values of the type can be drawn; otherwise the reason they cannot.</summary>
    private string? Cannot(Ty t)
    {
        switch (t.Kind)
        {
            case TyKind.Array: return null;
            case TyKind.Pointer or TyKind.Ref or TyKind.Delegate: return "it is not data";
        }
        if (OwnGenerator(t) != null || LibraryGenerator(t) != null || t.Kind is TyKind.Enum or TyKind.Sum || t.Def!.IsSystem("Nullable", 1) || t.Def.IsRefinement()) return null;
        if (t.Def.IsAbstract) return $"it is abstract; implement `IArbitrary<{t}>` in it";
        if (!IsPlainData(t)) return $"implement `IArbitrary<{t}>`";
        return null;
    }

    /// <summary>Statements that set `r`.</summary>
    private string Draw(Ty t)
    {
        if ((OwnGenerator(t) ?? LibraryGenerator(t)) is { } own)
        {
            var (_, ps) = Shape(own);
            return ps is [{ Kind: TyKind.Ref }] ? $"  bs_obj* t = {TapeObject()};\n  r = {Function(own)}(&t);\n" : $"  r = {Function(own)}({(ps.Count == 0 ? "" : TapeObject())});\n";
        }
        switch (t.Kind)
        {
            case TyKind.Array:
                var e = C(t.Elem!);
                return $$"""
                      int64_t cap = 4;
                      r.p = bs_alloc_raw(cap * (int64_t)sizeof({{e}})); r.len = 0;
                      for (;;) {
                        bs_test_span_begin(2);
                        bool more = bs_test_draw_more(6);
                        if (more) {
                          if (r.len == cap) r.p = bs_realloc(r.p, (cap *= 2) * (int64_t)sizeof({{e}}));
                          r.p[r.len] = {{Arbitrary(t.Elem!)}};
                          r.len++;
                        }
                        bs_test_span_end(2);
                        if (!more) break;
                      }

                    """;
            case TyKind.Enum:
                var values = t.Def!.GetMembers().OfType<IFieldSymbol>().Where(f => f.HasConstantValue).Select(f => System.Convert.ToDecimal(f.ConstantValue)).Distinct().OrderBy(v => v != 0).ToList();
                if (values.Count == 0) return "  r = 0;\n";
                return $"  static const {C(t)} v[] = {{ {string.Join(", ", values.Select(v => v == long.MinValue ? "INT64_MIN" : v > long.MaxValue ? v + "ull" : v + "ll"))} }};\n  r = v[bs_test_next({values.Count - 1})];\n";
            case TyKind.Sum:
                // The smallest cases first, so that shrinking and deep nesting end in them.
                var order = Enumerable.Range(0, t.Cases.Length).OrderBy(i => Reaches(t.Cases[i], t, [])).ThenBy(i => t.Cases[i].OwnFields.Length).ToList();
                int flat = order.Count(i => !Reaches(t.Cases[i], t, []));
                var sb = new StringBuilder($"  memset(&r, 0, sizeof r);\n  switch (bs_test_draw_case({flat}, {order.Count})) {{\n");
                for (int k = 0; k < order.Count; k++)
                {
                    int i = order[k];
                    var c = C(t.Cases[i]);
                    sb.Append(t.IsRecursiveSum
                        ? $"    case {k}: {{ {c} v = {Arbitrary(t.Cases[i])}; r.tag = {i}; r.box = bs_alloc(sizeof v); *({c}*)r.box = v; break; }}\n"
                        : $"    case {k}: r.tag = {i}; r.u.c{i} = {Arbitrary(t.Cases[i])}; break;\n");
                }
                return sb.Append("  }\n").ToString();
        }
        if (t.Def!.IsSystem("Nullable", 1)) return $"  memset(&r, 0, sizeof r);\n  if (bs_test_draw_bool()) {{ r.f_value = {Arbitrary(t.Args[0])}; r.f_hasValue = true; }}\n";
        if (t.Def.IsRefinement())
        {
            var f = t.OwnFields[0];
            var check = t.Def.GetMembers("Check").OfType<IMethodSymbol>().First();
            var (lo, hi) = f.Type.Kind == TyKind.Int ? Limits(check) : (null, null);
            var draw = f.Type.Kind == TyKind.Int ? Number(f.Type, lo, hi) : Arbitrary(f.Type);
            return $"  for (int i = 0;; i++) {{\n    r.{f.Name} = {draw};\n    if ({Function(new MethodRef(check, []))}(r.{f.Name})) break;\n    {Drop(f.Type, "&r." + f.Name)};\n    if (i == 200) bs_test_reject();\n  }}\n";
        }
        if (t.IsObject)
        {
            var o = ObjectStruct(t);
            return $"  r = bs_new({TypeInfo(t)});\n" + string.Concat(Fields(t).Select(f => $"  (({o}*)r)->{f.Name} = {Arbitrary(f.Type)};\n"));
        }
        return "  memset(&r, 0, sizeof r);\n" + string.Concat(t.OwnFields.Select(f => $"  r.{f.Name} = {Arbitrary(f.Type)};\n"));
    }

    /// <summary>Whether a value of the type may contain one of the target, directly or through other types.</summary>
    private static bool Reaches(Ty t, Ty target, HashSet<Ty> seen)
    {
        t = t.Bare;
        if (t == target) return true;
        if (!seen.Add(t)) return false;
        return t.Args.Any(a => Reaches(a, target, seen)) || t.Kind switch
        {
            TyKind.Array => Reaches(t.Elem!, target, seen),
            TyKind.Sum => t.Cases.Any(c => Reaches(c, target, seen)),
            TyKind.Struct or TyKind.Case or TyKind.Class => t.OwnFields.Any(f => Reaches(f.Type, target, seen)),
            _ => false,
        };
    }

    /// <summary>Limits a predicate puts on its number, so that drawing rarely has to try again. Null where there is none.</summary>
    private static (decimal? Lo, decimal? Hi) Limits(IMethodSymbol check)
    {
        if (SymbolFacts.Syntax(check) is not { } syntax || Models.For(syntax.SyntaxTree).GetOperation(syntax) is not IMethodBodyOperation { ExpressionBody: { } body }) return (null, null);
        decimal? lo = null, hi = null;
        void AtLeast(decimal v) { if (lo is null || v > lo) lo = v; }
        void AtMost(decimal v) { if (hi is null || v < hi) hi = v; }
        void Bound(BinaryOperatorKind op, object? limit)
        {
            if (limit is not (sbyte or byte or short or ushort or int or uint or long or ulong)) return;
            var v = System.Convert.ToDecimal(limit);
            switch (op)
            {
                case BinaryOperatorKind.GreaterThan: AtLeast(v + 1); break;
                case BinaryOperatorKind.GreaterThanOrEqual: AtLeast(v); break;
                case BinaryOperatorKind.LessThan: AtMost(v - 1); break;
                case BinaryOperatorKind.LessThanOrEqual: AtMost(v); break;
                case BinaryOperatorKind.Equals: AtLeast(v); AtMost(v); break;
            }
        }
        static BinaryOperatorKind Mirror(BinaryOperatorKind op) => op switch
        {
            BinaryOperatorKind.GreaterThan => BinaryOperatorKind.LessThan, BinaryOperatorKind.GreaterThanOrEqual => BinaryOperatorKind.LessThanOrEqual,
            BinaryOperatorKind.LessThan => BinaryOperatorKind.GreaterThan, BinaryOperatorKind.LessThanOrEqual => BinaryOperatorKind.GreaterThanOrEqual, _ => op,
        };
        static IOperation Plain(IOperation o) { while (o is IConversionOperation or IParenthesizedOperation) o = o is IConversionOperation c ? c.Operand : ((IParenthesizedOperation)o).Operand; return o; }
        void Pattern(IPatternOperation p)
        {
            switch (p)
            {
                case IBinaryPatternOperation { OperatorKind: BinaryOperatorKind.And } b: Pattern(b.LeftPattern); Pattern(b.RightPattern); break;
                case IRelationalPatternOperation r: Bound(r.OperatorKind, r.Value.ConstantValue.Value); break;
            }
        }
        void Visit(IOperation? o)
        {
            switch (o is null ? null : Plain(o))
            {
                case IBinaryOperation { OperatorKind: BinaryOperatorKind.ConditionalAnd } b: Visit(b.LeftOperand); Visit(b.RightOperand); break;
                case IBinaryOperation b when Plain(b.LeftOperand) is IParameterReferenceOperation && b.RightOperand.ConstantValue.HasValue: Bound(b.OperatorKind, b.RightOperand.ConstantValue.Value); break;
                case IBinaryOperation b when Plain(b.RightOperand) is IParameterReferenceOperation && b.LeftOperand.ConstantValue.HasValue: Bound(Mirror(b.OperatorKind), b.LeftOperand.ConstantValue.Value); break;
                case IIsPatternOperation p when Plain(p.Value) is IParameterReferenceOperation: Pattern(p.Pattern); break;
            }
        }
        Visit(body.Operations.FirstOrDefault() switch { IReturnOperation r => r.ReturnedValue, IExpressionStatementOperation s => s.Operation, _ => null });
        return lo > hi ? (null, null) : (lo, hi);
    }
}
