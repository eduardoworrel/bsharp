using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using Microsoft.CodeAnalysis;

namespace BSharp;

/// <summary>Monomorphises MIR and writes one C translation unit. This half covers types: layouts, drop, display, equality, hashing, cloning and dispatch tables.</summary>
public sealed partial class CGen
{
    private readonly List<Action> _late = [];
    private readonly List<Ty> _variant = [];
    private readonly StringBuilder _protos = new(), _data = new(), _code = new();
    private readonly HashSet<string> _made = [];
    private readonly Queue<Action> _work = new();
    private readonly List<Ty> _layouts = [];
    private readonly HashSet<Ty> _laidOut = [];

    /// <summary>Runs <paramref name="make"/> once per key.</summary>
    private void Once(string key, Action make) { if (_made.Add(key)) _work.Enqueue(make); }

    private static string Line(string s) => s + "\n";

    // ---- layouts ----

    public string C(Ty t)
    {
        switch (t.Kind)
        {
            case TyKind.Void: return "void";
            case TyKind.Bool: return "bool";
            case TyKind.Char: return "uint32_t";
            case TyKind.Int: return (t.Signed ? "int" : "uint") + t.Bits + "_t";
            case TyKind.Float: return t.Bits == 32 ? "float" : "double";
            case TyKind.String: return "bs_str";
            case TyKind.Enum: return C(Underlying(t));
            case TyKind.Class or TyKind.Interface: return "bs_obj*";
            case TyKind.Delegate: return "bs_fn*";
            case TyKind.View: return C(t.Elem!);
            case TyKind.Pointer or TyKind.Ref: return t.Elem!.Kind == TyKind.Void ? "void*" : C(t.Elem!) + "*";
            case TyKind.Array or TyKind.Struct or TyKind.Case or TyKind.Sum:
                if (_laidOut.Add(t)) _layouts.Add(t);
                return "t" + t.Stamp;
        }
        throw new InvalidOperationException("type without a C form: " + t);
    }

    private static Ty Underlying(Ty t) => t.Kind == TyKind.Enum ? Ty.Of(t.Def!.EnumUnderlyingType) : t;

    /// <summary>All instance fields, base class first.</summary>
    private static IEnumerable<(string Name, Ty Type)> Fields(Ty t)
    {
        if (t.BaseClass is { } b) foreach (var f in Fields(b)) yield return f;
        foreach (var f in t.OwnFields) yield return (f.Name, f.Type);
    }

    private string ObjectStruct(Ty t)
    {
        if (_laidOut.Add(t)) _layouts.Add(t);
        return "struct o" + t.Stamp;
    }

    private string Box(Ty t)
    {
        C(t);
        Once("box" + t.Stamp, () => { });
        _boxes.Add(t);
        return "struct b" + t.Stamp;
    }
    private readonly HashSet<Ty> _boxes = [];

    private string Layouts()
    {
        var forward = new StringBuilder();
        var sb = new StringBuilder();
        var done = new HashSet<Ty>();
        void Need(Ty t)
        {
            t = t.Kind == TyKind.View ? t.Bare : t;
            if (t.Kind is TyKind.Array or TyKind.Struct or TyKind.Case or TyKind.Sum) Define(t);
        }
        void Define(Ty t)
        {
            if (!done.Add(t)) return;
            if (t.IsObject)
            {
                var fs = Fields(t).ToList();
                foreach (var f in fs) { C(f.Type); Need(f.Type); }
                sb.Append($"struct o{t.Stamp} {{ bs_obj h; {string.Concat(fs.Select(f => C(f.Type) + " " + f.Name + "; "))}}}; // {t}\n");
                return;
            }
            forward.Append($"typedef struct t{t.Stamp} t{t.Stamp};\n");
            switch (t.Kind)
            {
                case TyKind.Array:
                    var e = C(t.Elem!);
                    sb.Append($"struct t{t.Stamp} {{ {e}* p; int64_t len; }}; // {t}\n");
                    break;
                case TyKind.Struct or TyKind.Case:
                    foreach (var f in t.OwnFields) { C(f.Type); Need(f.Type); }
                    sb.Append($"struct t{t.Stamp} {{ {(t.OwnFields.IsEmpty ? "char _;" : string.Concat(t.OwnFields.Select(f => C(f.Type) + " " + f.Name + "; ")))}}}; // {t}\n");
                    break;
                case TyKind.Sum:
                    if (t.IsRecursiveSum) sb.Append($"struct t{t.Stamp} {{ int32_t tag; void* box; }}; // {t}\n");
                    else
                    {
                        foreach (var c in t.Cases) { C(c); Need(c); }
                        sb.Append($"struct t{t.Stamp} {{ int32_t tag; union {{ {string.Concat(t.Cases.Select((c, i) => $"{C(c)} c{i}; "))}}} u; }}; // {t}\n");
                    }
                    break;
            }
        }
        for (int i = 0; i < _layouts.Count; i++) Define(_layouts[i]);
        foreach (var b in _boxes) sb.Append($"struct b{b.Stamp} {{ bs_obj h; {C(b)} v; }};\n");
        return forward.ToString() + sb;
    }

    // ---- per type functions ----

    private string Fn(string prefix, Ty t, string signature, Func<string> body)
    {
        var name = prefix + t.Stamp;
        if (_made.Add(name))
        {
            _protos.Append("static " + signature.Replace("$", name) + ";\n");
            _work.Enqueue(() => _code.Append($"static {signature.Replace("$", name)} {{ // {t}\n{body()}}}\n"));
        }
        return name;
    }

