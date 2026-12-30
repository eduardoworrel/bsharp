using System.Collections.Concurrent;
using System.Collections.Immutable;
using Microsoft.CodeAnalysis;

namespace BSharp;

public enum TyKind
{
    Void, Bool, Char, Int, Float,
    /// <summary>UTF-8 text: { ptr, len, cap } by value.</summary>
    String,
    Array, Struct, Enum,
    /// <summary>Union/enum with payload: tag + payload.</summary>
    Sum,
    /// <summary>Enum case: a record handled by value, inside the sum.</summary>
    Case,
    /// <summary>Class, interface and object: pointer with a type header.</summary>
    Class, Interface,
    Delegate, Pointer,
    /// <summary>Reference to a place (`mut`, `ref`, `in`): pointer.</summary>
    Ref,
    /// <summary>Borrow with the same bits as the value; never freed.</summary>
    View,
    Param,
    Error,
}

/// <summary>B# type after analysis: structural, interned and with explicit borrows.</summary>
public sealed class Ty
{
    public TyKind Kind { get; private init; }
    public INamedTypeSymbol? Def { get; private init; }
    public ImmutableArray<Ty> Args { get; private init; } = [];
    public Ty? Elem { get; private init; }
    public bool Mut { get; private init; }
    public ITypeParameterSymbol? Param { get; private init; }
    public int Bits { get; private init; }
    public bool Signed { get; private init; }
    public int Id { get; private set; }
    public bool HasParams { get; private init; }
    private long _stamp;
    /// <summary>Number for the names of generated C; see <see cref="Stamps"/>.</summary>
    public long Stamp => _stamp != 0 ? _stamp : _stamp = Stamps.Of($"{Kind}{Bits}{Signed}{Mut}{Owned}{(Def is null ? "" : Stamps.Key(Def))}{(Method is null ? "" : $"{Stamps.Key(Method.Def)}<{string.Join(",", Method.Args.Select(a => a.Stamp))}>")}({string.Join(",", Args.Select(a => a.Stamp))}){Elem?.Stamp}{(Param is null ? "" : Stamps.Key(Param))}", IsOwn);
    /// <summary>Exists because of the program: made with one of its types.</summary>
    public bool IsOwn => Def is not null && !Stamps.InLibrary(Def) || Args.Any(a => a.IsOwn) || Elem is { IsOwn: true } || Method is { } m && (!Stamps.InLibrary(m.Def) || m.Args.Any(a => a.IsOwn));
    private string _key = "";

    private static readonly ConcurrentDictionary<string, Ty> s_all = new();
    private static readonly ConcurrentDictionary<ISymbol, int> s_symbolIds = new(SymbolEqualityComparer.Default);
    private static int s_next;

    public static int SymbolId(ISymbol s) => s_symbolIds.GetOrAdd(s, static _ => Interlocked.Increment(ref s_next));

    private static HashSet<string>? s_markedTypes;
    private static HashSet<ISymbol>? s_markedSymbols;
    /// <summary>See <see cref="Analysis.Mark"/>.</summary>
    public static void Mark() { s_markedTypes = [.. s_all.Keys]; s_markedSymbols = new(s_symbolIds.Keys, SymbolEqualityComparer.Default); }
    public static void Release()
    {
        foreach (var k in s_all.Keys) if (s_markedTypes?.Contains(k) == false) s_all.TryRemove(k, out _);
        foreach (var k in s_symbolIds.Keys) if (s_markedSymbols?.Contains(k) == false) s_symbolIds.TryRemove(k, out _);
    }

    private static Ty Intern(string key, Func<Ty> make) => s_all.GetOrAdd(key, k =>
    {
        var t = make();
        t._key = k;
        t.Id = Interlocked.Increment(ref s_next);
        return t;
    });

    private static Ty Prim(TyKind k, int bits = 0, bool signed = false) => Intern($"{k}{bits}{(signed ? "s" : "")}", () => new Ty { Kind = k, Bits = bits, Signed = signed });

    public static readonly Ty Void = Prim(TyKind.Void), Bool = Prim(TyKind.Bool), Char = Prim(TyKind.Char, 32), String = Prim(TyKind.String), Error = Prim(TyKind.Error);
    public static readonly Ty I32 = Prim(TyKind.Int, 32, true), I64 = Prim(TyKind.Int, 64, true), U8 = Prim(TyKind.Int, 8), U32 = Prim(TyKind.Int, 32), U64 = Prim(TyKind.Int, 64), F32 = Prim(TyKind.Float, 32), F64 = Prim(TyKind.Float, 64);

