using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using BinaryOperatorKind = Microsoft.CodeAnalysis.Operations.BinaryOperatorKind;
using UnaryOperatorKind = Microsoft.CodeAnalysis.Operations.UnaryOperatorKind;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

namespace BSharp;

public sealed partial class Lowering
{
    // ---- receiver and arguments ----

    private static bool IsRootType(INamedTypeSymbol? t) => t is { SpecialType: SpecialType.System_Object or SpecialType.System_ValueType or SpecialType.System_Enum };

    private CallKind KindOf(IMethodSymbol m, IOperation recv) => recv.Syntax is BaseExpressionSyntax ? CallKind.Direct : KindOf(m, Ty.Of(recv.Type).Bare);

    private static CallKind KindOf(IMethodSymbol m, Ty recv)
    {
        if (m.ContainingType is { IsExtension: true }) return CallKind.Direct;
        if (recv.Kind == TyKind.Param) return CallKind.Constrained;
        if (!recv.IsObject && (IsRootType(m.ContainingType) || m.ContainingType.TypeKind == TypeKind.Interface)) return CallKind.Constrained;
        if (m.ContainingType.TypeKind == TypeKind.Interface) return CallKind.Interface;
        return recv.IsObject && (m.IsVirtual || m.IsAbstract || m.IsOverride && !m.IsSealed) && recv.Def is not { IsSealed: true } ? CallKind.Virtual : CallKind.Direct;
    }

    /// <summary>The receiver for an already computed place, in the mode the method asks for.</summary>
    private Operand ReceiverOf(Place p, IMethodSymbol m, bool mut = false)
    {
        p = Strip(p);
        if (Signature.Extended(m) is { } x) return Signature.ParamTy(x) is { Kind: TyKind.Ref } by ? Operand.Of(by.Mut ? Use.RefMut : Use.RefShare, p) : Borrow(p);
        mut |= Signature.IsMut(m);
        var bare = p.Ty.Bare;
        bool pointer = bare.IsObject || bare.Kind is TyKind.String or TyKind.Delegate or TyKind.Array && KindOf(m, bare) != CallKind.Constrained;
        return pointer ? mut ? Operand.Of(Use.Mut, p) : Borrow(p) : Operand.Of(mut ? Use.RefMut : Use.RefShare, p);
    }

    private Operand Receiver(IOperation op, IMethodSymbol m, bool hoist = false, bool mut = false)
    {
        if (Signature.Extended(m) is { } x) return Argument(x, op);
        if (Signature.Modifier(m, "move")) return Eval(op, Ty.Of(op.Type), implicitMove: IsMoved(op));
        mut |= Signature.IsMut(m);
        var at = mut ? MutPlaceOf(op, hoist) : PlaceOf(op, hoist);
        // The method changes the value itself, not an object that it points to.
        if (mut && at.Ty.Bare.Kind is TyKind.Struct or TyKind.Sum or TyKind.Param) Owned(at, at.Ty.Bare, op);
        return ReceiverOf(at, m, mut);
    }

    /// <summary>A `mut` parameter may replace the whole value, and only the place that owns it can take the new one: a variable that borrows it cannot.</summary>
    private Place Owned(Place p, Ty wanted, IOperation at)
    {
        if (p.Ty is { Kind: TyKind.View, Mut: false } && wanted.Kind != TyKind.View && !p.Ty.Bare.IsCopy) Report("BS1002", at, Describe(at));
        return p;
    }

    private Operand Argument(IParameterSymbol p, IOperation value)
    {
        var ty = Signature.ParamTy(p);
        if (p.HasAttribute("TaskAttribute") || p.HasAttribute("ConcurrentAttribute")) return TaskFunction(p, value, ty);
        switch (ty.Kind)
        {
            case TyKind.Ref:
                if (value is IDiscardOperation) return Operand.Of(Use.RefMut, Hold(new RDefault(ty.Elem!)));
                return ty.Mut ? Operand.Of(Use.RefMut, Owned(MutPlaceOf(value), ty.Elem!, value)) : Operand.Of(Use.RefShare, Strip(PlaceOf(value)));
            case TyKind.View when !p.IsMoveParam(): return Borrowed(value, ty.Elem!);
            default: return Eval(value, ty);
        }
    }