    private HashSet<INamedTypeSymbol>? _extended;
    /// <summary>A reference to the class always points to that very class, because no other extends it.</summary>
    private bool IsExact(Ty t) => t.Kind == TyKind.Class && !t.Def!.IsAbstract && t.Def.SpecialType == SpecialType.None && !IsSequence(t) && !(_extended ??= Models.Extended()).Contains(t.Def.OriginalDefinition);
    /// <summary>Iterators are subclasses made by the compiler.</summary>
    private static bool IsSequence(Ty t) => t.Def is { Name: "Seq", Arity: 1 };

    /// <summary>Frees the value at an address and leaves it empty.</summary>
    public string Drop(Ty t, string address)
    {
        if (!t.NeedsDrop) return "(void)0";
        if (t.Kind == TyKind.String) return $"bs_str_drop({address})";
        // The test for an empty place is apart from the work, which takes the value: the C compiler then removes the drop of what was moved.
        if (IsExact(t))
        {
            var free = Fn("fobj", t, "void $(bs_obj* o)", () => $"  {ObjectDrop(t)}(o); bs_free_sized(o, sizeof({ObjectStruct(t)}));\n");
            return Fn("dobj", t, "BS_INLINE void $(bs_obj** p)", () => $"  bs_obj* o = *p; if (o) {{ *p = 0; {free}(o); }}\n") + $"({address})";
        }
        if (t.IsObject) return $"bs_obj_drop({address})";
        if (t.Kind == TyKind.Delegate) return $"bs_fn_drop({address})";
        if (t.Kind == TyKind.Array)
        {
            var each = !t.Elem!.NeedsDrop ? "bs_free" : Fn("farr", t, $"void $({C(t.Elem)}* a, int64_t n)", () => $"  for (int64_t i = 0; i < n; i++) {Drop(t.Elem, "&a[i]")};\n  bs_free(a);\n");
            return Fn("drop", t, $"inline void $({C(t)}* p)", () => $"  {C(t)} a = *p; if (a.p) {{ p->p = 0; p->len = 0; {each}(a.p{(t.Elem.NeedsDrop ? ", a.len" : "")}); }}\n") + $"({address})";
        }
        // A small struct, such as a `Result`, is mostly dropped after its value was taken. Inline, the variable needs no address and stays in registers.
        bool small = t.Kind != TyKind.Sum && t.OwnFields.Count(f => f.Type.NeedsDrop) <= 2;
        return Fn("drop", t, $"{(small ? "BS_INLINE " : "")}void $({C(t)}* p)", () =>
        {
            switch (t.Kind)
            {
                case TyKind.Sum:
                    var sb = new StringBuilder("  switch (p->tag) {\n");
                    for (int i = 0; i < t.Cases.Length; i++)
                    {
                        var c = t.Cases[i];
                        if (t.IsRecursiveSum) sb.Append($"    case {i}: if (p->box) {{ {Drop(c, $"({C(c)}*)p->box")}; bs_free(p->box); }} break;\n");
                        else if (c.NeedsDrop) sb.Append($"    case {i}: {Drop(c, "&p->u.c" + i)}; break;\n");
                    }
                    return sb + "    default: break;\n  }\n  memset(p, 0, sizeof *p);\n";
                default:
                    return string.Concat(t.OwnFields.Reverse().Where(f => f.Type.NeedsDrop).Select(f => $"  {Drop(f.Type, "&p->" + f.Name)};\n"));
            }
        }) + $"({address})";
    }

    private string Take(Ty t, string place) => t.IsCopy && !t.NeedsDrop ? place : t.Kind switch
    {
        TyKind.String => $"bs_str_take(&{place})",
        TyKind.Class or TyKind.Interface => $"bs_obj_take(&{place})",
        TyKind.Delegate => $"bs_fn_take(&{place})",
        _ => Fn("take", t, $"BS_INLINE {C(t)} $({C(t)}* p)", () => $"  {C(t)} v = *p; memset(p, 0, sizeof *p); return v;\n") + $"(&{place})",
    };

    private static string CStr(string s)
    {
        var bytes = Encoding.UTF8.GetBytes(s);
        var sb = new StringBuilder("\"");
        foreach (var b in bytes)
        {
            if (b is (byte)'"' or (byte)'\\' or (byte)'?') sb.Append('\\').Append((char)b);
            else if (b is >= 32 and < 127) sb.Append((char)b);
            else sb.Append('\\').Append(System.Convert.ToString(b, 8).PadLeft(3, '0'));
        }
        return sb.Append('"').ToString();
    }

    public static string StrLit(string s) => $"((bs_str){{ (char*){CStr(s)}, {Encoding.UTF8.GetByteCount(s)}, 0 }})";

    // ---- finding members on monomorphic types ----

    public static INamedTypeSymbol? DefOf(Ty t)
    {
        SpecialType s = t.Kind switch
        {
            TyKind.Bool => SpecialType.System_Boolean, TyKind.Char => SpecialType.System_Char, TyKind.String => SpecialType.System_String, TyKind.Array => SpecialType.System_Array,
            TyKind.Float => t.Bits == 32 ? SpecialType.System_Single : SpecialType.System_Double,
            TyKind.Int => (t.Bits, t.Signed) switch
            {
                (8, true) => SpecialType.System_SByte, (8, false) => SpecialType.System_Byte, (16, true) => SpecialType.System_Int16, (16, false) => SpecialType.System_UInt16,
                (32, true) => SpecialType.System_Int32, (32, false) => SpecialType.System_UInt32, (64, true) => SpecialType.System_Int64, _ => SpecialType.System_UInt64,
            },
            _ => SpecialType.None,
        };
        return s == SpecialType.None ? t.Def : Frontend.Library.GetSpecialType(s);
    }