    public static Ty ArrayOf(Ty e) => Intern($"[{e.Id}]", () => new Ty { Kind = TyKind.Array, Elem = e, HasParams = e.HasParams });
    public static Ty PointerTo(Ty e) => Intern($"*{e.Id}", () => new Ty { Kind = TyKind.Pointer, Elem = e, HasParams = e.HasParams });
    public static Ty RefTo(Ty e, bool mut) => e.Kind == TyKind.Ref ? e : Intern($"&{(mut ? "m" : "")}{e.Id}", () => new Ty { Kind = TyKind.Ref, Elem = e, Mut = mut, HasParams = e.HasParams });
    public static Ty ViewOf(Ty e, bool mut = false)
        => e.Kind is TyKind.View or TyKind.Ref or TyKind.Bool or TyKind.Char or TyKind.Int or TyKind.Float or TyKind.Pointer or TyKind.Void or TyKind.Enum || e.Kind == TyKind.Struct && e.Def.IsRefinement() && ViewOf(e.OwnFields[0].Type).Kind != TyKind.View ? e
            : Intern($"v{(mut ? "m" : "")}{e.Id}", () => new Ty { Kind = TyKind.View, Elem = e, Mut = mut, HasParams = e.HasParams });

    public static Ty Named(TyKind kind, INamedTypeSymbol def, ImmutableArray<Ty> args)
        => Intern($"{kind}#{SymbolId(def)}<{string.Join(",", args.Select(a => a.Id))}>", () => new Ty { Kind = kind, Def = def, Args = args, HasParams = args.Any(a => a.HasParams) });

    /// <summary>
    /// The arguments of a service method as one value, for shapes. Its fields are the parameters: as the method takes them,
    /// or each one owned, which is what a reader builds.
    /// </summary>
    public static Ty ArgumentsOf(MethodRef m, bool owned)
        => Intern($"args{(owned ? "!" : "")}#{SymbolId(m.Def)}<{string.Join(",", m.Args.Select(a => a.Id))}>", () => new Ty { Kind = TyKind.Struct, Def = Frontend.Library.GetTypeByMetadataName("System.Runtime.CompilerServices.MethodArguments"), Method = m, Owned = owned });
    /// <summary>Set only by <see cref="ArgumentsOf"/>.</summary>
    public MethodRef? Method { get; private init; }
    public bool Owned { get; private init; }

    public static Ty ParamOf(ITypeParameterSymbol p)
    {
        // Parameter of a partial/override method: the original definition identifies it.
        p = p.OriginalDefinition;
        return Intern($"T#{SymbolId(p)}", () => new Ty { Kind = TyKind.Param, Param = p, HasParams = true });
    }

