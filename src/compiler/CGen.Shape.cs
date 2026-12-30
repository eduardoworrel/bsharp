using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace BSharp;

/// <summary>
/// Shapes: static descriptions of types, plus one function per type that walks a value into an `IShapeWriter` and one that builds it from an
/// `IShapeReader`. `Json`, `Args` and any trait marked `[ShapeTrait]` are library code on top of these.
/// </summary>
public sealed partial class CGen
{
    // Same order as System.ShapeKind.
    private enum Kind { Bool, Int, UInt, Float, Char, Text, Optional, Sequence, Map, Tuple, Record, Sum, Choice, Service }

    private static INamedTypeSymbol SystemType(string name, int arity = 0) => Frontend.Library.GetTypeByMetadataName("System." + name + (arity > 0 ? "`" + arity : ""))!;

    private static bool IsShaped(Ty t) => t.Def?.AllInterfaces.Any(i => i.Name == "IShaped") == true;

    private static Kind KindOf(Ty t) => t.Kind switch
    {
        TyKind.Bool => Kind.Bool, TyKind.Char => Kind.Char, TyKind.String => Kind.Text, TyKind.Float => Kind.Float, TyKind.Int => t.Signed ? Kind.Int : Kind.UInt,
        TyKind.Interface when t.Def.IsService() => Kind.Service,
        TyKind.Enum => Kind.Choice, TyKind.Array => Kind.Sequence,
        _ when t.Def?.GetAttributes().FirstOrDefault(a => a.AttributeClass?.Name == "ShapeAttribute") is { } a => (Kind)(int)a.ConstructorArguments[0].Value!,
        TyKind.Sum => t.Def!.IsSystem("Option", 1) ? Kind.Optional : Kind.Sum,
        _ when t.Def!.IsSystem("Nullable", 1) => Kind.Optional,
        _ when t.Def!.Name == "ValueTuple" => Kind.Tuple,
        _ => Kind.Record,
    };

    /// <summary>Symbol of the static description of a type.</summary>
    private string Shape(Ty t)
    {
        t = t.Bare;
        if (t.Def.IsRefinement()) return Shape(t.OwnFields[0].Type);
        if (t is { Method: { } m, Owned: false }) return Shape(Ty.ArgumentsOf(m, true));
        var name = "sh" + t.Stamp;
        if (!_made.Add(name)) return name;
        _protos.Append($"extern const bs_shape {name};\n");
        _work.Enqueue(() =>
        {
            var kind = KindOf(t);
            Ty? elem = null, key = null;
            var members = new List<string>();
            string Entry(string n, string shape, bool required, long value, IEnumerable<AttributeData> attributes, string doc) => $"{{ {Text(n)}, {shape}, {(required ? "true" : "false")}, {value}ll, {Attributes(attributes)}, {Text(doc)} }}";
            switch (kind)
            {
                case Kind.Optional or Kind.Sequence: elem = t.Kind == TyKind.Array ? t.Elem : t.Args[0]; break;
                case Kind.Map: key = t.Args[0]; elem = t.Args[1]; break;
                case Kind.Tuple: foreach (var f in t.OwnFields) members.Add(Entry(f.Name[2..], "&" + Shape(f.Type), true, 0, [], "")); break;
                case Kind.Record when !IsShaped(t): foreach (var m in Shown(t)) members.Add(Entry(m.Name, "&" + Shape(m.Type), !m.Optional, 0, Deriving.Attributes(t, m), Deriving.Doc(m.Symbol))); break;
                case Kind.Sum: foreach (var c in t.Cases) members.Add(Entry(c.Def!.Name, "&" + Shape(c), true, 0, c.Def.GetAttributes(), Deriving.Doc(c.Def))); break;
                case Kind.Service: foreach (var x in Deriving.Methods(t)) members.Add(Entry(x.Name, "&" + Shape(Ty.ArgumentsOf(new(x, t.Args), true)), true, 0, x.GetAttributes(), Deriving.Doc(x))); break;
                case Kind.Choice: foreach (var f in Choices(t)) members.Add(Entry(f.Name, "0", true, Convert.ToInt64(f.ConstantValue is ulong u ? unchecked((long)u) : f.ConstantValue), f.GetAttributes(), Deriving.Doc(f))); break;
            }
            if (t.Method is { } called) elem = Deriving.ResultOf(called.Def)?.Subst(called.Map);
            var about = t.Method?.Def ?? (ISymbol?)t.Def;
            var own = about is null ? "0, 0" : Attributes(about.GetAttributes());
            _data.Append($"const bs_shape {name} = {{ {(int)kind}, {(t.Kind is TyKind.Int or TyKind.Float ? t.Bits : 0)}, {Text(about?.Name ?? t.ToString())}, {members.Count}, {(members.Count == 0 ? "0" : $"(const bs_shape_member[]){{ {string.Join(", ", members)} }}")}, "
                + $"{(elem is null ? "0" : "&" + Shape(elem))}, {(key is null ? "0" : "&" + Shape(key))}, {own}, {Text(about is null ? "" : Deriving.Doc(about))} }};\n");
        });
        return name;
    }