    /// <summary>A function another task will run.</summary>
    private Operand TaskFunction(IParameterSymbol p, IOperation value, Ty ty)
    {
        bool concurrent = p.HasAttribute("ConcurrentAttribute");
        value = Unconverted(value);
        if (value is IDelegateCreationOperation d) return Closure(d, concurrent ? ClosureMode.Concurrent : ClosureMode.Task);
        if (!concurrent) return Eval(value, ty);
        if (value is not IParameterReferenceOperation { Parameter: var q } || !q.HasAttribute("ConcurrentAttribute")) Report("BS6002", value, Describe(value), "a stored function may change what it captured");
        return Borrowed(value, ty.Bare);
    }

    /// <summary>What the call being written already has, for a `$"..."` that is created with some of it: by parameter, and the receiver at -1.</summary>
    private Dictionary<int, Place> _given = [];

    /// <summary>Keeps an argument where the text after it can read it.</summary>
    private Operand Given(int at, Operand o)
    {
        if (o is { Use: not Use.Move, Place: { } p }) { _given[at] = Strip(p); return o; }
        var held = Hold(new RUse(o));
        _given[at] = Strip(held);
        return Take(held);
    }

    private static bool Creates(IOperation op) => Unconverted(op) is IInterpolatedStringHandlerCreationOperation { HandlerCreation: IObjectCreationOperation c }
        && c.Arguments.Any(a => a.Value.DescendantsAndSelf().Any(x => x is IInterpolatedStringHandlerArgumentPlaceholderOperation { PlaceholderKind: not InterpolatedStringArgumentPlaceholderKind.TrailingValidityArgument }));

    private ImmutableArray<Operand> Arguments(IMethodSymbol m, ImmutableArray<IArgumentOperation> args)
    {
        Operand? none = null;
        return Arguments(m, args, ref none);
    }

    private ImmutableArray<Operand> Arguments(IMethodSymbol m, ImmutableArray<IArgumentOperation> args, ref Operand? recv)
    {
        bool creates = args.Any(a => Creates(a.Value));
        var outer = _given;
        if (creates) { _given = []; if (recv != null) recv = Given(-1, recv); }
        var saved = _wantMut;
        _wantMut = false;
        var r = new Operand[args.Length];
        for (int i = 0; i < args.Length; i++)
        {
            var a = args[i];
            bool later = false;
            for (int j = i + 1; j < args.Length; j++) later |= HasEffects(args[j].Value);
            var o = Snapshot(Argument(a.Parameter!, a.Value), later);
            r[a.Parameter!.Ordinal] = creates && later ? Given(a.Parameter.Ordinal, o) : o;
        }
        _given = outer;
        _wantMut = saved;
        return [.. r];
    }

    private ImmutableArray<Operand> ServicesOf(IMethodSymbol m, IOperation at)
    {
        var needs = Signature.Needs(m.OriginalDefinition);
        return needs.IsEmpty ? [] : [.. needs.Select(n => ServiceOperand(n.Def!, at, m.MethodKind == MethodKind.Constructor ? m.ContainingType.Name : m.Name))];
    }

    // ---- calls ----