    public static Ty Of(ITypeSymbol? type)
    {
        switch (type)
        {
            case null: return Void;
            case IArrayTypeSymbol { Rank: > 1 and <= 8 } grid: return Named(TyKind.Struct, Frontend.Library.GetTypeByMetadataName($"System.Runtime.CompilerServices.Array{grid.Rank}`1")!, [Of(grid.ElementType)]);
            case IArrayTypeSymbol a: return ArrayOf(Of(a.ElementType));
            case IPointerTypeSymbol p: return PointerTo(Of(p.PointedAtType));
            case ITypeParameterSymbol tp: return ParamOf(tp);
            case IErrorTypeSymbol: return Error;
        }

        switch (type.SpecialType)
        {
            case SpecialType.System_Void: return Void;
            case SpecialType.System_Boolean: return Bool;
            case SpecialType.System_Char: return Char;
            case SpecialType.System_String: return String;
            case SpecialType.System_SByte: return Prim(TyKind.Int, 8, true);
            case SpecialType.System_Byte: return U8;
            case SpecialType.System_Int16: return Prim(TyKind.Int, 16, true);
            case SpecialType.System_UInt16: return Prim(TyKind.Int, 16);
            case SpecialType.System_Int32: return I32;
            case SpecialType.System_UInt32: return Prim(TyKind.Int, 32);
            case SpecialType.System_Int64: case SpecialType.System_IntPtr: return I64;
            case SpecialType.System_UInt64: case SpecialType.System_UIntPtr: return U64;
            case SpecialType.System_Single: return Prim(TyKind.Float, 32);
            case SpecialType.System_Double: return Prim(TyKind.Float, 64);
        }

        if (type is not INamedTypeSymbol n) return Error;
        if (n.IsAnonymousType)
        {
            var items = n.GetMembers().OfType<IPropertySymbol>().Select(p => Of(p.Type)).ToImmutableArray();
            return Named(TyKind.Struct, Frontend.Library.GetTypeByMetadataName("System.ValueTuple`" + items.Length) ?? throw new NotSupportedException("an anonymous object with more than 7 members"), items);
        }
        if (n.IsTupleType && n.TupleUnderlyingType is { } u) n = u;
        var def = n.OriginalDefinition;
        var args = FlatArgs(n);
        if (def.IsSystem("View", 1)) return ViewOf(args[0]);
        var kind = n.TypeKind switch
        {
            TypeKind.Enum => TyKind.Enum,
            TypeKind.Interface => TyKind.Interface,
            TypeKind.Delegate => TyKind.Delegate,
            TypeKind.Struct => n.IsUnion ? TyKind.Sum : TyKind.Struct,
            TypeKind.Class => def.IsSumCase() ? TyKind.Case : TyKind.Class,
            _ => TyKind.Error,
        };
        return kind == TyKind.Error ? Error : Named(kind, def, args);
    }

    public static ImmutableArray<Ty> FlatArgs(INamedTypeSymbol n)
    {
        var r = ImmutableArray.CreateBuilder<Ty>();
        void Walk(INamedTypeSymbol t)
        {
            if (t.ContainingType != null) Walk(t.ContainingType);
            foreach (var a in t.TypeArguments) r.Add(Of(a));
        }
        Walk(n);
        return r.ToImmutable();
    }

    public static ImmutableArray<ITypeParameterSymbol> FlatParams(INamedTypeSymbol def)
    {
        var r = ImmutableArray.CreateBuilder<ITypeParameterSymbol>();
        void Walk(INamedTypeSymbol t)
        {
            if (t.ContainingType != null) Walk(t.ContainingType);
            r.AddRange(t.TypeParameters);
        }
        Walk(def.OriginalDefinition);
        return r.ToImmutable();
    }

    /// <summary>Substitutes type parameters; the map goes from the parameter (definition) to the type.</summary>
    public Ty Subst(TyMap map)
    {
        if (!HasParams || map.IsEmpty) return this;
        return Kind switch
        {
            TyKind.Param => map.Get(Param!) ?? this,
            TyKind.Array => ArrayOf(Elem!.Subst(map)),
            TyKind.Pointer => PointerTo(Elem!.Subst(map)),
            TyKind.Ref => RefTo(Elem!.Subst(map), Mut),
            TyKind.View => ViewOf(Elem!.Subst(map), Mut),
            _ => Named(Kind, Def!, Args.Select(a => a.Subst(map)).ToImmutableArray()),
        };
    }

    public TyMap Map => _map ??= Def is null ? TyMap.Empty : new TyMap(FlatParams(Def), Args);
    private TyMap? _map;

    /// <summary>The value behind a borrow.</summary>
    public Ty Bare => Kind is TyKind.View or TyKind.Ref ? Elem!.Bare : this;
    public bool IsBorrow => Kind is TyKind.View or TyKind.Ref;
    public bool IsObject => Kind is TyKind.Class or TyKind.Interface;
    public bool IsDecimal => Kind == TyKind.Struct && Def!.SpecialType == SpecialType.System_Decimal;
    public bool IsNumeric => Kind is TyKind.Int or TyKind.Float or TyKind.Char or TyKind.Enum;

    public Ty? BaseClass => Kind == TyKind.Class && Def!.BaseType is { } b ? Of(b).Subst(Map) : null;