    /// <summary>The method that implements an interface member on a concrete type.</summary>
    private static MethodRef? Implementation(Ty t, Ty iface, IMethodSymbol member)
    {
        for (var c = t; c != null; c = c.BaseClass)
        {
            if (DefOf(c) is not { } def) return null;
            foreach (var i in def.AllInterfaces)
            {
                if (!Stands(Ty.Of(i).Subst(c.Map), iface)) continue;
                var m = i.GetMembers(member.Name).OfType<IMethodSymbol>().First(x => SymbolEqualityComparer.Default.Equals(x.OriginalDefinition, member.OriginalDefinition));
                return def.FindImplementationForInterfaceMember(m) is IMethodSymbol impl ? Overriding(t, impl) ?? MethodRef.Of(impl).Subst(c.Map) : null;
            }
        }
        return null;
    }

    /// <summary>The interface is the other one, or converts to it by variance: `IEnumerable&lt;view Cat>` stands for `IEnumerable&lt;view Animal>`.</summary>
    private static bool Stands(Ty from, Ty to)
    {
        if (from == to) return true;
        if (from.Def is null || !SymbolEqualityComparer.Default.Equals(from.Def.OriginalDefinition, to.Def?.OriginalDefinition) || from.Args.Length != from.Def.TypeParameters.Length) return false;
        for (int i = 0; i < from.Args.Length; i++)
        {
            var (a, b) = (from.Args[i], to.Args[i]);
            if (a == b) continue;
            var variance = from.Def.OriginalDefinition.TypeParameters[i].Variance;
            if (variance == VarianceKind.None || (a.Kind == TyKind.View) != (b.Kind == TyKind.View) || !(variance == VarianceKind.Out ? Is(a.Bare, b.Bare) : Is(b.Bare, a.Bare))) return false;
        }
        return true;
        static bool Is(Ty t, Ty wanted)
        {
            if (!t.IsObject || !wanted.IsObject) return false;
            if (wanted.Def?.SpecialType == SpecialType.System_Object) return true;
            for (var c = t; c != null; c = c.BaseClass) if (c == wanted) return true;
            return wanted.Kind == TyKind.Interface && (Stands(t, wanted) || InterfacesOf(t).Any(i => Stands(i, wanted)));
        }
    }

    private static IEnumerable<Ty> InterfacesOf(Ty t)
    {
        var seen = new HashSet<Ty>();
        for (var c = t; c != null; c = c.BaseClass)
            if (DefOf(c) is { } def)
                foreach (var i in def.AllInterfaces)
                    if (Ty.Of(i).Subst(c.Map) is var ty && seen.Add(ty)) yield return ty;
    }

    private static List<IMethodSymbol> InterfaceSlots(Ty iface) => iface.Def!.GetMembers().OfType<IMethodSymbol>().Where(m => !m.IsStatic).ToList();

    /// <summary>What `t` has in place of a virtual method that a base class gave to an interface.</summary>
    private static MethodRef? Overriding(Ty t, IMethodSymbol impl)
    {
        if (!(impl.IsVirtual || impl.IsAbstract || impl.IsOverride) || !t.IsObject) return null;
        var root = RootOf(impl);
        for (var b = t; b != null; b = b.BaseClass)
            if (b.Def!.GetMembers(impl.Name).OfType<IMethodSymbol>().FirstOrDefault(x => x.IsOverride && !x.IsAbstract && SymbolEqualityComparer.Default.Equals(RootOf(x), root)) is { } x)
                return new MethodRef(x, [.. b.Args, .. x.TypeParameters.Select(Ty.Of)]);
        return null;
    }

    private static MethodRef? OverrideOf(Ty t, string name, int parameters)
    {
        for (var c = t; c != null; c = c.BaseClass)
        {
            if (DefOf(c) is not { SpecialType: not (SpecialType.System_Object or SpecialType.System_Array) } def) return null;
            if (def.GetMembers(name).OfType<IMethodSymbol>().FirstOrDefault(m => m.IsOverride && !m.IsImplicitlyDeclared && m.Parameters.Length == parameters) is { } m) return new MethodRef(m, c.Args);
        }
        return null;
    }

    // ---- virtual tables ----

    private sealed record Slot(IMethodSymbol Root, MethodRef? Impl);
    private readonly Dictionary<Ty, List<Slot>> _slots = [];

    private List<Slot> Slots(Ty t)
    {
        if (_slots.TryGetValue(t, out var l)) return l;
        l = t.BaseClass is { } b ? [.. Slots(b)] : [];
        foreach (var m in t.Def!.GetMembers().OfType<IMethodSymbol>())
        {
            if (m.IsStatic || m.TypeParameters.Length > 0 || !(m.IsVirtual || m.IsAbstract || m.IsOverride)) continue;
            var root = m;
            while (root.OverriddenMethod is { } o) root = o;
            root = root.OriginalDefinition;
            var impl = m.IsAbstract || m.IsImplicitlyDeclared ? null : new MethodRef(m, t.Args);
            int i = l.FindIndex(s => SymbolEqualityComparer.Default.Equals(s.Root, root));
            if (i >= 0) l[i] = l[i] with { Impl = impl }; else l.Add(new(root, impl));
        }
        return _slots[t] = l;
    }