    private Rvalue? CallValue(IOperation op)
    {
        bool wantMut = _wantMut;
        _wantMut = false;
        try
        {
            switch (op)
            {
                case IPropertyReferenceOperation p:
                {
                    var get = p.Property.GetMethod;
                    if (get is null) { Report("BS9001", op, "property without get"); return new RDefault(Ty.Of(op.Type)); }
                    if (p.Instance is null) return Call(get, null, Arguments(get, p.Arguments), CallKind.Direct, null, op);
                    bool byRef = p.Property.ReturnsByRef;
                    var bare = Ty.Of(p.Instance.Type).Bare;
                    if (ArrayMember(get.Name, p.Instance, null, op) is { } known) return known;
                    Operand? recv = Snapshot(Receiver(p.Instance, get, mut: wantMut && byRef), p.Arguments.Any(a => HasEffects(a.Value)));
                    var args = Arguments(get, p.Arguments, ref recv);
                    var v = Call(get, recv, args, KindOf(get, p.Instance), bare, op);
                    return byRef && !wantMut ? Narrowed(v) : v;
                }
                case IInvocationOperation i:
                {
                    var m = i.TargetMethod;
                    if (i.Instance != null && m.ContainingType?.SpecialType == SpecialType.System_Array && ArrayMember(m.Name, i.Instance, i.Arguments.FirstOrDefault()?.Value, op) is { } known) return known;
                    if (m.MethodKind == MethodKind.DelegateInvoke)
                    {
                        var fn = Snapshot(Borrowed(i.Instance!, Ty.Of(i.Instance!.Type).Bare), i.Arguments.Any(a => HasEffects(a.Value)));
                        return new RInvoke(fn, Arguments(m, i.Arguments), Signature.ReturnTy(m));
                    }
                    if (m.MethodKind == MethodKind.LocalFunction) return CallLocalFunction(m, i);
                    if (m.IsExtern && m.Name == "Propagate") return Propagate(i);
                    if (i.Instance is null)
                    {
                        if (m.ContainingType.IsService() && !m.IsStatic)
                        {
                            Operand? service = ServiceOperand(m.ContainingType, i, m.Name);
                            var given = Arguments(m, i.Arguments, ref service);
                            return Call(m, service, given, CallKind.Interface, Ty.Of(m.ContainingType), i);
                        }
                        return Call(m, null, Arguments(m, i.Arguments), CallKind.Direct, null, i);
                    }
                    bool effects = i.Arguments.Any(a => HasEffects(a.Value));
                    Operand? recv = Snapshot(Receiver(i.Instance, m, mut: wantMut && m.ReturnsByRef), effects);
                    var kind = i.Instance.Syntax is BaseExpressionSyntax ? CallKind.Direct : KindOf(m, i.Instance);
                    var args = Arguments(m, i.Arguments, ref recv);
                    var v = Call(m, recv, args, kind, Ty.Of(i.Instance.Type).Bare, i);
                    return m.ReturnsByRef && !wantMut ? Narrowed(v) : v;
                }
            }
            return null;
        }
        finally { _wantMut = wantMut; }
    }

    /// <summary>Reference used only for reading.</summary>
    private static Rvalue Narrowed(Rvalue v) => v is RCall c ? c with { Ty = Ty.RefTo(c.Ty.Elem!, false) } : v;

    /// <summary>What a method asks of the types it is used with, beyond what C# checks.</summary>
    private void TypeArguments(IMethodSymbol m, IOperation at)
    {
        for (int i = 0; i < m.TypeArguments.Length; i++)
        {
            var p = m.OriginalDefinition.TypeParameters[i];
            // The service that a proxy becomes says whether it may hold borrows.
            bool owned = p.HasAttribute("OwnedAttribute") || i == 1 && m is { Name: "Proxy", ContainingType.Name: "Shape" } && !SaysItBorrows(m.TypeArguments[0]);
            if (owned && Ty.Of(m.TypeArguments[i]) is { HoldsViews: true } held) Report("BS1013", at, held, m.Name);
            if (p.HasAttribute("HoldsBorrowsAttribute") && !SaysItBorrows(m.TypeArguments[i])) Report("BS1015", at, m.Name, Ty.Of(m.TypeArguments[i]));
            if (Deriving.Required(p) is { } trait && Deriving.WhyNot(Ty.Of(m.TypeArguments[i]), trait) is { } why) Report("BS7002", at, Ty.Of(m.TypeArguments[i]), trait.Name, why);
        }
    }