    private ImmutableArray<(string Name, Ty Type, IFieldSymbol? Symbol)> _fields;
    /// <summary>Instance fields declared in the type itself, already substituted.</summary>
    public ImmutableArray<(string Name, Ty Type, IFieldSymbol? Symbol)> OwnFields
    {
        get
        {
            if (!_fields.IsDefault) return _fields;
            var b = ImmutableArray.CreateBuilder<(string, Ty, IFieldSymbol?)>();
            if (Method is { } m) foreach (var p in m.Def.Parameters) { var t = Signature.ParamTy(p).Subst(m.Map); b.Add(("a_" + Names.Safe(p.Name), Owned ? t.Bare : t, null)); }
            else if (Def != null && Kind is TyKind.Struct or TyKind.Class or TyKind.Case)
            {
                foreach (var f in Def.GetMembers().OfType<IFieldSymbol>())
                    if (!f.IsStatic && !f.IsConst && !(f.IsImplicitlyDeclared && f.Name.EndsWith(">P"))) b.Add((FieldName(f), Of(f.Type).Subst(Map), f));
                foreach (var p in CapturedPrimaryParameters(Def)) b.Add((CaptureName(p), Of(p.Type).Subst(Map), null));
            }
            return _fields = b.ToImmutable();
        }
    }

    public static string FieldName(IFieldSymbol f)
    {
        f = f.CorrespondingTupleField ?? f;
        int depth = 0;
        if (f.ContainingType.TypeKind == TypeKind.Class) for (var t = f.ContainingType.BaseType; t != null; t = t.BaseType) depth++;
        var name = f.AssociatedSymbol is { } p ? "a_" + p.Name : "f_" + f.Name;
        return Names.Safe(name) + (depth > 1 ? "_" + depth : "");
    }

    /// <summary>Primary constructor parameters used by methods become fields (records already have properties).</summary>
    public static IEnumerable<IParameterSymbol> CapturedPrimaryParameters(INamedTypeSymbol def)
    {
        if (def.IsRecord || def.TypeKind is not (TypeKind.Class or TypeKind.Struct)) yield break;
        foreach (var c in def.InstanceConstructors)
            if (c is Microsoft.CodeAnalysis.CSharp.Symbols.PublicModel.MethodSymbol { UnderlyingMethodSymbol: Microsoft.CodeAnalysis.CSharp.Symbols.SynthesizedPrimaryConstructor pc })
            {
                var captured = pc.GetCapturedParameters().Keys.Select(p => p.Ordinal).ToHashSet();
                foreach (var p in c.Parameters) if (captured.Contains(p.Ordinal)) yield return p;
            }
    }

    public static string CaptureName(IParameterSymbol p) => "p_" + Names.Safe(p.Name) + "_" + Depth(p.ContainingType);

    private static int Depth(INamedTypeSymbol t) { int n = 0; for (var b = t.BaseType; b != null; b = b.BaseType) n++; return n; }

    private ImmutableArray<Ty> _cases;
    public ImmutableArray<Ty> Cases => !_cases.IsDefault ? _cases : _cases = Kind == TyKind.Sum
        ? Def!.InstanceConstructors.Where(c => c.Parameters.Length == 1 && c.IsImplicitlyDeclared).Select(c => Of(c.Parameters[0].Type).Subst(Map)).ToImmutableArray() : [];

    // ---- ownership ----

    private bool? _copy, _drop, _holds;

    /// <summary>Copying the bits duplicates the value safely.</summary>
    public bool IsCopy => _copy ??= ComputeCopy();
    private bool ComputeCopy()
    {
        switch (Kind)
        {
            case TyKind.Void or TyKind.Bool or TyKind.Char or TyKind.Int or TyKind.Float or TyKind.Enum or TyKind.Pointer or TyKind.Error: return true;
            case TyKind.Param: return IsPlain(Param!);
            case TyKind.View: return !Mut;
            case TyKind.Ref: return !Mut;
            case TyKind.Struct or TyKind.Case: _copy = false; return !Def!.IsLinear() && OwnFields.All(f => f.Type.IsCopy);
            case TyKind.Sum: _copy = false; return Cases.All(c => c.IsCopy);
            default: return false;
        }
    }

    /// <summary>A type parameter that only stands for types made of bits: `where T : unmanaged` or `where T : struct, Enum`.</summary>
    private static bool IsPlain(ITypeParameterSymbol p) => p.HasUnmanagedTypeConstraint || p.ConstraintTypes.Any(c => c.SpecialType == SpecialType.System_Enum);