    private static string Text(string s) => $"{{ (char*){CStr(s)}, {Encoding.UTF8.GetByteCount(s)}, 0 }}";

    private static List<Member> Shown(Ty t) => Deriving.Of(t).Members.Where(m => !m.Skip).ToList();

    private static List<IFieldSymbol> Choices(Ty t) => t.Def!.GetMembers().OfType<IFieldSymbol>().Where(f => f.HasConstantValue).ToList();

    /// <summary>Attributes as (attribute, argument, text). The first positional argument is called by its parameter name too.</summary>
    private static string Attributes(IEnumerable<AttributeData> list)
    {
        static string Show(TypedConstant c) => c.Kind == TypedConstantKind.Array ? string.Join(",", c.Values.Select(Show)) : c.Kind == TypedConstantKind.Enum && c.Type!.GetMembers().OfType<IFieldSymbol>().FirstOrDefault(f => Equals(f.ConstantValue, c.Value)) is { } e ? e.Name
            : c.Value switch { null => "", bool b => b ? "true" : "false", ITypeSymbol t => t.Name, var v => Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture)! };
        var rows = new List<string>();
        foreach (var a in list)
        {
            var name = a.AttributeClass!.Name;
            if (name.EndsWith("Attribute")) name = name[..^9];
            if (name is "derive" or "move" or "Shape") continue;
            void Row(string argument, string value) => rows.Add($"{{ {Text(name)}, {Text(argument)}, {Text(value)} }}");
            Row("", a.ConstructorArguments.Length > 0 ? Show(a.ConstructorArguments[0]) : "true");
            for (int i = 0; i < a.ConstructorArguments.Length; i++) Row(a.AttributeConstructor!.Parameters[i].Name, Show(a.ConstructorArguments[i]));
            foreach (var n in a.NamedArguments) Row(n.Key, Show(n.Value));
        }
        return rows.Count == 0 ? "0, 0" : $"{rows.Count}, (const bs_shape_attr[]){{ {string.Join(", ", rows)} }}";
    }

    /// <summary>Calls an interface method on the writer or reader that `*w` holds.</summary>
    private string Visit(Ty visitor, Ty iface, string method, params string[] args)
    {
        var member = iface.Def!.GetMembers(method).OfType<IMethodSymbol>().Single();
        if (Implementation(visitor, iface, member) is not { } m) { Errors.Add($"`{visitor}` does not implement `{iface}`"); return "0"; }
        return $"{Function(m)}({string.Join(", ", args.Prepend(Self(m, "(*w)")))})";
    }

    /// <summary>The type has its own version of a method that the interface already gives.</summary>
    private static bool Overrides(Ty t, Ty iface, string method) => Implementation(t, iface, iface.Def!.GetMembers(method).OfType<IMethodSymbol>().Single()) is { Def.ContainingType.TypeKind: not TypeKind.Interface };

    private string Shaped(Ty t, string method, params Ty[] args)
    {
        var iface = Ty.Named(TyKind.Interface, SystemType("IShaped", 1), [t]);
        var m = Implementation(t, iface, iface.Def!.GetMembers(method).OfType<IMethodSymbol>().Single())!;
        return Function(new MethodRef(m.Def.OriginalDefinition, [.. m.Args.Take(m.Args.Length - m.Def.TypeParameters.Length), .. args]));
    }

    private static string ShapeArg(string shape) => "(void*)&" + shape;

    // ---- writing ----

    /// <summary>void f(T* p, W* w)</summary>
    private string ShapeWriter(Ty t, Ty writer)
    {
        t = t.Bare;
        var name = $"wr{t.Stamp}_{writer.Stamp}";
        if (!_made.Add(name)) return name;
        var head = $"static void {name}({C(t)}* p, {C(writer)}* w)";
        _protos.Append(head + ";\n");
        _work.Enqueue(() =>
        {
            var iface = Ty.Named(TyKind.Interface, SystemType("IShapeWriter"), []);
            var sb = new StringBuilder();
            void Do(string method, params string[] args) => sb.Append("  ").Append(Visit(writer, iface, method, args)).Append(";\n");
            void Members(Ty owner, string prefix)
            {
                var sh = Arg(Shape(owner));
                Do("BeginRecord", sh);
                int i = 0;
                foreach (var m in Shown(owner))
                {
                    Do("Member", sh, (i++).ToString());
                    sb.Append($"  {ShapeWriter(m.Type, writer)}(&{prefix}{m.Field}, w);\n");
                }
                Do("EndRecord");
            }
            string Arg(string shape) => $"({C(Ty.Of(SystemType("Shape")))}){{ {ShapeArg(shape)} }}";
            if (t == UnitTy) { }
            else if (IsShaped(t)) sb.Append($"{(t.IsObject ? $"  if (!*p) {{ {Visit(writer, iface, "Null")}; return; }}\n" : "")}  {Shaped(t, "WriteShape", writer)}({(t.IsObject ? "*p" : "p")}, w);\n");
            else if (t.Def.IsRefinement()) sb.Append($"  {ShapeWriter(t.OwnFields[0].Type, writer)}(&p->{t.OwnFields[0].Name}, w);\n");
            else switch (KindOf(t))
            {
                case Kind.Bool: Do("Bool", "*p"); break;
                case Kind.Int: Do("Int", "*p"); break;
                case Kind.UInt: Do("UInt", "*p"); break;
                case Kind.Float: Do("Float", "*p"); break;
                case Kind.Char: Do("Char", "*p"); break;
                case Kind.Text:
                    sb.Append("  if (!p->p) { "); Do("Null"); sb.Append("  return; }\n");
                    Do("Text", "*p"); break;
                case Kind.Optional:
                    bool sum = t.Kind == TyKind.Sum;
                    int some = sum ? t.Cases.Select((c, i) => (c, i)).First(x => x.c.OwnFields.Length > 0).i : 0;
                    sb.Append($"  if ({(sum ? $"p->tag != {some}" : "!p->f_hasValue")}) {{ "); Do("Null"); sb.Append("  return; }\n");
                    sb.Append($"  {ShapeWriter(t.Args[0], writer)}(&{(sum ? CaseAt(t, "(*p)", some) + "." + t.Cases[some].OwnFields[0].Name : "p->f_value")}, w);\n");
                    break;
                case Kind.Sequence:
                    sb.Append("  if (!p->p) { "); Do("Null"); sb.Append("  return; }\n");
                    if (t.Elem == Ty.U8 && Overrides(writer, iface, "Bytes")) sb.Append($"  if ({Visit(writer, iface, "Bytes", "*p")}) return;\n");
                    Do("BeginSequence", "(int32_t)p->len");
                    sb.Append("  for (int64_t i = 0; i < p->len; i++) {\n"); Do("Item"); sb.Append($"  {ShapeWriter(t.Elem!, writer)}(&p->p[i], w);\n  }}\n");
                    Do("EndSequence"); break;
                case Kind.Tuple:
                    Do("BeginSequence", t.OwnFields.Length.ToString());
                    foreach (var f in t.OwnFields) { Do("Item"); sb.Append($"  {ShapeWriter(f.Type, writer)}(&p->{f.Name}, w);\n"); }
                    Do("EndSequence"); break;
                case Kind.Choice:
                    sb.Append("  int32_t i = -1;\n  switch (*p) {\n");
                    foreach (var (f, i) in Choices(t).Select((f, i) => (f, i)).DistinctBy(x => x.f.ConstantValue)) sb.Append($"    case {Constant(f.ConstantValue, t)}: i = {i}; break;\n");
                    sb.Append("  }\n"); Do("Choice", Arg(Shape(t)), "i", "(int64_t)*p"); break;
                case Kind.Sum:
                    sb.Append("  switch (p->tag) {\n");
                    for (int i = 0; i < t.Cases.Length; i++)
                    {
                        sb.Append($"  case {i}: {{\n");
                        Do("BeginCase", Arg(Shape(t)), i.ToString());
                        sb.Append($"  {C(t.Cases[i])}* q = &{CaseAt(t, "(*p)", i)}; (void)q;\n");
                        Members(t.Cases[i], "q->");
                        Do("EndCase", Arg(Shape(t)), i.ToString());
                        sb.Append("  break; }\n");
                    }
                    sb.Append("  }\n"); break;
                default:
                    if (Deriving.WhyNotShape(t) is { } why) { Errors.Add(why); break; }
                    if (t.IsObject) { sb.Append("  if (!*p) { "); Do("Null"); sb.Append("  return; }\n"); }
                    Members(t, t.IsObject ? $"(({ObjectStruct(t)}*)*p)->" : "p->"); break;
            }
            _code.Append($"{head} {{ // {t}\n{sb}}}\n");
        });
        return name;
    }

    // ---- reading ----

    /// <summary>Result&lt;T, E&gt; f(R* w)</summary>
    private string ShapeReader(Ty t, Ty reader, Ty error)
    {
        var name = $"rd{t.Stamp}_{reader.Stamp}";
        if (!_made.Add(name)) return name;
        var ret = Ty.Named(TyKind.Struct, SystemType("Result", 2), [t, error]);
        var head = $"static {C(ret)} {name}({C(reader)}* w)";
        _protos.Append(head + ";\n");
        _work.Enqueue(() =>
        {
            var iface = Ty.Named(TyKind.Interface, SystemType("IShapeReader", 1), [error]);
            var sb = new StringBuilder();
            void Put(string text) => sb.Append(text); // the text is complete before it is added, so calls inside it come first
            var drops = new List<string>();
            int n = 0;
            string Arg(string shape) => $"({C(Ty.Of(SystemType("Shape")))}){{ {ShapeArg(shape)} }}";
            // Runs a call that may fail and returns the name of its result.
            string Try(string call, Ty value)
            {
                var r = "r" + n++;
                Put($"  {C(Ty.Named(TyKind.Struct, SystemType("Result", 2), [value, error]))} {r} = {call}; if ({r}.f_failed) {{ ret.f_failed = true; ret.f_error = {r}.f_error; goto done; }}\n");
                return r + ".f_value";
            }
            string Do(string method, params string[] args)
            {
                var m = iface.Def!.GetMembers(method).OfType<IMethodSymbol>().Single();
                return Try(Visit(reader, iface, method, args), Signature.ReturnTy(m).Args[0].Subst(iface.Map));
            }
            void Fail(string method, params string[] args) => Put($"  ret.f_failed = true; ret.f_error = {Visit(reader, iface, method, args)}; goto done;\n");
            string Read(Ty x) => Try($"{ShapeReader(x, reader, error)}(w)", x);
            string Var(Ty x, string v)
            {
                sb.Insert(0, $"  {C(x)} {v} = {(C(x) is var c && ZeroOf(x) == "0" ? "0" : "{0}")};\n");
                if (x.NeedsDrop) drops.Add($"  {Drop(x, "&" + v)};\n");
                return v;
            }
            string Integer(string v) => t.Kind == TyKind.Int ? $"({C(t)}){v}" : v;

            // Reads the members of a record or case into variables; `build` puts them together.
            void Members(Ty owner, Action<List<Member>, Func<Member, string>> build)
            {
                var shape = Arg(Shape(owner));
                var all = Deriving.Of(owner).Members.ToList();
                var shown = Shown(owner);
                foreach (var m in all) { Var(m.Type, "m" + all.IndexOf(m)); sb.Insert(0, $"  bool h{all.IndexOf(m)} = false;\n"); }
                Do("BeginRecord", shape);
                Put("  for (;;) {\n");
                var at = Do("NextMember", shape);
                Put($"  if ({at} < 0) break;\n  switch ({at}) {{\n");
                for (int i = 0; i < shown.Count; i++)
                {
                    int k = all.IndexOf(shown[i]);
                    Put($"  case {i}: {{\n");
                    if (shown[i].Nullable) { var isNull = Do("ReadNull"); Put($"  if ({isNull}) {{ h{k} = true; break; }}\n"); }
                    var v = Read(shown[i].Type);
                    Put($"  {Drop(shown[i].Type, "&m" + k)}; m{k} = {v}; h{k} = true; break; }}\n");
                }
                Put("  }\n  }\n");
                for (int k = 0; k < all.Count; k++)
                {
                    var m = all[k];
                    if (m.HasDefault) Put($"  if (!h{k}) m{k} = {Copied(m.Default, m.Type)};\n");
                    else if (!m.Optional) { Put($"  if (!h{k}) {{\n"); Fail("Missing", shape, shown.IndexOf(m).ToString()); Put("  }\n"); }
                }
                build(all, m => $"m{all.IndexOf(m)}");
            }

            if (t == UnitTy) { }
            else if (t.IsBorrow) { Errors.Add($"a value read from outside cannot be `{t}`: it has to own its parts"); }
            else if (IsShaped(t)) Put($"  ret = {Shaped(t, "ReadShape", reader, error)}(w);\n");
            else if (t.Def.IsRefinement())
            {
                var under = t.OwnFields[0].Type;
                Var(under, "v");
                Put($"  v = {Read(under)};\n");
                var check = t.Def!.GetMembers("Check").OfType<IMethodSymbol>().First();
                Put($"  if (!{Function(MethodRef.Of(check))}(v)) {{\n");
                Fail("Invalid", Arg(Shape(under)), StrLit("must satisfy " + (SymbolFacts.Syntax(check) as MethodDeclarationSyntax)?.ExpressionBody?.Expression));
                Put($"  }}\n  ret.f_value.{t.OwnFields[0].Name} = {Take(under, "v")};\n");
            }
            else switch (KindOf(t))
            {
                case Kind.Bool: Put($"  ret.f_value = {Do("ReadBool")};\n"); break;
                case Kind.Int: Put($"  ret.f_value = {Integer(Do("ReadInt", t.Bits == 64 ? "INT64_MIN" : $"-{1L << (t.Bits - 1)}ll", t.Bits == 64 ? "INT64_MAX" : $"{(1L << (t.Bits - 1)) - 1}ll"))};\n"); break;
                case Kind.UInt: Put($"  ret.f_value = {Integer(Do("ReadUInt", t.Bits == 64 ? "UINT64_MAX" : $"{(1UL << t.Bits) - 1}ull"))};\n"); break;
                case Kind.Float: Put($"  ret.f_value = {Do("ReadFloat")};\n"); break;
                case Kind.Char: Put($"  ret.f_value = {Do("ReadChar")};\n"); break;
                case Kind.Text: Put($"  ret.f_value = {Do("ReadText")};\n"); break;
                case Kind.Optional:
                {
                    var isNull = Do("ReadNull");
                    Put($"  if (!{isNull}) {{\n");
                    var v = Read(t.Args[0]);
                    if (t.Kind != TyKind.Sum) Put($"  ret.f_value.f_hasValue = true; ret.f_value.f_value = {v};\n");
                    else
                    {
                        int some = t.Cases.Select((c, i) => (c, i)).First(x => x.c.OwnFields.Length > 0).i;
                        Put($"  {C(t.Cases[some])} s = {{ {v} }}; {Build(t, some, "s", "ret.f_value")}");
                    }
                    Put("  }"); 
                    if (t.Kind == TyKind.Sum) Put($" else ret.f_value.tag = {t.Cases.Select((c, i) => (c, i)).First(x => x.c.OwnFields.Length == 0).i};");
                    Put("\n");
                    break;
                }
                case Kind.Sequence:
                {
                    Var(t, "v");
                    sb.Insert(0, "  int64_t cap = 0;\n");
                    if (t.Elem == Ty.U8 && Overrides(reader, iface, "ReadBytes")) { var whole = Do("ReadBytes"); Put($"  if ({whole}.p) {{ ret.f_value = {whole}; goto done; }}\n"); }
                    Do("BeginSequence");
                    Put("  for (;;) {\n");
                    Put($"  if (!{Do("NextItem")}) break;\n");
                    var v = Read(t.Elem!);
                    Put($"  if (v.len == cap) {{ cap = cap ? cap * 2 : 4; v.p = bs_realloc(v.p, cap * (int64_t)sizeof *v.p); }}\n  v.p[v.len++] = {v};\n  }}\n");
                    Put("  if (!v.p) v.p = bs_array(0, sizeof *v.p);\n");
                    Put($"  ret.f_value = v; memset(&v, 0, sizeof v);\n");
                    break;
                }
                case Kind.Tuple:
                    Var(t, "v");
                    Do("BeginSequence");
                    foreach (var f in t.OwnFields)
                    {
                        Put($"  if (!{Do("NextItem")}) {{\n"); Fail("Invalid", Arg(Shape(t)), StrLit($"expected {t.OwnFields.Length} items")); Put("  }\n");
                        Put($"  v.{f.Name} = {Read(f.Type)};\n");
                    }
                    Put($"  if ({Do("NextItem")}) {{\n"); Fail("Invalid", Arg(Shape(t)), StrLit($"expected {t.OwnFields.Length} items")); Put("  }\n");
                    Put("  ret.f_value = v; memset(&v, 0, sizeof v);\n");
                    break;
                case Kind.Choice:
                    Put($"  static const {C(t)} values[] = {{ {string.Join(", ", Choices(t).Select(f => Constant(f.ConstantValue, t)).DefaultIfEmpty("0"))} }};\n");
                    Put($"  ret.f_value = values[{Do("ReadChoice", Arg(Shape(t)))}];\n");
                    break;
                case Kind.Sum:
                {
                    var which = Do("BeginCase", Arg(Shape(t)));
                    Put($"  switch ({which}) {{\n");
                    for (int i = 0; i < t.Cases.Length; i++)
                    {
                        Put($"  case {i}: {{\n");
                        Put($"  {C(t.Cases[i])} s = {Read(t.Cases[i])}; {Build(t, i, "s", "ret.f_value")}  break; }}\n");
                    }
                    Put("  }\n");
                    Put("  {\n");
                    var end = "r" + n;
                    // The value is complete, so a failure at the end has to free it.
                    Put($"  {C(Ty.Named(TyKind.Struct, SystemType("Result", 2), [Ty.Of(SystemType("Unit")), error]))} {end} = {Visit(reader, iface, "EndCase", Arg(Shape(t)), which)}; if ({end}.f_failed) {{ {Drop(t, "&ret.f_value")}; ret.f_failed = true; ret.f_error = {end}.f_error; goto done; }}\n  }}\n");
                    break;
                }
                default:
                    if (Deriving.WhyNotShape(t) is { } why) { Errors.Add(why); break; }
                    Members(t, (all, at) =>
                    {
                        if (t.Kind == TyKind.Case || t.Method != null) { foreach (var m in all) Put($"  ret.f_value.{m.Field} = {Take(m.Type, at(m))};\n"); return; }
                        var ctor = Deriving.Of(t).Constructor;
                        if (t.IsObject) Put($"  ret.f_value = bs_new({TypeInfo(t)});\n");
                        if (ctor != null && !(ctor.IsImplicitlyDeclared && ctor.Parameters.IsEmpty && (!t.IsObject || _bodies(ctor.OriginalDefinition) is null)))
                        {
                            var by = ctor.Parameters.Select(p => (P: p, M: all.First(m => m.Parameter == p.Ordinal)));
                            var args = by.Select(x => Signature.ParamTy(x.P.OriginalDefinition).Subst(t.Map) is { IsBorrow: false } own ? Take(own, at(x.M)) : at(x.M));
                            Put($"  {Function(new MethodRef(ctor.OriginalDefinition, t.Args))}({string.Join(", ", args.Prepend(t.IsObject ? "ret.f_value" : "&ret.f_value"))});\n");
                        }
                        foreach (var m in all.Where(m => m.Parameter < 0))
                        {
                            var slot = t.IsObject ? $"(({ObjectStruct(t)}*)ret.f_value)->{m.Field}" : "ret.f_value." + m.Field;
                            Put($"  if (h{all.IndexOf(m)}) {{ {Drop(m.Type, "&" + slot)}; {slot} = {Take(m.Type, at(m))}; }}\n");
                        }
                    });
                    break;
            }
            _code.Append($"{head} {{ // {t}\n  {C(ret)} ret = {{0}};\n{sb}done:;\n{string.Concat(drops)}  return ret;\n}}\n");
        });
        return name;
    }

    // ---- services ----

    private Ty Fallible(Ty value, Ty error) => Ty.Named(TyKind.Struct, SystemType("Result", 2), [value, error]);
    private static Ty UnitTy => Ty.Of(SystemType("Unit"));

    /// <summary>Result&lt;Unit, E&gt; f(bs_obj* service, int32_t method, R* r, W* w): reads the arguments, calls, and writes what came back.</summary>
    private string Invoker(Ty service, Ty reader, Ty writer, Ty error)
    {
        var name = $"iv{service.Stamp}_{reader.Stamp}_{writer.Stamp}";
        if (!_made.Add(name)) return name;
        var ret = Fallible(UnitTy, error);
        var head = $"static {C(ret)} {name}(bs_obj* s, int32_t method, {C(reader)}* r, {C(writer)}* w)";
        _protos.Append(head + ";\n");
        if (!service.Def.IsShareableService()) Errors.Add($"`{service}` cannot be called through its shape: it is not a `shareable service`");
        _work.Enqueue(() =>
        {
            var sb = new StringBuilder();
            var methods = Deriving.Methods(service);
            for (int i = 0; i < methods.Count; i++)
            {
                var m = new MethodRef(methods[i], service.Args);
                Ty args = Ty.ArgumentsOf(m, true), taken = Ty.ArgumentsOf(m, false), result = Signature.ReturnTy(m.Def).Subst(m.Map);
                if (Deriving.ErrorOf(m.Def)?.Subst(m.Map) is { } e && e != error) Errors.Add($"`{service}.{m.Def.Name}` fails with `{e}`, and here a method can only fail with `{error}`");
                var passed = args.OwnFields.Select((f, k) => taken.OwnFields[k].Type.IsBorrow ? "a.f_value." + f.Name : Take(f.Type, "a.f_value." + f.Name));
                var types = taken.OwnFields.Select(f => C(f.Type)).Prepend("bs_obj*");
                int slot = InterfaceSlots(service).FindIndex(x => SymbolEqualityComparer.Default.Equals(x, m.Def));
                var call = $"(({C(result)}(*)({string.Join(", ", types)}))bs_itab(s, {TypeInfo(service)})[{slot}])({string.Join(", ", passed.Prepend("s"))})";
                sb.Append($"  case {i}: {{ // {m.Def.Name}\n  {C(Fallible(args, error))} a = {ShapeReader(args, reader, error)}(r); if (a.f_failed) {{ ret.f_failed = true; ret.f_error = a.f_error; break; }}\n");
                var value = Deriving.ResultOf(m.Def)?.Subst(m.Map);
                if (result.Kind == TyKind.Void) sb.Append($"  {call};\n");
                else
                {
                    bool fails = Deriving.ErrorOf(m.Def) != null;
                    sb.Append($"  {C(result)} v = {call};\n");
                    if (fails) sb.Append("  if (v.f_failed) { ret.f_failed = true; ret.f_error = v.f_error; } else {\n");
                    if (value != null) sb.Append($"  {ShapeWriter(value, writer)}(&v{(fails ? ".f_value" : "")}, w); {(value.NeedsDrop ? Drop(value, "&v" + (fails ? ".f_value" : "")) + ";" : "")}\n");
                    if (fails) sb.Append("  }\n");
                }
                sb.Append($"  {(args.NeedsDrop ? Drop(args, "&a.f_value") + ";" : "")} break; }}\n");
            }
            _code.Append($"{head} {{ // {service}\n  {C(ret)} ret = {{0}};\n  switch (method) {{\n{sb}  default: bs_index_fail(method, {methods.Count});\n  }}\n  return ret;\n}}\n");
        });
        return name;
    }

    /// <summary>bs_obj* f(P proxy): a layer whose methods all call `proxy.Call`.</summary>
    private string Proxy(Ty service, Ty proxy)
    {
        var name = $"px{service.Stamp}_{proxy.Stamp}";
        if (!_made.Add(name)) return name;
        _protos.Append($"static bs_obj* {name}({C(proxy)} p);\nextern const bs_type {name}_type;\n");
        if (service.Def.IsShareableService() && proxy.WhyNotShareable() is { } why) Errors.Add($"`{service}` is a shareable service, so its proxy has to be shareable too: {why}");
        var iface = proxy.Def?.AllInterfaces.Where(i => i.Name == "IProxy").Select(i => Ty.Of(i).Subst(proxy.Map)).FirstOrDefault();
        if (iface is null) { Errors.Add($"`{proxy}` does not implement `IProxy`"); return name; }
        _work.Enqueue(() =>
        {
            Ty error = iface.Args[0];
            C(proxy);
            _code.Append($"struct {name}_o {{ bs_obj h; {C(proxy)} p; }};\n");
            var target = Implementation(proxy, iface, iface.Def!.GetMembers("Call").OfType<IMethodSymbol>().Single())!;
            var entries = new List<string>();
            foreach (var x in InterfaceSlots(service))
            {
                int i = Deriving.Methods(service).FindIndex(y => SymbolEqualityComparer.Default.Equals(x, y));
                if (i < 0) { entries.Add("0"); continue; }
                var m = new MethodRef(x, service.Args);
                Ty args = Ty.ArgumentsOf(m, false), result = Signature.ReturnTy(x).Subst(m.Map);
                var value = Deriving.ResultOf(x)?.Subst(m.Map);
                bool fails = Deriving.ErrorOf(x) != null;
                if (Deriving.ErrorOf(x)?.Subst(m.Map) is { } e && e != error) Errors.Add($"`{service}.{x.Name}` fails with `{e}`, and `{proxy}` with `{error}`");
                if (value is { HoldsViews: true }) { Errors.Add($"`{service}.{x.Name}` returns a borrow, which a proxy has nowhere to keep"); entries.Add("0"); continue; }
                var fn = $"{name}_{i}";
                entries.Add("(void*)" + fn);
                var call = Function(new MethodRef(target.Def.OriginalDefinition, [.. target.Args.Take(target.Args.Length - 2), value ?? UnitTy, args]));
                var failed = fails ? "{ ret.f_failed = true; ret.f_error = r.f_error; return ret; }" : $"bs_unhandled({Show(error, "r.f_error")});";
                var sb = new StringBuilder($"static {C(result)} {fn}({string.Join(", ", args.OwnFields.Select(f => C(f.Type) + " " + f.Name).Prepend("bs_obj* o"))}) {{ // {service}.{x.Name}\n");
                if (result.Kind != TyKind.Void) sb.Append($"  {C(result)} ret = {{0}};\n");
                sb.Append($"  {C(args)} a = {{0}};{string.Concat(args.OwnFields.Select(f => $" a.{f.Name} = {f.Name};"))}\n");
                sb.Append($"  {C(Fallible(value ?? UnitTy, error))} r = {call}({Self(target, $"((struct {name}_o*)o)->p")}, {i}, a);\n");
                if (args.NeedsDrop) sb.Append($"  {Drop(args, "&a")};\n");
                sb.Append($"  if (r.f_failed) {failed}\n");
                if (value != null) sb.Append($"  ret{(fails ? ".f_value" : "")} = r.f_value;\n");
                if (result.Kind != TyKind.Void) sb.Append("  return ret;\n");
                _code.Append(sb).Append("}\n");
            }
            _code.Append($"static void {name}_drop(bs_obj* o) {{ {(proxy.NeedsDrop ? Drop(proxy, $"&((struct {name}_o*)o)->p") + ";" : "")} }}\n");
            _code.Append($"static bs_str {name}_show(bs_obj* o) {{ return {StrLit($"proxy of {service}")}; }}\n");
            _code.Append($"const bs_type {name}_type = {{ {CStr($"proxy of {service}")}, sizeof(struct {name}_o), {name}_drop, 0, 1, (const bs_itable[]){{ {{ {TypeInfo(service)}, (void*[]){{ {string.Join(", ", entries.DefaultIfEmpty("0"))} }} }} }}, {{ (void*){name}_show, 0, 0 }} }};\n");
            _code.Append($"static bs_obj* {name}({C(proxy)} p) {{ bs_obj* o = bs_new(&{name}_type); ((struct {name}_o*)o)->p = p; return o; }}\n");
        });
        return name;
    }

    /// <summary>Statement that stores a finished case in a sum.</summary>
    private string Build(Ty sum, int i, string payload, string target) => sum.IsRecursiveSum
        ? $"{target}.tag = {i}; {target}.box = bs_alloc(sizeof({C(sum.Cases[i])})); *({C(sum.Cases[i])}*){target}.box = {payload};\n"
        : $"{target}.tag = {i}; {target}.u.c{i} = {payload};\n";

    /// <summary>Default value of a parameter as an owned value.</summary>
    private string Copied(object? v, Ty t)
    {
        if (v != null && t.Def?.IsSystem("Nullable", 1) == true) return $"(({C(t)}){{ .f_hasValue = true, .f_value = {Constant(v, t.Args[0])} }})";
        return v is string s ? $"bs_string_clone({StrLit(s)})" : Constant(v, t);
    }
}