    /// <summary>Whether everybody who has the value knows that it may borrow. A type parameter of a method says it with `[HoldsBorrows]`, which callers have to meet.</summary>
    private static bool SaysItBorrows(ITypeSymbol t)
        => t is ITypeParameterSymbol p ? p.TypeParameterKind == TypeParameterKind.Method && p.OriginalDefinition.HasAttribute("HoldsBorrowsAttribute") : Ty.Of(t).HoldsViews;

    private Rvalue Call(IMethodSymbol m, Operand? recv, ImmutableArray<Operand> args, CallKind kind, Ty? recvTy, IOperation at)
    {
        var ret = Signature.ReturnTy(m);
        TypeArguments(m, at);
        NeedsDefaults(m, at);
        LeavesEmpty(m, at);
        ImmutableArray<Operand> all = recv is null ? args : [recv, .. args];
        // A number read through a borrow is read before the call can change where it lives.
        if (all.Any(o => o.Use is Use.Mut or Use.RefMut))
            all = [.. all.Select(o => o is { Use: Use.Copy, Place: { Static: null, IsLocal: false } p } && !p.Ty.HoldsViews ? Operand.Of(Use.Copy, Hold(new RUse(o))) : o)];
        var def = m.OriginalDefinition;
        if (def.IsExtern || def.AssociatedSymbol is { IsExtern: true })
        {
            if (def.GetAttributes().FirstOrDefault(a => a.AttributeClass?.Name == "NativeAttribute") is { } n) return new RNative((string)n.ConstructorArguments[0].Value!, all, ret);
            if (def.ContainingType.Name == "Raw") return new RRaw(def.Name, Ty.Of(m.TypeArguments[0]), all, ret);
            return new RNative(def.Name switch { "get_Length" => "$strlen", "get_Item" => "$strat", "Equals" => "$eq", "ToString" => "$show", var x => "$" + char.ToLowerInvariant(x[0]) + x[1..] }, all, ret);
        }
        if (def.IsImplicitlyDeclared && def.ContainingType.IsRecord)
        {
            switch (def.Name)
            {
                case "Equals" or "op_Equality": return new RNative("$eq", all, ret);
                case "op_Inequality": return Negated(new RNative("$eq", all, ret), true);
                case "ToString": return new RNative("$show", all, ret);
                case "GetHashCode": return new RNative("$hash", all, ret);
            }
        }
        if (m.IsStatic && (m.IsAbstract || m.IsVirtual) && ConstrainedTo(at) is { } type) { kind = CallKind.Static; recvTy = Ty.Of(type); }
        return new RCall(MethodRef.Of(m), kind, all, recvTy, ServicesOf(m, at), ret);
    }

    /// <summary>The `T` of `T.Zero`, or of the operands of an operator that an interface declares.</summary>
    private static ITypeSymbol? ConstrainedTo(IOperation at) => at switch
    {
        IInvocationOperation i => i.ConstrainedToType, IPropertyReferenceOperation p => p.ConstrainedToType, IBinaryOperation b => b.ConstrainedToType, IUnaryOperation u => u.ConstrainedToType,
        ICompoundAssignmentOperation c => c.ConstrainedToType, IIncrementOrDecrementOperation i => i.ConstrainedToType, IConversionOperation c => c.ConstrainedToType, _ => null,
    };