    public bool NeedsDrop => _drop ??= ComputeDrop();
    private bool ComputeDrop()
    {
        switch (Kind)
        {
            case TyKind.String or TyKind.Array or TyKind.Class or TyKind.Interface or TyKind.Delegate: return true;
            case TyKind.Param: return !IsPlain(Param!);
            case TyKind.Struct or TyKind.Case: _drop = true; return OwnFields.Any(f => f.Type.NeedsDrop);
            case TyKind.Sum: _drop = true; return Cases.Any(c => c.NeedsDrop) || IsRecursiveSum;
            default: return false;
        }
    }

    /// <summary>The value may hold a borrow (view, closure with captures, raw pointer).</summary>
    public bool HoldsViews => _holds ??= ComputeHolds();
    /// <summary>`[Owned]` on the parameter or on the one it stands for in an overridden or implemented method.</summary>
    private static bool IsOwned(ITypeParameterSymbol p)
    {
        if (p.HasAttribute("OwnedAttribute")) return true;
        if (p.DeclaringMethod is not { ContainingType: { } type } m) return false;
        if (m.OverriddenMethod is { } o) return IsOwned(o.OriginalDefinition.TypeParameters[p.Ordinal]);
        return type.AllInterfaces.SelectMany(i => i.GetMembers().OfType<IMethodSymbol>()).Any(x => x.TypeParameters.Length > p.Ordinal && (m.Name == x.Name || m.Name.EndsWith("." + x.Name))
            && SymbolEqualityComparer.Default.Equals(type.FindImplementationForInterfaceMember(x)?.OriginalDefinition, m.OriginalDefinition) && x.OriginalDefinition.TypeParameters[p.Ordinal].HasAttribute("OwnedAttribute"));
    }
    private bool ComputeHolds()
    {
        switch (Kind)
        {
            case TyKind.Param: return !Param!.HasUnmanagedTypeConstraint && !IsOwned(Param);
            case TyKind.View or TyKind.Ref or TyKind.Pointer or TyKind.Delegate: return true;
            case TyKind.Array: return Elem!.HoldsViews;
            case TyKind.Interface: _holds = false; return Args.Any(a => a.HoldsViews) || ShowsBorrow;
            case TyKind.Struct or TyKind.Class or TyKind.Case:
                _holds = false;
                if (Def!.HasAttribute("HoldsBorrowsAttribute")) return true;
                // A raw pointer inside a type is an implementation detail: type arguments and safe fields are what count.
                return Args.Any(a => a.HoldsViews) || OwnFields.Any(f => f.Type.Kind != TyKind.Pointer && f.Type.HoldsViews) || (BaseClass is { Def.SpecialType: not SpecialType.System_Object } b && b.HoldsViews) || ShowsBorrow;
            case TyKind.Sum: _holds = false; return Cases.Any(c => c.HoldsViews);
            default: return false;
        }
    }

    private bool? _shows;
    /// <summary>Some borrow is written in the type or in the classes it may stand for, whatever its type parameters are.</summary>
    public bool ShowsBorrow => _shows ??= Shows([]);
    private bool Shows(HashSet<Ty> seen, bool asBase = false)
    {
        if (!seen.Add(this)) return false;
        return Kind switch
        {
            TyKind.View or TyKind.Ref or TyKind.Delegate => true,
            TyKind.Array => Elem!.Shows(seen),
            TyKind.Sum => Cases.Any(c => c.Shows(seen)),
            TyKind.Struct or TyKind.Class or TyKind.Case or TyKind.Interface => Def!.HasAttribute("HoldsBorrowsAttribute") || Args.Any(a => a.Shows(seen))
                || OwnFields.Any(f => f.Type.Kind != TyKind.Pointer && f.Type.Shows(seen)) || BaseClass?.Shows(seen, true) == true
                || !asBase && (Kind == TyKind.Interface || Kind == TyKind.Class && !Def.IsSealed) && Models.Derived(Def).Any(d => Of(d).Shows(seen)),
            _ => false,
        };
    }