    /// <summary>Type descriptor: identity, size, destructor, interfaces and virtual table.</summary>
    private string TypeInfo(Ty t)
    {
        var name = (t.IsObject ? "ti" : "tb") + t.Stamp;
        if (!_made.Add(name)) return "&" + name;
        _protos.Append($"extern const bs_type {name};\n");
        if (t.Kind == TyKind.Interface && t.Def!.TypeParameters.Any(p => p.Variance != VarianceKind.None)) _variant.Add(t);
        if (t.Kind != TyKind.Interface && t.Def is not { IsAbstract: true }) _described.Add(t);
        _work.Enqueue(() =>
        {
            if (t.Kind == TyKind.Interface) { _data.Append($"const bs_type {name} = {{ {CStr(t.ToString())} }};\n"); return; }
            var size = t.IsObject ? $"sizeof({ObjectStruct(t)})" : $"sizeof({Box(t)})";
            var ifaces = new List<string>();
            var tables = new List<(Ty Interface, string Methods)>();
            if (t.Def is not { IsAbstract: true } || !t.IsObject)
            {
                foreach (var i in InterfacesOf(t))
                {
                    var slots = InterfaceSlots(i);
                    var entries = new List<string>();
                    foreach (var m in slots)
                    {
                        var impl = m.TypeParameters.Length > 0 || m.Name == "Clone" && !t.Args.All(CanClone) ? null : Implementation(t, i, m);
                        entries.Add(impl is null ? "0" : t.IsObject && impl.Def.IsImplicitlyDeclared && m.Name == "Equals" ? "(void*)" + Fn("req", t, "bool $(bs_obj* a, bs_obj* b)", () => $"  return {Equal(t, "a", "b")};\n") : "(void*)" + Adapted(t.IsObject ? Function(impl) : BoxThunk(t, impl), impl, m, "bs_obj*"));
                    }
                    tables.Add((i, $"(void*[]){{ {string.Join(", ", entries.DefaultIfEmpty("0"))} }}"));
                    ifaces.Add($"{{ {TypeInfo(i)}, {tables[^1].Methods} }}");
                }
            }
            List<string> vt = [.. t.IsObject
                ? Slots(t).Select(s => s.Impl is { } m && !(m.Def.ContainingType.SpecialType == SpecialType.System_Object && (s.Root.Name != "ToString" || t.Def!.IsRecord || t.Derives("Show"))) ? "(void*)" + Function(m) : s.Root.Name == "ToString" && s.Root.ContainingType.SpecialType == SpecialType.System_Object ? "(void*)" + ObjectShow(t) : s.Root.ContainingType.SpecialType == SpecialType.System_Object ? s.Root.Name : "0")
                : ["(void*)" + BoxShow(t), "Equals", "GetHashCode"]];
            var b = t.BaseClass is { } bc ? TypeInfo(bc) : "0";
            var drop = t.IsObject ? ObjectDrop(t) : BoxDrop(t);
            // Which interfaces the program uses is known at the end; the ones that stand for others by variance share their tables.
            _late.Add(() =>
            {
            foreach (var other in _variant)
                if (!tables.Any(x => x.Interface == other) && tables.FirstOrDefault(x => Stands(x.Interface, other)) is { Interface: not null } own) ifaces.Add($"{{ {TypeInfo(other)}, {own.Methods} }}");
            _data.Append($"const bs_type {name} = {{ {CStr(t.ToString())}, {size}, {drop}, {b}, {ifaces.Count}, {(ifaces.Count == 0 ? "0" : $"(const bs_itable[]){{ {string.Join(", ", ifaces)} }}")}, {{ {string.Join(", ", vt.Select(x => Dynamic(t, x)).DefaultIfEmpty("0"))} }} }};\n");
            });
        });
        return "&" + name;
    }

    private string ObjectDrop(Ty t) => Fn("odrop", t, "void $(bs_obj* o)", () =>
    {
        var sb = new StringBuilder();
        // Derived destructor first, then its fields, then the base class.
        for (var c = t; c != null; c = c.BaseClass)
        {
            if (c.Def!.GetMembers().OfType<IMethodSymbol>().FirstOrDefault(m => m.MethodKind == MethodKind.Destructor) is { } d) sb.Append($"  {Function(new MethodRef(d, c.Args))}(o);\n");
            foreach (var f in c.OwnFields.Reverse()) if (f.Type.NeedsDrop) sb.Append($"  {Drop(f.Type, $"&(({ObjectStruct(c)}*)o)->{f.Name}")};\n");
        }
        return sb.ToString();
    });

    private string BoxDrop(Ty t) => Fn("bdrop", t, "void $(bs_obj* o)", () => t.NeedsDrop ? $"  {Drop(t, $"&(({Box(t)}*)o)->v")};\n" : "");

    private string BoxShow(Ty t) => Fn("bshow", t, "bs_str $(bs_obj* o)", () => $"  return {Show(t, $"(({Box(t)}*)o)->v")};\n");

    private string ObjectShow(Ty t) => Fn("oshow", t, "bs_str $(bs_obj* o)", () => t.Def!.IsRecord || t.Derives("Show") ? ShowFields(t, $"(({ObjectStruct(t)}*)o)->", Fields(t)) : $"  return {StrLit(t.ToString())};\n");

    /// <summary>Adapts a method of a value type to the object calling convention.</summary>
    private string BoxThunk(Ty t, MethodRef impl)
    {
        if (impl.Def is { IsImplicitlyDeclared: true, Name: "Equals" })
        {
            var other = Shape(impl).Params[1];
            return Fn("bxeq", t, $"bool $(bs_obj* a, {C(other)} b)", () => $"  return {Equal(t, $"(({Box(t)}*)a)->v", "b")};\n");
        }
        var target = Function(impl);
        if (impl.Def.ContainingType.TypeKind == TypeKind.Interface) return target; // default method: `this` is the box itself
        var (ret, ps) = Shape(impl);
        var name = "bx_" + target;
        if (_made.Add(name))
        {
            var args = ps.Skip(1).Select((p, i) => $"{C(p)} a{i}").ToList();
            var self = ps[0].Kind == TyKind.Ref ? $"&(({Box(t)}*)o)->v" : $"(({Box(t)}*)o)->v";
            _protos.Append($"static {C(ret)} {name}({string.Join(", ", args.Prepend("bs_obj* o"))});\n");
            _code.Append($"static {C(ret)} {name}({string.Join(", ", args.Prepend("bs_obj* o"))}) {{ {(ret.Kind == TyKind.Void ? "" : "return ")}{target}({string.Join(", ", args.Select((_, i) => "a" + i).Prepend(self))}); }}\n");
        }
        return name;
    }