    /// <summary>`expr?`: continues with the value or returns the error/None to the caller.</summary>
    private Rvalue Propagate(IInvocationOperation i)
    {
        var src = i.Instance!;
        bool place = IsPlace(src) && !IsMoved(src);
        var v = place ? Strip(PlaceOf(src)) : Strip(Hold(new RUse(Eval(src, Ty.Of(src.Type)))));
        Block has = NewBlock(), none = NewBlock();
        var bare = v.Ty.Bare;
        if (bare.Kind is not (TyKind.Struct or TyKind.Sum) || !(bare.Def!.IsSystem("Result", 2) || bare.Def!.IsSystem("Option", 1))) { Report("BS3003", i); return new RDefault(Ty.Of(i.Type)); }
        var some = Present(v, has, none);
        _cur = none;
        if (bare.Kind == TyKind.Sum)
        {
            var ret = _body.ReturnTy;
            if (ret.Kind == TyKind.Sum && ret.Def!.IsSystem("Option", 1)) Emit(LocalPlace(0), new RDefault(ret), false);
            else if (IsRootFunction()) Emit(null, new RNative("bs_unhandled", [Operand.Const("None", Ty.String)], Ty.Void));
            else Report("BS3001", i, "None", OwnerName());
            CleanupTo(0, true);
            Goto(_exit);
        }
        else
        {
            var err = v.Field("f_error", bare.Args[1]);
            if (place && !err.Ty.IsCopy) Report("BS1007", src, Describe(src));
            Raise(Take(err), i);
            Unreachable();
        }
        _cur = has;
        if (place && !some.Ty.IsCopy) Report("BS1007", src, Describe(src));
        return new RUse(some.Ty.Kind == TyKind.View ? Operand.Of(Use.Copy, some) : Take(some));
    }

    // ---- closures ----

    private Operand Closure(IDelegateCreationOperation d, bool owned) => Closure(d, !owned ? ClosureMode.Borrowed : IsMoved(d) || IsMoved(d.Target) ? ClosureMode.Owned : ClosureMode.Stored);

    private Operand Closure(IDelegateCreationOperation d, ClosureMode mode)
    {
        bool owned = mode is ClosureMode.Owned or ClosureMode.Stored or ClosureMode.Task;
        var ty = Ty.Of(d.Type);
        var invoke = ((INamedTypeSymbol)d.Type!).DelegateInvokeMethod!;
        bool moves = IsMoved(d) || IsMoved(d.Target);
        switch (d.Target)
        {
            case IAnonymousFunctionOperation f:
                return MakeClosure(f.Symbol, f.Body, invoke, ty, mode, moves, d);
            case IMethodReferenceOperation { Method.MethodKind: MethodKind.LocalFunction } l when CapturesOf(l.Method):
                return MakeClosure(l.Method.OriginalDefinition, LocalFunctionBody(l.Method), invoke, ty, mode, moves, d, MethodRef.Of(l.Method));
            case IMethodReferenceOperation m:
            {
                TypeArguments(m.Method, m);
                LeavesEmpty(m.Method, m);
                ImmutableArray<Operand> recv = [];
                if (m.Instance != null && !m.Method.IsStatic && m.Method.MethodKind != MethodKind.LocalFunction)
                {
                    var r = Receiver(m.Instance, m.Method);
                    if (mode == ClosureMode.Concurrent && Signature.IsMut(m.Method)) Report("BS6003", m, Describe(m.Instance));
                    recv = [r];
                }
                foreach (var n in Signature.Needs(m.Method.OriginalDefinition)) Report("BS2001", m, m.Method.Name, n, "delegate");
                var t = Hold(new RMethodGroup(MethodRef.Of(m.Method), recv, owned || recv.IsEmpty ? ty : Ty.ViewOf(ty)));
                return owned ? Take(t) : Borrow(t);
            }
            default: return owned ? Eval(d.Target, ty) : Borrowed(d.Target, ty);
        }
    }