    private string? _notShareable;
    private bool _shareKnown;
    /// <summary>Null when several tasks may read the value at the same time; otherwise the reason they may not.</summary>
    public string? WhyNotShareable()
    {
        if (_shareKnown) return _notShareable;
        _shareKnown = true; // recursive types
        return _notShareable = ComputeShare();
    }
    private string? ComputeShare()
    {
        switch (Kind)
        {
            case TyKind.Delegate: return "a stored function may change what it captured";
            case TyKind.Array or TyKind.Pointer or TyKind.View or TyKind.Ref: return Elem!.WhyNotShareable();
            case TyKind.Sum: return Cases.Select(c => c.WhyNotShareable()).FirstOrDefault(x => x != null);
            case TyKind.Struct or TyKind.Case or TyKind.Class or TyKind.Interface:
                if (Def!.HasAttribute("ShareableAttribute") || Def.IsShareableService()) return null;
                if (Def.IsService()) return $"`{Def.Name}` is not a `shareable service`";
                foreach (var f in OwnFields) if (f.Type.WhyNotShareable() is { } w) return $"`{Def.Name}.{f.Symbol?.AssociatedSymbol?.Name ?? f.Symbol?.Name ?? f.Name}`: {w}";
                if (BaseClass is { } b && b.Def!.SpecialType != SpecialType.System_Object && b.WhyNotShareable() is { } bw) return bw;
                if (Kind == TyKind.Struct || Kind == TyKind.Case || Def.IsSealed) return null;
                return Models.Derived(Def).Select(d => Of(d).WhyNotShareable()).FirstOrDefault(x => x != null);
            default: return null;
        }
    }

    /// <summary>Declared with `@derive(trait)`.</summary>
    public bool Derives(string trait) => Kind == TyKind.Case ? Of(Def!.ContainingType).Derives(trait) : Def?.GetAttributes().Any(a => a.AttributeClass?.Name == "deriveAttribute"
        && a.ConstructorArguments is [{ Kind: TypedConstantKind.Array } args] && args.Values.Any(v => (v.Value as ITypeSymbol)?.Name == trait)) == true;

    private bool? _recursive;
    /// <summary>The sum contains itself by value: case payloads go to the heap.</summary>
    public bool IsRecursiveSum => _recursive ??= Kind == TyKind.Sum && Cases.Any(c => ReachesByValue(c, this, []));
    private static bool ReachesByValue(Ty t, Ty target, HashSet<Ty> seen)
    {
        if (t == target) return true;
        if (!seen.Add(t)) return false;
        return t.Kind switch
        {
            TyKind.Struct or TyKind.Case => t.OwnFields.Any(f => ReachesByValue(f.Type, target, seen)),
            TyKind.Sum => t.Cases.Any(c => ReachesByValue(c, target, seen)),
            _ => false,
        };
    }

    /// <summary>Dimensions of an array, 0 for other types.</summary>
    public int Rank => Kind == TyKind.Array ? 1 : Kind == TyKind.Struct && Def is { Name: ['A', 'r', 'r', 'a', 'y', >= '2' and <= '8'], Arity: 1 } && Def.ContainingNamespace.Name == "CompilerServices" ? Def.Name[^1] - '0' : 0;

    public override string ToString() => Kind switch
    {
        TyKind.Void => "void", TyKind.Bool => "bool", TyKind.Char => "char", TyKind.String => "string", TyKind.Error => "?",
        TyKind.Int => (Bits, Signed) switch { (8, false) => "byte", (8, true) => "sbyte", (16, true) => "short", (16, false) => "ushort", (32, true) => "int", (32, false) => "uint", (64, true) => "long", _ => "ulong" },
        TyKind.Float => Bits == 32 ? "float" : "double",
        TyKind.Array => Elem + "[]", TyKind.Pointer => Elem + "*", TyKind.View => "view " + Elem, TyKind.Ref => (Mut ? "mut " : "ref ") + Elem,
        TyKind.Param => Param!.Name,
        _ when Method != null => Method.Def.Name,
        TyKind.Case => (Def!.ContainingType?.Name) + "." + Def.Name,
        _ when Def!.IsTupleType || Def.Name == "ValueTuple" => "(" + string.Join(", ", Args) + ")",
        _ when Rank > 1 => $"{Args[0]}[{new string(',', Rank - 1)}]",
        _ when Def.Name == "Nullable" && Args.Length == 1 => Args[0] + "?",
        _ => Def.Name + (Args.IsEmpty ? "" : "<" + string.Join(", ", Args) + ">"),
    };
}