    // ---- equality and hash of a value whose type is known only while the program runs ----

    /// <summary>The program compares or hashes something through `object`, an interface or a base class.</summary>
    private bool _dynamicEquality;
    private readonly Dictionary<(Ty, string), string> _dynamic = [];
    /// <summary>What goes in the table of the type for `Equals` and `GetHashCode`; another entry is what it already was.</summary>
    private string Dynamic(Ty t, string entry) => entry is "Equals" or "GetHashCode" ? _dynamicEquality && _dynamic.TryGetValue((t, entry), out var f) ? "(void*)" + f : "0" : entry;

    private bool FillDynamic()
    {
        if (!_dynamicEquality) return false;
        bool more = false;
        foreach (var t in _described.ToList())
        {
            if (_dynamic.ContainsKey((t, "Equals"))) continue;
            more = true;
            _dynamic[(t, "Equals")] = DynamicEqual(t);
            _dynamic[(t, "GetHashCode")] = DynamicHash(t);
        }
        return more;
    }

    private string DynamicEqual(Ty t)
    {
        if (t.IsObject && OverrideOf(t, "Equals", 1) is { } own && own.Def.Parameters[0].Type.SpecialType == SpecialType.System_Object) return Function(own);
        return Fn("dq", t, "bool $(bs_obj* a, bs_obj* b)", () =>
        {
            if (!t.IsObject) return $"  return b && bs_is(b, {TypeInfo(t)}) && {Equal(t, $"(({Box(t)}*)a)->v", $"(({Box(t)}*)b)->v")};\n";
            if (Via(t, SystemInterface("IEquatable", t), "Equals") is { } m) return $"  return a == b || b && bs_is(b, {TypeInfo(t)}) && {Function(m)}(a, b);\n";
            if (!t.Def!.IsRecord && !t.Derives("Eq")) return "  return a == b;\n";
            var o = ObjectStruct(t);
            return "  if (a == b) return true; if (!b || a->type != b->type) return false;\n  return " + string.Join(" && ", Fields(t).Select(f => Equal(f.Type, $"(({o}*)a)->{f.Name}", $"(({o}*)b)->{f.Name}")).DefaultIfEmpty("true")) + ";\n";
        });
    }

    private string DynamicHash(Ty t)
    {
        if (t.IsObject && OverrideOf(t, "GetHashCode", 0) is { } own) return Function(own);
        return Fn("dh", t, "int32_t $(bs_obj* a)", () =>
        {
            if (!t.IsObject) return $"  return (int32_t){Hash(t, $"(({Box(t)}*)a)->v")};\n";
            if (Via(t, SystemInterface("IHashable"), "Hash") is { } m) return $"  return (int32_t){Function(m)}(a);\n";
            if (!t.Def!.IsRecord && !t.Derives("Eq")) return "  return bs_object_hash(a);\n";
            var o = ObjectStruct(t);
            return "  uint64_t h = 7;\n" + string.Concat(Fields(t).Select(f => $"  h = bs_mix(h ^ {Hash(f.Type, $"(({o}*)a)->{f.Name}")});\n")) + "  return (int32_t)h;\n";
        });
    }

    /// <summary>Whether a value of this static type may be of another type with an equality of its own.</summary>
    private bool ComparesDynamically(Ty t) => t.Kind == TyKind.Interface || t.Kind == TyKind.Class && (OverrideOf(t, "Equals", 1) is { } own && own.Def.Parameters[0].Type.SpecialType == SpecialType.System_Object || !IsExact(t) && !IsSequence(t));

    // ---- display, equality, hashing, cloning ----

    private string Self(MethodRef m, string place) => Signature.ThisTy(m.Def)!.Kind == TyKind.Ref ? "&" + place : place;