    private Operand MakeClosure(IMethodSymbol symbol, IOperation body, IMethodSymbol? invoke, Ty ty, ClosureMode mode, bool moves, IOperation at, MethodRef? instance = null)
    {
        bool owned = mode == ClosureMode.Owned, heap = owned || mode is ClosureMode.Task or ClosureMode.Stored;
        var c = new Lowering(symbol, _body.Name + ".closure" + _body.Closures.Count, _diags, this, mode) { _at = body.Syntax };
        c._body.IsClosure = true;
        c._body.Once = mode == ClosureMode.Task;
        c.NewReturn(Signature.ReturnTy(invoke ?? symbol));
        int env = c.NewLocal("$env", Ty.ViewOf(ty, true), LocalKind.Param);
        if (symbol.MethodKind == MethodKind.LocalFunction) c._vars[symbol] = env;
        for (int i = 0; i < symbol.Parameters.Length; i++)
        {
            var p = symbol.Parameters[i];
            c._vars[p] = c.NewLocal(p.Name, Signature.ParamTy(invoke?.Parameters[i] ?? p), LocalKind.Param, p);
        }
        c._body.ParamCount = c._body.Locals.Count - 1;
        c.FindMutated(body);
        c._exit = c.NewBlock();
        c.PushScope();
        for (int i = 2; i <= c._body.ParamCount; i++)
            if (!c._body.Locals[i].Ty.IsBorrow && c._body.Locals[i].Ty.NeedsDrop) c.Top.Items.Add(new DropLocal(i));
        c._root = body;
        c.ScanLocals(body);
        if (c._body.IsIterator) c.Suspend(first: true);
        c.LowerBody(body);
        c.PopScope();
        c.Goto(c._exit);
        c._cur = c._exit;
        c.Terminate(new TReturn());
        _body.Closures.Add(c._body);

        var ops = ImmutableArray.CreateBuilder<Operand>();
        foreach (var (s, cty) in c._body.Captures)
        {
            var o = c.OuterPlace(s);
            if (mode == ClosureMode.Concurrent && cty is { IsBorrow: true, Mut: true }) Report("BS6003", at, s is INamedTypeSymbol { TypeKind: not TypeKind.Interface } ? "this" : s.Name);
            if (o.Ty.Kind == TyKind.Ref || cty.Kind == TyKind.Ref)
            {
                if (owned) Report("BS1011", at, s.Name);
                ops.Add(Operand.Of(cty.Mut ? Use.RefMut : Use.RefShare, Strip(o)));
            }
            else if (o.Ty.Kind == TyKind.View) ops.Add(cty.Mut ? Operand.Of(Use.Mut, o) : Operand.Of(Use.Copy, o));
            else if (o.Ty.IsCopy)
            {
                if (owned && !moves && c._mutated.Contains(s)) Report("BS1011", at, s.Name);
                ops.Add(Operand.Of(Use.Copy, o));
            }
            else
            {
                if (!moves && owned) Report("BS1011", at, s.Name);
                ops.Add(Operand.Of(Use.Move, o));
            }
        }
        var t = Temp(heap ? ty : Ty.ViewOf(ty));
        Place? frame = null;
        if (!heap && ops.Count > 0)
        {
            // The captures live in this block's storage: borrowed for as long as the function is used.
            frame = LocalPlace(NewLocal("$frame", Ty.I32, LocalKind.Temp));
            (_scopes.FindLast(x => !x.Temp) ?? Top).Items.Add(new DropLocal(frame.Local));
        }
        Emit(t, new RClosure(c._body, ops.ToImmutable(), mode, frame, t.Ty) { Instance = symbol.TypeParameters.Length > 0 ? instance : null });
        return heap ? Operand.Of(Use.Move, t) : Operand.Of(Use.Copy, t);
    }

    /// <summary>`move x` inside a task: the task takes the whole variable when it starts.</summary>
    private void NoteMoved(IOperation op)
    {
        while (op is IConversionOperation or IParenthesizedOperation) op = op.ChildOperations.First();
        ISymbol? s = op switch { ILocalReferenceOperation l => l.Local, IParameterReferenceOperation p => p.Parameter, _ => null };
        if (s != null) _movedOut.Add(s);
    }