public sealed class TyMap
{
    public static readonly TyMap Empty = new([], []);
    private readonly Dictionary<ITypeParameterSymbol, Ty> _map = new(SymbolEqualityComparer.Default);
    public TyMap(ImmutableArray<ITypeParameterSymbol> ps, ImmutableArray<Ty> args)
    {
        for (int i = 0; i < ps.Length && i < args.Length; i++) _map[ps[i].OriginalDefinition] = args[i];
    }
    /// <summary>The same with more parameters.</summary>
    public TyMap With(ImmutableArray<ITypeParameterSymbol> ps, ImmutableArray<Ty> args)
    {
        var r = new TyMap(ps, args);
        foreach (var (p, t) in _map) r._map.TryAdd(p, t);
        return r;
    }
    public bool IsEmpty => _map.Count == 0;
    public Ty? Get(ITypeParameterSymbol p) => _map.GetValueOrDefault(p);
}

public static class SymbolFacts
{
    public static bool IsSystem(this INamedTypeSymbol t, string name, int arity) => t.Name == name && t.Arity == arity && t.ContainingType is null
        && t.ContainingNamespace is { Name: "System", ContainingNamespace.IsGlobalNamespace: true };

    public static bool IsIn(this INamedTypeSymbol t, string ns, string name) => t.Name == name && t.ContainingNamespace?.ToDisplayString() == ns;

    public static bool IsSumCase(this INamedTypeSymbol t) => t.IsRecord && t.ContainingType is { IsUnion: true } o
        && Syntax(o) is Microsoft.CodeAnalysis.CSharp.Syntax.UnionDeclarationSyntax { Keyword.Text: "enum" }
        && Syntax(t) is Microsoft.CodeAnalysis.CSharp.Syntax.RecordDeclarationSyntax { Keyword.Text: "" };

    public static SyntaxNode? Syntax(ISymbol s) => s.OriginalDefinition.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax();

    public static bool IsService(this ITypeSymbol? t) => t is INamedTypeSymbol { TypeKind: TypeKind.Interface } n
        && Syntax(n) is Microsoft.CodeAnalysis.CSharp.Syntax.InterfaceDeclarationSyntax { Keyword.Text: "service" };

    public static bool IsShareableService(this ITypeSymbol? t) => t.IsService() && ((Microsoft.CodeAnalysis.CSharp.Syntax.InterfaceDeclarationSyntax)Syntax(t!)!).Modifiers.Any(m => m.Text == "shareable");

    /// <summary>A constructor or an operator that says `fails`: neither can give an error back.</summary>
    public static bool CannotFail(IMethodSymbol m) => m.MethodKind is MethodKind.Constructor or MethodKind.UserDefinedOperator or MethodKind.Conversion && Signature.ClauseTypes(m, "fails").Any();

    public static bool IsRefinement(this ITypeSymbol? t) => t is INamedTypeSymbol { TypeKind: TypeKind.Struct } n
        && Syntax(n) is Microsoft.CodeAnalysis.CSharp.Syntax.StructDeclarationSyntax { Keyword.Text: "type" };

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<ISymbol, object> s_iterators = new();
    /// <summary>The body has `yield` and the result is a `Seq&lt;T&gt;`.</summary>
    public static bool IsIterator(this IMethodSymbol m) => m.ReturnType is INamedTypeSymbol { Name: "Seq", Arity: 1 } r && r.ContainingNamespace?.ToDisplayString() == "System.Collections.Generic"
        && (bool)s_iterators.GetValue(m.OriginalDefinition, d => Syntax(d) is { } s && s.DescendantNodes(n => n == s || n is not (Microsoft.CodeAnalysis.CSharp.Syntax.LocalFunctionStatementSyntax or Microsoft.CodeAnalysis.CSharp.Syntax.AnonymousFunctionExpressionSyntax))
            .Any(n => n is Microsoft.CodeAnalysis.CSharp.Syntax.YieldStatementSyntax));

    public static bool HasAttribute(this ISymbol s, string name) => s.GetAttributes().Any(a => a.AttributeClass?.Name == name);
    public static bool IsLinear(this ITypeSymbol s) => s.HasAttribute("LinearAttribute");
    public static bool IsMoveParam(this IParameterSymbol p) => p.HasAttribute("moveAttribute");
}

public static class Names
{
    public static string Safe(string s)
    {
        var sb = new System.Text.StringBuilder(s.Length);
        foreach (char c in s) sb.Append(char.IsAsciiLetterOrDigit(c) || c == '_' ? c : '_');
        return sb.ToString();
    }
}