    /// <summary>Owned text for a value (place is an lvalue).</summary>
    private string Show(Ty t, string place)
    {
        t = t.Bare;
        if (t.Kind == TyKind.String) return $"bs_str_clone_or_empty({place})";
        if (t.IsObject) return $"bs_obj_show({place})";
        if (t.Kind == TyKind.Pointer) return $"bs_uint_to_string((uint64_t)(uintptr_t){place})";
        if (t.Kind == TyKind.Delegate) return StrLit(t.ToString());
        if (OverrideOf(t, "ToString", 0) is { } m) return $"{Function(m)}({Self(m, place)})";
        return Fn("show", t, $"bs_str $({C(t)}* p)", () =>
        {
            switch (t.Kind)
            {
                case TyKind.Enum:
                    var names = t.Def!.GetMembers().OfType<IFieldSymbol>().Where(f => f.HasConstantValue).DistinctBy(f => f.ConstantValue);
                    return $"  switch (*p) {{\n{string.Concat(names.Select(f => $"    case {Convert.ToString(f.ConstantValue, CultureInfo.InvariantCulture)}: return {StrLit(f.Name)};\n"))}{Unnamed(t)}\n";
                case TyKind.Array:
                    return $"  bs_sbuf b = {{0}}; bs_buf_lit(&b, \"[\");\n  for (int64_t i = 0; i < p->len; i++) {{ if (i) bs_buf_lit(&b, \", \"); bs_buf_take(&b, {Show(t.Elem!, "p->p[i]")}); }}\n  bs_buf_lit(&b, \"]\"); return bs_buf_done(&b);\n";
                case TyKind.Sum:
                    return $"  switch (p->tag) {{\n{string.Concat(t.Cases.Select((c, i) => $"    case {i}: return {Show(c, CaseAt(t, "(*p)", i))};\n"))}  }}\n  return {StrLit("")};\n";
                case TyKind.Case:
                    if (t.OwnFields.IsEmpty) return $"  return {StrLit(t.Def!.Name)};\n";
                    return $"  bs_sbuf b = {{0}}; bs_buf_lit(&b, {CStr(t.Def!.Name + "(")});\n{string.Join("  bs_buf_lit(&b, \", \");\n", t.OwnFields.Select(f => $"  bs_buf_take(&b, {Show(f.Type, "p->" + f.Name)});\n"))}  bs_buf_lit(&b, \")\"); return bs_buf_done(&b);\n";
            }
            if (t.Def!.IsSystem("Nullable", 1)) return $"  return p->f_hasValue ? {Show(t.Args[0], "p->f_value")} : {StrLit("")};\n";
            if (t.Def!.Name == "ValueTuple") return $"  bs_sbuf b = {{0}}; bs_buf_lit(&b, \"(\");\n{string.Join("  bs_buf_lit(&b, \", \");\n", t.OwnFields.Select(f => $"  bs_buf_take(&b, {Show(f.Type, "p->" + f.Name)});\n"))}  bs_buf_lit(&b, \")\"); return bs_buf_done(&b);\n";
            if (t.Def!.IsSystem("Result", 2)) return $"  return p->f_failed ? {Show(t.Args[1], "p->f_error")} : {Show(t.Args[0], "p->f_value")};\n";
            if (t.Def.IsRefinement()) return $"  return {Show(t.OwnFields[0].Type, "p->" + t.OwnFields[0].Name)};\n";
            if (t.Def.IsRecord || t.Derives("Show")) return ShowFields(t, "p->", t.OwnFields.Select(f => (f.Name, f.Type)));
            return $"  return {StrLit(t.ToString())};\n";
        }) + $"(&{place})";
    }

    /// <summary>End of the switch that names an enum value: a `[Flags]` value without a name of its own is the list of its parts, and any other is a number.</summary>
    private static string Unnamed(Ty t)
    {
        const string number = "bs_int_to_string((int64_t)*p)";
        if (!t.Def!.GetAttributes().Any(a => a.AttributeClass?.Name == "FlagsAttribute")) return $"    default: return {number};\n  }}";
        var parts = t.Def.GetMembers().OfType<IFieldSymbol>().Where(f => f.HasConstantValue).Select(f => (f.Name, Bits: f.ConstantValue is ulong u ? u : unchecked((ulong)Convert.ToInt64(f.ConstantValue))))
            .Where(f => f.Bits != 0).DistinctBy(f => f.Bits).OrderBy(f => f.Bits).ToList();
        return $"    default: break;\n  }}\n  static const struct {{ const char* name; uint64_t bits; }} names[] = {{ {string.Join(", ", parts.Select(f => $"{{ {CStr(f.Name)}, {f.Bits}ull }}").DefaultIfEmpty("{ \"\", 0 }"))} }};\n"
            + $"  uint64_t left = (uint64_t)(int64_t)*p; bool used[{Math.Max(parts.Count, 1)}] = {{0}};\n"
            + $"  for (int i = {parts.Count - 1}; i >= 0; i--) if ((left & names[i].bits) == names[i].bits) {{ left &= ~names[i].bits; used[i] = true; }}\n"
            + $"  if (left || !*p) return {number};\n  bs_sbuf b = {{0}}; bool any = false;\n"
            + $"  for (int i = 0; i < {parts.Count}; i++) if (used[i]) {{ if (any) bs_buf_lit(&b, \", \"); bs_buf_lit(&b, names[i].name); any = true; }}\n  return bs_buf_done(&b);";
    }

    /// <summary>Name as written in the source, from the name of the C field.</summary>
    private static string DisplayName(Ty t, string field)
    {
        for (var c = t; c != null; c = c.BaseClass)
            foreach (var f in c.OwnFields) if (f.Name == field && f.Symbol is { } s) return (s.CorrespondingTupleField ?? s).AssociatedSymbol?.Name ?? s.Name;
        return field[2..];
    }

    private string ShowFields(Ty t, string prefix, IEnumerable<(string Name, Ty Type)> fields)
        => $"  bs_sbuf b = {{0}}; bs_buf_lit(&b, {CStr(t.Def!.Name + " { ")});\n" + string.Join("  bs_buf_lit(&b, \", \");\n", fields.Select(f => $"  bs_buf_lit(&b, {CStr(DisplayName(t, f.Name) + " = ")}); bs_buf_take(&b, {Show(f.Type, prefix + f.Name)});\n")) + "  bs_buf_lit(&b, \" }\"); return bs_buf_done(&b);\n";

    private string CaseAt(Ty sum, string place, int i) => sum.IsRecursiveSum ? $"(*({C(sum.Cases[i])}*){place}.box)" : $"{place}.u.c{i}";

    private static Ty SystemInterface(string name, params Ty[] args) => Ty.Named(TyKind.Interface, Frontend.Library.GetTypeByMetadataName("System." + name + (args.Length > 0 ? "`" + args.Length : ""))!, [.. args]);

    private MethodRef? Via(Ty t, Ty iface, string method)
    {
        var m = Implementation(t, iface, iface.Def!.GetMembers(method).OfType<IMethodSymbol>().First());
        return m is null || m.Def.IsExtern || m.Def.IsImplicitlyDeclared ? null : m;
    }

    /// <summary>Two values are the same exactly when their bytes are, so an array of them is compared and hashed as a block. Not true of a `double`.</summary>
    private static bool IsBits(Ty t) => t.Kind is TyKind.Int or TyKind.Char or TyKind.Bool or TyKind.Enum;

    private string Equal(Ty t, string a, string b)
    {
        t = t.Bare;
        if (t.IsNumeric || t.Kind is TyKind.Bool or TyKind.Pointer or TyKind.Delegate) return $"({a} == {b})";
        if (t.Kind == TyKind.String) return $"bs_string_equal({a}, {b})";
        if (Via(t, SystemInterface("IEquatable", t), "Equals") is { } m)
        {
            if (t.Kind != TyKind.Class) return $"{Function(m)}({Self(m, a)}, {b})";
            return Fn("eqn", t, "bool $(bs_obj** a, bs_obj** b)", () => $"  return *a && *b ? {Function(m)}(*a, *b) : *a == *b;\n") + $"(&{a}, &{b})";
        }
        if (ComparesDynamically(t)) { _dynamicEquality = true; return $"bs_dynamic_equal({a}, {b})"; }
        return Fn("eq", t, $"bool $({C(t)}* a, {C(t)}* b)", () =>
        {
            string All(IEnumerable<(string Name, Ty Type)> fs, string x, string y) => "  return " + string.Join(" && ", fs.Select(f => Equal(f.Type, x + f.Name, y + f.Name)).DefaultIfEmpty("true")) + ";\n";
            switch (t.Kind)
            {
                case TyKind.Array when IsBits(t.Elem!): return "  return a->len == b->len && !a->p == !b->p && (a->p == b->p || bs_same_bytes((const char*)a->p, (const char*)b->p, (size_t)a->len * sizeof *a->p));\n";
                case TyKind.Array: return $"  if (a->len != b->len || !a->p != !b->p) return false;\n  for (int64_t i = 0; i < a->len; i++) if (!{Equal(t.Elem!, "a->p[i]", "b->p[i]")}) return false;\n  return true;\n";
                case TyKind.Sum: return $"  if (a->tag != b->tag) return false;\n  switch (a->tag) {{\n{string.Concat(t.Cases.Select((c, i) => $"    case {i}: return {Equal(c, CaseAt(t, "(*a)", i), CaseAt(t, "(*b)", i))};\n"))}  }}\n  return true;\n";
                case TyKind.Class:
                    if (!t.Def!.IsRecord && !t.Derives("Eq")) return "  return *a == *b;\n";
                    var o = ObjectStruct(t);
                    return $"  if (*a == *b) return true; if (!*a || !*b || (*a)->type != (*b)->type) return false;\n" + All(Fields(t), $"(({o}*)*a)->", $"(({o}*)*b)->");
            }
            if (t.Def!.IsSystem("Nullable", 1)) return $"  return a->f_hasValue == b->f_hasValue && (!a->f_hasValue || {Equal(t.Args[0], "a->f_value", "b->f_value")});\n";
            return All(t.OwnFields.Select(f => (f.Name, f.Type)), "a->", "b->");
        }) + $"(&{a}, &{b})";
    }

    private string Hash(Ty t, string a)
    {
        t = t.Bare;
        if (t.Kind == TyKind.String) return $"bs_string_hash({a})";
        if (t.Kind is TyKind.Pointer or TyKind.Delegate) return $"bs_mix((uint64_t)(uintptr_t){a})";
        if (t.Kind == TyKind.Enum) return $"bs_mix((uint64_t){a})";
        if (Via(t, SystemInterface("IHashable"), "Hash") is { } m)
            return t.Kind != TyKind.Class ? $"{Function(m)}({Self(m, a)})" : Fn("hashn", t, "uint64_t $(bs_obj** a)", () => $"  return *a ? {Function(m)}(*a) : 7;\n") + $"(&{a})";
        if (ComparesDynamically(t)) { _dynamicEquality = true; return $"bs_dynamic_hash({a})"; }
        return Fn("hash", t, $"uint64_t $({C(t)}* a)", () =>
        {
            string All(IEnumerable<(string Name, Ty Type)> fs, string x) => string.Concat(fs.Select(f => $"  h = bs_mix(h ^ {Hash(f.Type, x + f.Name)});\n"));
            string body = t.Kind switch
            {
                TyKind.Array when IsBits(t.Elem!) => "  h = bs_bytes_hash(a->p, a->len * (int64_t)sizeof *a->p);\n",
                TyKind.Array => $"  for (int64_t i = 0; i < a->len; i++) h = bs_mix(h ^ {Hash(t.Elem!, "a->p[i]")});\n",
                TyKind.Sum => $"  h = bs_mix((uint64_t)a->tag + 1);\n  switch (a->tag) {{\n{string.Concat(t.Cases.Select((c, i) => $"    case {i}: h ^= {Hash(c, CaseAt(t, "(*a)", i))}; break;\n"))}  }}\n",
                TyKind.Class => t.Def!.IsRecord || t.Derives("Eq") ? All(Fields(t), $"(({ObjectStruct(t)}*)*a)->") : "  h = bs_mix((uint64_t)(uintptr_t)*a);\n",
                _ => All(t.OwnFields.Select(f => (f.Name, f.Type)), "a->"),
            };
            return $"  uint64_t h = 7;\n{(t.Kind == TyKind.Class ? "  if (!*a) return h;\n" : "")}{body}  return h;\n";
        }) + $"(&{a})";
    }

    private readonly Dictionary<Ty, bool> _canClone = [];
    /// <summary>`Clone` exists for the type. A generic container of something else keeps its other methods.</summary>
    private bool CanClone(Ty t)
    {
        if (t.Kind == TyKind.View) return !t.Mut; // the borrow is copied, not what it points to
        t = t.Bare;
        if (t.IsCopy || t.Kind == TyKind.String) return true;
        if (_canClone.TryGetValue(t, out var known)) return known;
        _canClone[t] = true;
        if (t.Kind is not (TyKind.Array or TyKind.Delegate) && Via(t, SystemInterface("ICloneable", t), "Clone") != null) return _canClone[t] = t.Args.All(CanClone);
        return _canClone[t] = t.Kind switch
        {
            TyKind.Array => CanClone(t.Elem!),
            TyKind.Sum => t.Cases.All(CanClone),
            TyKind.Struct or TyKind.Case => t.OwnFields.All(f => CanClone(f.Type)),
            TyKind.Class => (t.Def!.IsRecord || t.Derives("Clone")) && Fields(t).All(f => CanClone(f.Type)),
            _ => false,
        };
    }

    /// <summary>A part of a cloned value. What is lent stays lent.</summary>
    private string ClonePart(Ty t, string a) => t.Kind == TyKind.View ? a : Clone(t, a);

    private string Clone(Ty t, string a)
    {
        t = t.Bare;
        if (t.IsCopy) return a;
        if (t.Kind == TyKind.String) return $"bs_string_clone({a})";
        if (t.IsObject || t.Kind is TyKind.Struct or TyKind.Sum or TyKind.Case)
            if (Via(t, SystemInterface("ICloneable", t), "Clone") is { } m)
                return t.Kind != TyKind.Class ? $"{Function(m)}({Self(m, a)})" : Fn("clonen", t, "bs_obj* $(bs_obj** a)", () => $"  return *a ? {Function(m)}(*a) : 0;\n") + $"(&{a})";
        if (t.Kind is TyKind.Delegate or TyKind.Interface || t.Kind == TyKind.Class && !t.Def!.IsRecord && !t.Derives("Clone"))
        {
            Errors.Add($"`{t}` cannot be cloned: implement `ICloneable<{t}>` or add `@derive(Clone)`");
            return a;
        }
        return Fn("clone", t, $"{C(t)} $({C(t)}* a)", () =>
        {
            switch (t.Kind)
            {
                case TyKind.Array: return $"  if (!a->p) return *a;\n  {C(t)} r = {{ bs_alloc(a->len * (int64_t)sizeof *a->p), a->len }};\n  for (int64_t i = 0; i < a->len; i++) r.p[i] = {ClonePart(t.Elem!, "a->p[i]")};\n  return r;\n";
                case TyKind.Sum:
                    return $"  {C(t)} r = {{0}}; r.tag = a->tag;\n  switch (a->tag) {{\n{string.Concat(t.Cases.Select((c, i) => t.IsRecursiveSum
                        ? $"    case {i}: if (a->box) {{ r.box = bs_alloc(sizeof({C(c)})); *({C(c)}*)r.box = {Clone(c, CaseAt(t, "(*a)", i))}; }} break;\n"
                        : $"    case {i}: r.u.c{i} = {Clone(c, "a->u.c" + i)}; break;\n"))}  }}\n  return r;\n";
                case TyKind.Class:
                    var o = ObjectStruct(t);
                    return $"  if (!*a) return 0;\n  bs_obj* r = bs_new({TypeInfo(t)});\n{string.Concat(Fields(t).Select(f => $"  (({o}*)r)->{f.Name} = {ClonePart(f.Type, $"(({o}*)*a)->{f.Name}")};\n"))}  return r;\n";
            }
            return $"  {C(t)} r = {{0}};\n{string.Concat(t.OwnFields.Select(f => $"  r.{f.Name} = {ClonePart(f.Type, "a->" + f.Name)};\n"))}  return r;\n";
        }) + $"(&{a})";
    }

    private string Compare(Ty t, string a, string b)
    {
        t = t.Bare;
        if (t.IsNumeric || t.Kind == TyKind.Bool) return $"(({a} > {b}) - ({a} < {b}))";
        if (t.Kind == TyKind.String) return $"bs_string_compare({a}, {b})";
        if (Via(t, SystemInterface("IComparable", t), "CompareTo") is { } m)
            return t.Kind != TyKind.Class ? $"{Function(m)}({Self(m, a)}, {b})" : Fn("cmpn", t, "int32_t $(bs_obj** a, bs_obj** b)", () => $"  return *a && *b ? {Function(m)}(*a, *b) : (*a != 0) - (*b != 0);\n") + $"(&{a}, &{b})";
        return Fn("cmp", t, $"int32_t $({C(t)}* a, {C(t)}* b)", () =>
        {
            string All(IEnumerable<(string Name, Ty Type)> fs, string x, string y) => string.Concat(fs.Select(f => $"  if ((r = {Compare(f.Type, x + f.Name, y + f.Name)})) return r;\n"));
            string body = t.Kind switch
            {
                TyKind.Array => $"  for (int64_t i = 0; i < a->len && i < b->len; i++) if ((r = {Compare(t.Elem!, "a->p[i]", "b->p[i]")})) return r;\n  r = (a->len > b->len) - (a->len < b->len);\n",
                TyKind.Sum => $"  if (a->tag != b->tag) return a->tag < b->tag ? -1 : 1;\n  switch (a->tag) {{\n{string.Concat(t.Cases.Select((c, i) => $"    case {i}: return {Compare(c, CaseAt(t, "(*a)", i), CaseAt(t, "(*b)", i))};\n"))}  }}\n",
                TyKind.Class => "  if (!*a || !*b) return (*a != 0) - (*b != 0);\n" + All(Fields(t), $"(({ObjectStruct(t)}*)*a)->", $"(({ObjectStruct(t)}*)*b)->"),
                TyKind.Struct or TyKind.Case => All(t.OwnFields.Select(f => (f.Name, f.Type)), "a->", "b->"),
                _ => "",
            };
            return $"  int32_t r = 0;\n{body}  return r;\n";
        }) + $"(&{a}, &{b})";
    }
}