    /// <summary>Outer variables the body changes: captured with `mut`.</summary>
    private void FindMutated(IOperation body)
    {
        void Note(IOperation? target)
        {
            while (true)
            {
                switch (target)
                {
                    case ILocalReferenceOperation l: _mutated.Add(l.Local); return;
                    case IParameterReferenceOperation p: _mutated.Add(p.Parameter); return;
                    case IInstanceReferenceOperation: _mutated.Add(_method.ContainingType); return;
                    case IFieldReferenceOperation f: target = f.Instance; continue;
                    case IPropertyReferenceOperation p: target = p.Instance; continue;
                    case IArrayElementReferenceOperation a: target = a.ArrayReference; continue;
                    case IInvocationOperation i when i.TargetMethod.ReturnsByRef: target = i.Instance; continue;
                    case IParenthesizedOperation p: target = p.Operand; continue;
                    case IConversionOperation c: target = c.Operand; continue;
                    case ITupleOperation t: foreach (var e in t.Elements) Note(e); return;
                    default: return;
                }
            }
        }
        foreach (var op in body.DescendantsAndSelf())
        {
            switch (op)
            {
                case IAssignmentOperation a:
                    Note(a.Target);
                    foreach (var t in a.Target.DescendantsAndSelf().Where(t => t == a.Target || t.Parent is ITupleOperation))
                        if (t is ILocalReferenceOperation tl) _assigned.Add(tl.Local);
                        else if (t is IParameterReferenceOperation tp) _assigned.Add(tp.Parameter);
                    break;
                case IIncrementOrDecrementOperation i: Note(i.Target); break;
                case IArgumentOperation { Parameter.RefKind: RefKind.Ref or RefKind.Out } a: Note(a.Value); break;
                case IInvocationOperation { Instance: { } inst } i when i.TargetMethod.MethodKind != MethodKind.DelegateInvoke && Signature.IsMut(i.TargetMethod): Note(inst); break;
                case ILockOperation l: Note(l.LockedValue); break;
                case IInvocationOperation { TargetMethod.MethodKind: MethodKind.DelegateInvoke, Instance: { } fn } when _mode is ClosureMode.Task or ClosureMode.Concurrent:
                    // Calling a function may change its captures, so only one task at a time may hold it.
                    if (Unconverted(fn) is not IParameterReferenceOperation { Parameter: var fp } || !fp.HasAttribute("ConcurrentAttribute")) Note(fn);
                    break;
                case IOperation when _mode == ClosureMode.Task && IsMoved(op): NoteMoved(op); break;
                case IVariableDeclaratorOperation { Symbol.RefKind: RefKind.Ref } v: Note(v.GetVariableInitializer()?.Value); break;
            }
        }
    }

    // ---- local functions ----

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<ISymbol, bool> s_captures = new(SymbolEqualityComparer.Default);

    private static IOperation LocalFunctionBody(IMethodSymbol m)
    {
        var s = SymbolFacts.Syntax(m)!;
        var f = (ILocalFunctionOperation)Model(s).GetOperation(s)!;
        return f.Body!;
    }

    /// <summary>The local function uses outer variables, `this` or services it does not take as parameters.</summary>
    private static bool CapturesOf(IMethodSymbol m)
    {
        m = m.OriginalDefinition;
        if (m.IsStatic) return false;
        if (s_captures.TryGetValue(m, out var known)) return known;
        s_captures[m] = false; // recursion
        var body = LocalFunctionBody(m);
        var needs = Signature.Needs(m);
        bool Inside(ISymbol s) => s.DeclaringSyntaxReferences.FirstOrDefault() is { } r && r.SyntaxTree == body.Syntax.SyntaxTree && SymbolFacts.Syntax(m)!.Span.Contains(r.Span);
        bool Need(IEnumerable<Ty> l) => l.Any(n => !needs.Contains(n));
        bool result = body.DescendantsAndSelf().Any(op => op switch
        {
            ILocalReferenceOperation l => !Inside(l.Local),
            IParameterReferenceOperation p => !Inside(p.Parameter),
            IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance } => true,
            IInvocationOperation i when i.TargetMethod.MethodKind == MethodKind.LocalFunction => !Inside(i.TargetMethod) && CapturesOf(i.TargetMethod) || Need(Signature.Needs(i.TargetMethod.OriginalDefinition)),
            IInvocationOperation { Instance: null } i when i.TargetMethod.ContainingType.IsService() => Need([Ty.Of(i.TargetMethod.ContainingType)]),
            IInvocationOperation i => Need(Signature.Needs(i.TargetMethod.OriginalDefinition)),
            _ => false,
        });
        return s_captures[m] = result;
    }

    private Rvalue CallLocalFunction(IMethodSymbol m, IInvocationOperation i)
    {
        if (!CapturesOf(m)) return Call(m, null, Arguments(m, i.Arguments), CallKind.Direct, null, i);
        var def = m.OriginalDefinition;
        // Inside itself, a generic function calls the instance it is.
        if (def.TypeParameters.Length > 0 && Knows(def) && !m.TypeArguments.Zip(def.TypeParameters).All(p => SymbolEqualityComparer.Default.Equals(p.First, p.Second)))
        {
            Report("BS9001", i, "a generic local function that captures and calls itself with other types");
            return new RDefault(Ty.Of(i.Type));
        }
        Operand fn = Knows(def) ? Operand.Of(Use.Mut, Variable(def)) : MakeClosure(def, LocalFunctionBody(def), null, FunctionTy, ClosureMode.Borrowed, false, i, MethodRef.Of(m));
        return new RInvoke(fn, Arguments(m, i.Arguments), Signature.ReturnTy(m));
    }

    /// <summary>Every closure has the same representation; the type only marks it as a function.</summary>
    private static Ty FunctionTy => Ty.Of(Frontend.Library.GetTypeByMetadataName("System.Action"));

    // ---- statics ----

    /// <summary>Static field initialisers and static constructor of a type, in declaration order.</summary>
    /// <returns>One body for each static with an initializer, then one for the static constructor.</returns>
    public static IEnumerable<(IFieldSymbol? Field, MirBody Body)> LowerStatics(INamedTypeSymbol type, List<Diag> diags)
    {
        foreach (var m in type.GetMembers())
        {
            if (!m.IsStatic) continue;
            var field = m as IFieldSymbol;
            EqualsValueClauseSyntax? value = null;
            if (field is { IsConst: false } && SymbolFacts.Syntax(field) is VariableDeclaratorSyntax v) value = v.Initializer;
            else if (m is IPropertySymbol p && SymbolFacts.Syntax(p) is PropertyDeclarationSyntax { Initializer: { } pi }) { value = pi; field = Signature.Kept(p); }
            if (value is null || field is null || Model(value).GetOperation(value) is not ISymbolInitializerOperation iv) continue;
            yield return (field, Alone(l => l.WithTemps(value, () =>
            {
                l.ScanLocals(iv.Value);
                var fty = Ty.Of(field.Type);
                l.Assign(new Place(-1, [], fty, field), l.Eval(iv.Value, fty), init: true);
            })));
        }
        if (type.StaticConstructors.FirstOrDefault(c => !c.IsImplicitlyDeclared) is { } cctor)
            yield return (null, Alone(l => l.Emit(null, new RCall(MethodRef.Of(cctor), CallKind.Direct, [], null, [], Ty.Void))));

        MirBody Alone(Action<Lowering> write)
        {
            var l = new Lowering(null!, type.ToDisplayString() + ".$statics", diags, null, ClosureMode.Borrowed);
            l.NewLocal("$ret", Ty.Void, LocalKind.Return);
            l._exit = l.NewBlock();
            l.PushScope();
            write(l);
            l.PopScope();
            l.Goto(l._exit);
            l._cur = l._exit;
            l.Terminate(new TReturn());
            return l._body;
        }
    }
}
