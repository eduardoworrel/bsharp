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
    /// <summary>The requested place will be changed: a `ref` indexer needs its receiver as `mut`.</summary>
    private bool _wantMut;

    private Place MutPlaceOf(IOperation op, bool hoist = false)
    {
        var saved = _wantMut;
        _wantMut = true;
        var p = PlaceOf(op, hoist);
        _wantMut = saved;
        return Strip(p);
    }

    private static bool HasEffects(IOperation op) => op.DescendantsAndSelf().Any(o => o is IInvocationOperation or IObjectCreationOperation or IAssignmentOperation or IIncrementOrDecrementOperation);

    /// <summary>Pins an already evaluated operand if what comes next may change it.</summary>
    private Operand Snapshot(Operand o, bool effectsAfter)
        => effectsAfter && o is { Use: Use.Copy or Use.Share, Place: { } p } && !(p.IsLocal && _body.Locals[p.Local].Kind == LocalKind.Temp) ? Borrowish(Hold(new RUse(o))) : o;

    private static Operand Borrowish(Place p) => Operand.Of(p.Ty.IsCopy || p.Ty.Kind == TyKind.View ? Use.Copy : Use.Share, p);

    // ---- what is on the left of `=` ----

    /// <summary>Parts of an assignment target that ran before the value.</summary>
    private readonly Dictionary<IOperation, Place> _early = [];

    /// <summary>C# works out the receiver and the indexes before the value. Only what one side can change for the other is put first; the borrow of the target still starts after the value.</summary>
    private void Early(IOperation target, IOperation value)
    {
        if (value.ConstantValue.HasValue) return;
        bool effects = HasEffects(value);
        if (!effects && !HasEffects(target)) return;
        switch (target)
        {
            case IParenthesizedOperation p: Early(p.Operand, value); return;
            case IConversionOperation c when PassThrough(c): Early(c.Operand, value); return;
            case ITupleOperation t: foreach (var e in t.Elements) Early(e, value); return;
            case IFieldReferenceOperation { Instance: { } of }: Early(of, value); return;
            case IArrayElementReferenceOperation a:
                Early(a.ArrayReference, value);
                foreach (var i in a.Indices) Part(i);
                return;
            case IPropertyReferenceOperation p:
                if (p.Instance != null) Early(p.Instance, value);
                foreach (var i in p.Arguments) Part(i.Value);
                return;
            case IImplicitIndexerReferenceOperation i:
                Early(i.Instance, value);
                Part(i.Argument);
                return;
            case IInvocationOperation when effects: _early[target] = MutPlaceOf(target); return;
        }

        void Part(IOperation e)
        {
            e = Unconverted(e);
            while (e is IParenthesizedOperation p) e = Unconverted(p.Operand);
            if (e is IUnaryOperation { OperatorKind: UnaryOperatorKind.Hat } h) { Part(h.Operand); return; }
            if (e.ConstantValue.HasValue || e is IDelegateCreationOperation) return;
            if (!HasEffects(e) && !(effects && e.DescendantsAndSelf().Any(x => Root(x) is { } r && ReferenceEquals(x, r) && Changes(value, x)))) return;
            var ty = Ty.Of(e.Type);
            _early[e] = Hold(new RUse(!ty.IsCopy && IsPlace(e) && !IsMoved(e) ? Borrowed(e, ty) : Eval(e, ty)));
        }
    }

    /// <summary>The variable, parameter or `this` that a place is part of.</summary>
    private static IOperation? Root(IOperation? op)
    {
        while (true)
            switch (op)
            {
                case ILocalReferenceOperation or IParameterReferenceOperation or IInstanceReferenceOperation: return op;
                case IParenthesizedOperation p: op = p.Operand; break;
                case IConversionOperation c: op = c.Operand; break;
                case IFieldReferenceOperation f: op = f.Instance; break;
                case IPropertyReferenceOperation p: op = p.Instance; break;
                case IArrayElementReferenceOperation a: op = a.ArrayReference; break;
                case IImplicitIndexerReferenceOperation i: op = i.Instance; break;
                default: return null;
            }
    }

    /// <summary>Whether running <paramref name="value"/> can change what is kept in a variable, parameter or `this`.</summary>
    private static bool Changes(IOperation value, IOperation root)
    {
        bool Same(IOperation? o) => (Root(o), root) switch
        {
            (ILocalReferenceOperation a, ILocalReferenceOperation b) => SymbolEqualityComparer.Default.Equals(a.Local, b.Local),
            (IParameterReferenceOperation a, IParameterReferenceOperation b) => SymbolEqualityComparer.Default.Equals(a.Parameter, b.Parameter),
            (IInstanceReferenceOperation, IInstanceReferenceOperation) => true,
            _ => false,
        };
        return value.DescendantsAndSelf().Any(o => o switch
        {
            IDeconstructionAssignmentOperation d => d.Target.DescendantsAndSelf().Any(Same),
            IAssignmentOperation a => Same(a.Target),
            IIncrementOrDecrementOperation i => Same(i.Target),
            // A function may have captured it.
            IInvocationOperation { TargetMethod: { MethodKind: MethodKind.LocalFunction, IsStatic: false } or { MethodKind: MethodKind.DelegateInvoke } } => true,
            ILocalReferenceOperation { Type.TypeKind: TypeKind.Delegate } or IParameterReferenceOperation { Type.TypeKind: TypeKind.Delegate } => true,
            IInvocationOperation { Instance: { } on } i => Same(on) && (Signature.IsMut(i.TargetMethod) || Signature.Modifier(i.TargetMethod, "move")),
            IPropertyReferenceOperation { Instance: { } on, Property.GetMethod: { } get } => Same(on) && Signature.IsMut(get),
            IArgumentOperation { Parameter: { } p } a => Same(a.Value) && (p.IsMoveParam() || Signature.ParamTy(p) is { Mut: true }),
            _ => false,
        });
    }

    // ---- rvalues ----

    private Rvalue Rvalue(IOperation op, Ty ty)
    {
        if (op.ConstantValue.HasValue) return new RUse(Constant(op.ConstantValue.Value, ty));
        switch (op)
        {
            case IInvocationOperation or IPropertyReferenceOperation: return CallValue(op)!;
            case IDefaultValueOperation: NotThere(op, op.Type); if (ty.Kind != TyKind.View && op.Type is { IsReferenceType: false }) StartsAsDefault(op.Type, op, "this");
                return new RDefault(ty.Kind == TyKind.View ? ty : Ty.Of(op.Type));
            case IObjectCreationOperation { Type.SpecialType: SpecialType.System_String, Constructor: { } made } o:
                var of = made.ContainingType.GetMembers("Of").OfType<IMethodSymbol>().Single(m => m.Parameters.Select(p => p.Type).SequenceEqual(made.Parameters.Select(p => p.Type), SymbolEqualityComparer.Default));
                return Call(of, null, Arguments(made, o.Arguments), CallKind.Direct, null, o);
            case IObjectCreationOperation o: return NewObject(o);
            case IArrayCreationOperation a: return NewArray(a);
            case ICollectionExpressionOperation c: return Collection(c, ty.Bare);
            case ITupleOperation t: return Tuple(t, ty.Bare);
            case IBinaryOperation b: return Binary(b);
            case IUnaryOperation u: return Unary(u);
            case IIncrementOrDecrementOperation i: return Increment(i);
            case ICompoundAssignmentOperation c: return Compound(c);
            case ICoalesceAssignmentOperation c: return CoalesceAssign(c);
            case ISimpleAssignmentOperation a: return new RUse(Borrow(AssignTo(a)));
            case IDeconstructionAssignmentOperation d: DeconstructAssign(d); return new RDefault(Ty.Bool);
            case IConversionOperation c: return Convert(c, ty);
            case IIsTypeOperation i: return IsType(i);
            case IIsPatternOperation: return Branched(op);
            case IInterpolatedStringOperation s: return Concat(s.Parts.Select(Part).ToList());
            case IInterpolatedStringHandlerCreationOperation h: return Handler(h);
            case IDelegateCreationOperation d: return new RUse(Closure(d, !ty.IsBorrow));
            case IWithOperation w: return With(w);
            case IRangeOperation r: return Range(r);
            case ITranslatedQueryOperation q: return Rvalue(q.Operation, ty);
            case IAnonymousObjectCreationOperation o: return Anonymous(o, ty.Bare);
            case ITupleBinaryOperation t: return SameTuples(t);
            case IUtf8StringOperation u: return new RUse(Operand.Const(System.Text.Encoding.UTF8.GetBytes(u.Value), Ty.Of(u.Type)));
            case ITypeParameterObjectCreationOperation o:
            {
                var made = Hold(new RRaw("New", ty = Ty.Of(o.Type), [], ty));
                _body.Defaults.Add((ty, o.Syntax));
                if (o.Initializer != null) Initialize(made, o.Initializer);
                return new RUse(Take(made));
            }
            case ISizeOfOperation s: return new RRaw("SizeOf", Ty.Of(s.TypeOperand), [], Ty.I32);
            case IThrowOperation t: Fail(t); return new RDefault(ty);
            case IAddressOfOperation a: return new RCast(Operand.Of(Use.RefMut, MutPlaceOf(a.Reference)), false, Ty.Of(a.Type));
            case IImplicitIndexerReferenceOperation i: return ImplicitIndexer(i);
            case IConditionalOperation or ICoalesceOperation or ISwitchExpressionOperation or IConditionalAccessOperation:
                var t2 = Temp(ty);
                Into(op, t2, ty);
                return new RUse(Take(t2));
        }
        if (IsPlace(op)) return new RUse(Borrow(PlaceOf(op)));
        if (op is ITypeOfOperation) Report("BS9002", op, "typeof", "there is no reflection: use a type parameter, `nameof`, a `switch` on the value, or a trait with `@derive`");
        else if (op.Syntax.DescendantNodesAndSelf().Any(n => Model(n).GetTypeInfo(n).Type is IDynamicTypeSymbol)) Report("BS9002", op, "dynamic", "the compiler checks every type: use a type parameter, an interface, or an `enum` whose cases hold the possible values");
        else Report("BS9001", op, op.Kind + " (" + op.Syntax.Kind() + ")");
        return new RDefault(ty);
    }

    private Rvalue Branched(IOperation op)
    {
        var r = Temp(Ty.Bool);
        Block t = NewBlock(), f = NewBlock(), end = NewBlock();
        Condition(op, t, f);
        _cur = t; Assign(r, Operand.Const(true, Ty.Bool), true); Goto(end);
        _cur = f; Assign(r, Operand.Const(false, Ty.Bool), true); Goto(end);
        _cur = end;
        return new RUse(Operand.Of(Use.Copy, r));
    }

    private void Discard(IOperation op, bool checkResult = false)
    {
        switch (op)
        {
            case IParenthesizedOperation p: Discard(p.Operand, checkResult); return;
            case IThrowOperation t: Fail(t); return;
            case ISimpleAssignmentOperation a: AssignTo(a); return;
            case IDeconstructionAssignmentOperation d: DeconstructAssign(d); return;
            case IConditionalAccessOperation c when c.Type is null || c.Type.SpecialType == SpecialType.System_Void || Ty.Of(c.WhenNotNull.Type).Kind == TyKind.Void:
                Into(c, new Place(0, [], Ty.Void), Ty.Void);
                return;
            case IInvalidOperation: return;
        }
        if (IsPlace(op) && op is not (IInvocationOperation or IPropertyReferenceOperation)) { PlaceOf(op); return; }
        var v = Rvalue(op, Ty.Of(op.Type));
        if (v.Ty.Kind == TyKind.Void) { Emit(null, v); return; }
        if (checkResult && v.Ty.Bare is { Kind: TyKind.Struct } r && r.Def!.IsSystem("Result", 2)) Report("BS3002", op);
        if (v is not RUse) Hold(v);
    }

    // ---- creation ----

    private Rvalue NewObject(IObjectCreationOperation o)
    {
        var ty = Ty.Of(o.Type);
        var ctor = o.Constructor!;
        var args = Arguments(ctor, o.Arguments);
        LeavesEmpty(ctor, o);
        Place t;
        if (ty.Kind == TyKind.Case)
        {
            t = Temp(ty);
            Emit(t, new RDefault(ty));
            foreach (var (p, a) in ctor.Parameters.Zip(args)) Assign(t.Field("a_" + Names.Safe(p.Name), Ty.Of(p.Type)), a, true);
        }
        else if (ty.IsObject)
        {
            t = Hold(new RNew(ty));
            if (!IsTrivialBase(ctor)) Emit(null, new RCall(MethodRef.Of(ctor), CallKind.Direct, [Operand.Of(Use.Mut, t), .. args], null, ServicesOf(ctor, o), Ty.Void));
        }
        else
        {
            t = Temp(ty);
            Emit(t, new RDefault(ty));
            if (!(ctor.IsImplicitlyDeclared && ctor.Parameters.IsEmpty))
                Emit(null, new RCall(MethodRef.Of(ctor), CallKind.Direct, [Operand.Of(Use.RefMut, t), .. args], null, ServicesOf(ctor, o), Ty.Void));
            else StartsAsDefault(o, ty);
        }
        if (o.Initializer != null) Initialize(t, o.Initializer);
        return new RUse(Take(t));
    }

    private void Initialize(Place t, IObjectOrCollectionInitializerOperation init)
    {
        _implicitReceivers.Push(t);
        foreach (var i in init.Initializers)
        {
            if (i is IMemberInitializerOperation m) Initialize(MutPlaceOf(m.InitializedMember), m.Initializer);
            else Discard(i);
        }
        _implicitReceivers.Pop();
    }

    private Place? _validity;

    /// <summary>`$"..."` where a parameter is an `[InterpolatedStringHandler]`: creates it, then appends each part.</summary>
    private Rvalue Handler(IInterpolatedStringHandlerCreationOperation h)
    {
        var outer = _validity;
        var t = Temp(Ty.Of(h.Type), block: true);
        if (h.HandlerCreationHasSuccessParameter) { _validity = Temp(Ty.Bool, block: true); Emit(_validity, new RDefault(Ty.Bool)); }
        Emit(t, new RUse(Eval(h.HandlerCreation, t.Ty)));
        var end = NewBlock();
        void Unless(Operand go) { var next = NewBlock(); Branch(go, next, end); _cur = next; }
        if (h.HandlerCreationHasSuccessParameter) Unless(Operand.Of(Use.Copy, _validity!));
        _implicitReceivers.Push(t);
        void Parts(IOperation content)
        {
            if (content is IInterpolatedStringAdditionOperation a) { Parts(a.Left); Parts(a.Right); return; }
            foreach (var p in ((IInterpolatedStringOperation)content).Parts)
            {
                var call = ((IInterpolatedStringAppendOperation)p).AppendCall;
                if (h.HandlerAppendCallsReturnBool) Unless(Eval(call, Ty.Bool)); else Discard(call);
            }
        }
        Parts(h.Content);
        _implicitReceivers.Pop();
        _validity = outer;
        Goto(end);
        _cur = end;
        return new RUse(Take(t));
    }

    private Rvalue With(IWithOperation w)
    {
        var ty = Ty.Of(w.Type);
        var t = Temp(ty);
        Emit(t, IsPlace(w.Operand) && !IsMoved(w.Operand) ? new RNative("$clone", [Borrow(PlaceOf(w.Operand))], ty) : new RUse(Eval(w.Operand, ty)));
        Initialize(t, w.Initializer);
        return new RUse(Take(t));
    }

    private Rvalue NewArray(IArrayCreationOperation a)
    {
        var ty = Ty.Of(a.Type);
        if (a.DimensionSizes.Length > 8) { Report("BS9002", a, "an array of more than eight dimensions", "keep the items in one array and compute the position"); return new RDefault(ty); }
        if (a.Initializer is null && !a.DimensionSizes.Any(d => d.ConstantValue is { HasValue: true, Value: 0 })) StartsAsDefault(((IArrayTypeSymbol)a.Type!).ElementType, a, "each item");
        if (a.DimensionSizes.Length > 1) return NewGrid(a, ty);
        if (a.Initializer is null) return new RArray(Eval(a.DimensionSizes[0], Ty.Of(a.DimensionSizes[0].Type)), ty);
        return ArrayWith(a.Initializer.ElementValues, ty);
    }

    // ---- arrays of more dimensions: a struct with the items in one block and the sizes ----

    private static Place ItemsOf(Place grid) => grid.Field("f_Items", Ty.ArrayOf(grid.Ty.Bare.Args[0]));
    /// <summary>Size of one dimension.</summary>
    private Operand Side(Place array, int d) => Operand.Of(Use.Copy, array.Ty.Bare.Kind == TyKind.Array ? Hold(new RArrayLength(array)) : array.Field("f_N" + d, Ty.I32));
    private Rvalue Dimensions(string name, List<Operand> arguments, IOperation at)
        => Call(Frontend.Library.GetTypeByMetadataName("System.Runtime.CompilerServices.ArrayDimensions")!.GetMembers(name).OfType<IMethodSymbol>().Single(m => m.Parameters.Length == arguments.Count && m.DeclaredAccessibility == Accessibility.Public),
            null, [.. arguments], CallKind.Direct, null, at);

    private Rvalue NewGrid(IArrayCreationOperation a, Ty ty)
    {
        var sizes = a.DimensionSizes.Select(s => Operand.Of(Use.Copy, Hold(new RUse(Eval(s, Ty.I32))))).ToList();
        var total = Operand.Of(Use.Copy, Hold(Dimensions("Total", sizes, a)));
        var elements = new List<IOperation>();
        void Flatten(IArrayInitializerOperation i) { foreach (var e in i.ElementValues) if (e is IArrayInitializerOperation inner) Flatten(inner); else elements.Add(e); }
        if (a.Initializer != null) Flatten(a.Initializer);
        var items = Hold(a.Initializer is null ? new RArray(total, Ty.ArrayOf(ty.Args[0])) : ArrayWith(elements, Ty.ArrayOf(ty.Args[0])));
        var grid = Hold(new RDefault(ty));
        Assign(ItemsOf(grid), Operand.Of(Use.Move, items), true);
        for (int d = 0; d < sizes.Count; d++) Assign(grid.Field("f_N" + d, Ty.I32), sizes[d], true);
        return new RUse(Take(grid));
    }

    /// <summary>`Length`, `Rank`, `GetLength(d)` and the bounds of any array; null for its other members.</summary>
    private Rvalue? ArrayMember(string name, IOperation instance, IOperation? argument, IOperation at)
    {
        if (Ty.Of(instance.Type).Bare.Rank == 0) return null;
        if (name is not ("get_Length" or "get_Rank" or "GetLength" or "GetLowerBound" or "GetUpperBound")) return null;
        var array = Strip(PlaceOf(instance));
        int rank = array.Ty.Bare.Rank;
        if (name == "get_Length") return new RArrayLength(rank == 1 ? array : ItemsOf(array));
        if (name == "get_Rank") return new RUse(Operand.Const(rank, Ty.I32));
        List<Operand> all = [Eval(argument!, Ty.I32)];
        for (int d = 0; d < rank; d++) all.Add(Side(array, d));
        var size = Dimensions("GetLength", all, at);
        if (name == "GetLength") return size;
        var held = Operand.Of(Use.Copy, Hold(size));
        return name == "GetLowerBound" ? new RUse(Operand.Const(0, Ty.I32)) : new RBin("-", held, Operand.Const(1, Ty.I32), Ty.I32, false, Ty.I32);
    }

    private Rvalue ArrayWith(IReadOnlyList<IOperation> elements, Ty ty)
    {
        var t = Hold(new RArray(Operand.Const(elements.Count, Ty.I32), ty));
        for (int i = 0; i < elements.Count; i++)
        {
            var v = Eval(elements[i], ty.Elem!);
            var ix = Hold(new RUse(Operand.Const(i, Ty.I32)));
            Assign(t.Index(ix.Local, ty.Elem!), v, true);
        }
        return new RUse(Take(t));
    }

    /// <summary>`[a, ..b]`. What is not a class with `Add` is built in a list first.</summary>
    private Rvalue Collection(ICollectionExpressionOperation c, Ty ty)
    {
        if (ty.Kind == TyKind.Array && !c.Elements.Any(e => e is ISpreadOperation)) return ArrayWith(c.Elements, ty);
        var list = Frontend.Library.GetTypeByMetadataName("System.Collections.Generic.List`1")!;
        if (ty.Kind == TyKind.Array)
        {
            var items = Hold(Collect(c, list.Construct(((IArrayTypeSymbol)c.Type!).ElementType)));
            var m = ((INamedTypeSymbol)list.Construct(((IArrayTypeSymbol)c.Type!).ElementType)).GetMembers("ToArray").OfType<IMethodSymbol>().Single();
            return Call(m, Operand.Of(Use.Move, items), [], CallKind.Direct, items.Ty, c);
        }
        if (ty.Kind == TyKind.Interface && c.Type is INamedTypeSymbol { TypeArguments: [var item] })
        {
            // New items that `IEnumerable<view T>` lends need somebody that owns them.
            if (item is INamedTypeSymbol { TypeArguments: [var owned] } lent && lent.IsSystem("View", 1) && c.Elements.All(e => e is not ISpreadOperation && Category(Given(e)) != Cat.Place)) item = owned;
            return new RCast(Take(Hold(Collect(c, list.Construct(item)))), true, ty);
        }
        if (ty.Kind == TyKind.Class && c.Type is INamedTypeSymbol n && n.InstanceConstructors.Any(x => x.Parameters.IsEmpty) && n.GetMembers("Add").OfType<IMethodSymbol>().Any(m => m.Parameters.Length == 1)) return Collect(c, n);
        Report("BS9001", c, "collection of type " + ty);
        return new RDefault(ty);
    }

    /// <summary>The item before it was lent.</summary>
    private static IOperation Given(IOperation item) => item is IConversionOperation { IsImplicit: true, OperatorMethod: { } m } c && m.ContainingType.IsSystem("View", 1) && !Ty.Of(c.Operand.Type).IsBorrow ? c.Operand : item;

    private Rvalue Collect(ICollectionExpressionOperation c, INamedTypeSymbol type)
    {
        var add = type.GetMembers("Add").OfType<IMethodSymbol>().First(m => m.Parameters.Length == 1);
        var ctor = type.InstanceConstructors.First(x => x.Parameters.IsEmpty);
        var t = Hold(new RNew(Ty.Of(type)));
        Emit(null, new RCall(MethodRef.Of(ctor), CallKind.Direct, [Operand.Of(Use.Mut, t)], null, [], Ty.Void));
        var pty = Signature.ParamTy(add.Parameters[0]);
        void Add(Operand v) => Emit(null, new RCall(MethodRef.Of(add), CallKind.Direct, [Operand.Of(Use.Mut, t), v], null, [], Ty.Void));
        foreach (var e in c.Elements)
        {
            if (e is ISpreadOperation s) Spread(s, pty, Add);
            else Add(pty.IsBorrow ? Borrowed(e, pty.Elem!) : Eval(Given(e), pty));
        }
        return new RUse(Take(t));
    }

    /// <summary>Gives each item of `..xs`. Those of a value nobody else has are moved; those of a borrowed one have to be copies.</summary>
    private void Spread(ISpreadOperation s, Ty want, Action<Operand> add)
    {
        PushScope();
        var from = s.Operand;
        while (from is IConversionOperation { IsImplicit: true } c && !Ty.Of(c.Operand.Type).IsBorrow) from = c.Operand;
        bool copies = want.IsBorrow || want.IsCopy;
        bool owned = IsMoved(from) || Category(from) != Cat.Place;
        var seq = Frontend.Library.GetTypeByMetadataName("System.Collections.Generic.Seq`1")!;
        ITypeSymbol type = from.Type!;
        Place? source = null;
        if (owned && !copies && !SymbolEqualityComparer.Default.Equals(type.OriginalDefinition, seq))
        {
            // A collection gives its items away through `Drain`.
            var drain = type is IArrayTypeSymbol a
                ? Frontend.Library.GetTypeByMetadataName("System.Linq.Enumerable")!.GetMembers("Drain").OfType<IMethodSymbol>().Single().Construct(a.ElementType)
                : type.GetMembers("Drain").OfType<IMethodSymbol>().FirstOrDefault(m => m.Parameters.IsEmpty && SymbolEqualityComparer.Default.Equals(m.ReturnType.OriginalDefinition, seq));
            if (drain != null)
            {
                var all = Eval(from, Ty.Of(type), implicitMove: true);
                source = Temp(Signature.ReturnTy(drain), block: true);
                Emit(source, drain.IsStatic ? Call(drain, null, [all], CallKind.Direct, null, s) : Call(drain, all, [], CallKind.Direct, Ty.Of(type), s));
                type = drain.ReturnType;
            }
        }
        if (SymbolEqualityComparer.Default.Equals(type.OriginalDefinition, seq) && (owned || copies))
        {
            source ??= owned ? Hoisted(from) : Strip(PlaceOf(from, hoist: true));
            var next = type.GetMembers("Next").OfType<IMethodSymbol>().Single(m => m.Parameters.IsEmpty);
            Block head = NewBlock(), end = NewBlock();
            Goto(head); _cur = head;
            PushScope();
            var maybe = Hold(Call(next, ReceiverOf(source, next, true), [], KindOf(next, source.Ty.Bare), source.Ty.Bare, s));
            Block some = NewBlock(), none = NewBlock();
            Branch(Operand.Of(Use.Copy, Hold(new RTag(maybe, 1))), some, none);
            _cur = none; RunCleanup(Top, false); Goto(end);
            _cur = some;
            var item = maybe.Case(1, maybe.Ty.Cases[1]).Field("a_Value", maybe.Ty.Args[0]);
            add(item.Ty.IsCopy || item.Ty.IsBorrow ? ConvertPlace(item, want.Bare, s) : Operand.Of(Use.Move, item));
            PopScope();
            Goto(head);
            _cur = end;
            PopScope();
            return;
        }
        if (!copies) { Report("BS1007", s, Describe(from)); PopScope(); return; }
        Walk(from, s, item => add(ConvertPlace(item, want.Bare, s)));
        PopScope();
    }

    private Place Hoisted(IOperation op)
    {
        var t = Temp(Ty.Of(op.Type), block: true);
        Emit(t, new RUse(Eval(op, t.Ty)));
        return t;
    }

    private Rvalue Tuple(ITupleOperation t, Ty ty)
    {
        if (ty.Kind != TyKind.Struct || ty.Def!.Name != "ValueTuple") ty = Ty.Of(t.NaturalType ?? t.Type);
        var r = Temp(ty);
        Emit(r, new RDefault(ty));
        for (int i = 0; i < t.Elements.Length; i++) Assign(r.Field("f_Item" + (i + 1), ty.Args[i]), Eval(t.Elements[i], ty.Args[i]), true);
        return new RUse(Take(r));
    }

    /// <summary>`new { X = 1 }` is a tuple whose items have names.</summary>
    private Rvalue Anonymous(IAnonymousObjectCreationOperation o, Ty ty)
    {
        var r = Temp(ty);
        Emit(r, new RDefault(ty));
        int i = 0;
        foreach (var a in o.Initializers.Cast<ISimpleAssignmentOperation>())
        {
            var item = ty.OwnFields[i++];
            Assign(r.Field(item.Name, item.Type), Eval(a.Value, item.Type), true);
        }
        return new RUse(Take(r));
    }

    /// <summary>`(a, b) == (c, d)`, item by item from left to right.</summary>
    private Rvalue SameTuples(ITupleBinaryOperation t)
    {
        var result = Temp(Ty.Bool);
        Block yes = NewBlock(), no = NewBlock(), end = NewBlock();
        (Place At, IOperation Op) Whole(IOperation o) { o = Unconverted(o); return (o is ITupleOperation ? null! : Strip(Hold(new RUse(Borrowed(o, Ty.Of(o.Type))))), o); }
        void Compare(Place? l, IOperation? lo, Place? r, IOperation? ro)
        {
            int n = lo is ITupleOperation lt ? lt.Elements.Length : ro is ITupleOperation rt ? rt.Elements.Length : l is { Ty.Bare: { Kind: TyKind.Struct, Def.Name: "ValueTuple" } b } ? b.Args.Length : 0;
            if (n == 0)
            {
                var ty = l!.Ty.Bare;
                var other = r!.Ty.Bare;
                Operand a = Borrow(l), c = Borrow(r);
                if (ty != other && ty.IsNumeric | ty.IsDecimal && other.IsNumeric | other.IsDecimal)
                {
                    var both = ty.IsDecimal ? ty : other.IsDecimal ? other : Promote(ty, other);
                    if (ty != both) a = Operand.Of(Use.Copy, Hold(Cast(a, ty, false, both, t)));
                    if (other != both) c = Operand.Of(Use.Copy, Hold(Cast(c, other, false, both, t)));
                    ty = both;
                }
                var next = NewBlock();
                Branch(Operand.Of(Use.Copy, Hold(Equal(a, c, ty))), next, no);
                _cur = next;
                return;
            }
            for (int i = 0; i < n; i++)
            {
                (Place?, IOperation?) Item(Place? p, IOperation? o)
                {
                    if (o is not ITupleOperation u) return (p!.Field("f_Item" + (i + 1), p.Ty.Bare.Args[i]), null);
                    var e = Unconverted(u.Elements[i]);
                    return e is ITupleOperation ? (null, e) : (Strip(Hold(new RUse(Borrowed(e, Ty.Of(e.Type))))), null);
                }
                var (x, xo) = Item(l, lo);
                var (y, yo) = Item(r, ro);
                Compare(x, xo, y, yo);
            }
        }
        var (left, leftOp) = Whole(t.LeftOperand);
        var (right, rightOp) = Whole(t.RightOperand);
        Compare(left, leftOp, right, rightOp);
        Goto(yes);
        _cur = yes; Emit(result, new RUse(Operand.Const(t.OperatorKind == BinaryOperatorKind.Equals, Ty.Bool))); Goto(end);
        _cur = no; Emit(result, new RUse(Operand.Const(t.OperatorKind != BinaryOperatorKind.Equals, Ty.Bool))); Goto(end);
        _cur = end;
        return new RUse(Operand.Of(Use.Copy, result));
    }

    private Rvalue Range(IRangeOperation r)
    {
        var ty = Ty.Of(r.Type);
        var t = Temp(ty);
        Emit(t, new RDefault(ty));
        var fields = ty.OwnFields;
        for (int i = 0; i < 2; i++)
        {
            var end = i == 0 ? r.LeftOperand : r.RightOperand;
            var f = t.Field(fields[i].Name, fields[i].Type);
            if (end != null) Assign(f, Eval(end, fields[i].Type), true);
            else if (i == 1) Assign(f.Field(fields[i].Type.OwnFields[0].Name, Ty.I32), Operand.Const(-1, Ty.I32), true);
        }
        return new RUse(Take(t));
    }

    /// <summary>`array[a..b]`: a view of those items.</summary>
    private Place Slice(Place array, IOperation range, IOperation at, bool hoist)
    {
        Operand Len() => Operand.Of(Use.Copy, Hold(new RArrayLength(array)));
        Operand from, to;
        if (Unconverted(range) is IRangeOperation r)
        {
            from = r.LeftOperand is null ? Operand.Const(0, Ty.I32) : FromEnd(r.LeftOperand, Len);
            to = r.RightOperand is null ? Len() : FromEnd(r.RightOperand, Len);
        }
        else
        {
            var value = Strip(PlaceOf(range));
            var end = ((INamedTypeSymbol)range.Type!).GetMembers("Start").OfType<IFieldSymbol>().Single().Type.GetMembers("GetOffset").OfType<IMethodSymbol>().Single();
            Operand Offset((string Name, Ty Type, IFieldSymbol? _) f) => Operand.Of(Use.Copy, Hold(new RCall(MethodRef.Of(end), CallKind.Direct, [Operand.Of(Use.RefShare, value.Field(f.Name, f.Type)), Len()], null, [], Ty.I32)));
            var fields = value.Ty.Bare.OwnFields;
            (from, to) = (Offset(fields[0]), Offset(fields[1]));
        }
        return SliceOf(array, from, Operand.Of(Use.Copy, Hold(new RBin("-", to, from, Ty.I32, true, Ty.I32))), hoist);
    }

    private Place SliceOf(Place array, Operand from, Operand count, bool hoist = false)
    {
        var view = new RNative("bs_array_slice", [Borrow(array), from, count], Ty.ViewOf(array.Ty.Bare));
        if (!hoist) return Strip(Hold(view));
        var t = Temp(view.Ty, true);
        Emit(t, view);
        return Strip(t);
    }

    /// <summary>x[^1] and x[a..b] on types with Length/Count.</summary>
    /// <summary>`xs[^1]` is one of the items, which can change, and not a part or a computed value.</summary>
    private static bool IsItem(IImplicitIndexerReferenceOperation i) => Unconverted(i.Argument) is not IRangeOperation && (i.IndexerSymbol is IPropertySymbol { ReturnsByRef: true } or IPropertySymbol { ReturnsByRefReadonly: true } || Ty.Of(i.Instance.Type).Bare.Kind == TyKind.Array);

    private Operand LengthOf(Place recv, IImplicitIndexerReferenceOperation i)
    {
        if (recv.Ty.Bare.Kind == TyKind.Array) return Operand.Of(Use.Copy, Hold(new RArrayLength(recv)));
        var g = ((IPropertySymbol)i.LengthSymbol).GetMethod!;
        return Operand.Of(Use.Copy, Hold(Call(g, ReceiverOf(recv, g), [], KindOf(g, i.Instance), recv.Ty.Bare, i)));
    }

    /// <summary>The collection of `xs[^n]`, and the position counted from its start.</summary>
    private (Place From, Place Position) FromEnd(IImplicitIndexerReferenceOperation i, bool hoist = false)
    {
        var recv = Strip(PlaceOf(i.Instance, hoist));
        return (recv, Hold(new RUse(FromEnd(i.Argument, () => LengthOf(recv, i)))));
    }

    private Rvalue ImplicitIndexer(IImplicitIndexerReferenceOperation i)
    {
        if (Unconverted(i.Argument) is not IRangeOperation r)
        {
            var (from, position) = FromEnd(i);
            var getter = ((IPropertySymbol)i.IndexerSymbol).GetMethod!;
            return Call(getter, ReceiverOf(from, getter), [Operand.Of(Use.Copy, position)], KindOf(getter, i.Instance), from.Ty.Bare, i);
        }
        var recv = Strip(PlaceOf(i.Instance));
        var len = LengthOf(recv, i);
        Operand Offset(IOperation? e, Operand missing) => e is null ? missing : FromEnd(e, () => len);
        var first = Offset(r.LeftOperand, Operand.Const(0, Ty.I32));
        var end = Offset(r.RightOperand, len);
        var count = Operand.Of(Use.Copy, Hold(new RBin("-", end, first, Ty.I32, true, Ty.I32)));
        var m = (IMethodSymbol)i.IndexerSymbol;
        return Call(m, ReceiverOf(recv, m), [first, count], KindOf(m, i.Instance), recv.Ty.Bare, i);
    }

    /// <summary>Position given by an index expression: a number, `^n` or an Index value.</summary>
    private Operand FromEnd(IOperation e, Func<Operand> len)
    {
        e = Unconverted(e);
        if (e is IUnaryOperation { OperatorKind: UnaryOperatorKind.Hat } h) return Operand.Of(Use.Copy, Hold(new RBin("-", len(), Eval(h.Operand, Ty.I32), Ty.I32, true, Ty.I32)));
        if (e.Type is not INamedTypeSymbol n || !n.IsSystem("Index", 0)) return Snapshot(Eval(e, Ty.Of(e.Type)), true);
        var get = n.GetMembers("GetOffset").OfType<IMethodSymbol>().First();
        return Operand.Of(Use.Copy, Hold(new RCall(MethodRef.Of(get), CallKind.Direct, [Operand.Of(Use.RefShare, Strip(PlaceOf(e))), len()], null, [], Ty.I32)));
    }

    // ---- operators ----

    private static string BinOp(BinaryOperatorKind k) => k switch
    {
        BinaryOperatorKind.Add => "+", BinaryOperatorKind.Subtract => "-", BinaryOperatorKind.Multiply => "*", BinaryOperatorKind.Divide => "/",
        BinaryOperatorKind.Remainder => "%", BinaryOperatorKind.LeftShift => "<<", BinaryOperatorKind.RightShift => ">>", BinaryOperatorKind.UnsignedRightShift => ">>>",
        BinaryOperatorKind.And or BinaryOperatorKind.ConditionalAnd => "&", BinaryOperatorKind.Or or BinaryOperatorKind.ConditionalOr => "|", BinaryOperatorKind.ExclusiveOr => "^",
        BinaryOperatorKind.Equals => "==", BinaryOperatorKind.NotEquals => "!=", BinaryOperatorKind.LessThan => "<", BinaryOperatorKind.LessThanOrEqual => "<=",
        BinaryOperatorKind.GreaterThan => ">", BinaryOperatorKind.GreaterThanOrEqual => ">=", _ => "?",
    };

    /// <summary>Value equality for any type.</summary>
    private static Rvalue Equal(Operand a, Operand b, Ty ty)
        => ty.IsNumeric || ty.Kind is TyKind.Bool or TyKind.Pointer ? new RBin("==", a, b, ty, false, Ty.Bool) : new RNative("$eq", [a, b], Ty.Bool);

    private Rvalue Negated(Rvalue v, bool negate) => negate ? new RUn("!", Operand.Of(Use.Copy, Hold(v)), false, Ty.Bool) : v;

    private static bool IsNullConstant(IOperation op) => Unconverted(op) is { ConstantValue: { HasValue: true, Value: null } };

    private Rvalue Binary(IBinaryOperation b)
    {
        var k = b.OperatorKind;
        if (k is BinaryOperatorKind.ConditionalAnd or BinaryOperatorKind.ConditionalOr) return Branched(b);
        if (NoCombining(b)) return new RDefault(Ty.Of(b.Type));
        if (k == BinaryOperatorKind.Add && b.Type?.SpecialType == SpecialType.System_String)
        {
            var parts = new List<Func<Operand>>();
            void Flat(IOperation o)
            {
                if (o is IBinaryOperation { OperatorKind: BinaryOperatorKind.Add, Type.SpecialType: SpecialType.System_String } x && !x.ConstantValue.HasValue) { Flat(x.LeftOperand); Flat(x.RightOperand); }
                else parts.Add(() => TextOf(o));
            }
            Flat(b);
            return Concat(parts.Select(p => p()).ToList());
        }
        bool eq = k is BinaryOperatorKind.Equals or BinaryOperatorKind.NotEquals;
        var lt = Ty.Of(b.LeftOperand.Type).Bare;
        if (eq && (IsNullConstant(b.LeftOperand) || IsNullConstant(b.RightOperand)))
        {
            var o = IsNullConstant(b.LeftOperand) ? b.RightOperand : b.LeftOperand;
            while (o is IConversionOperation { IsImplicit: true, OperatorMethod: null } c && !c.Conversion.IsNullable) o = c.Operand;
            return Negated(IsNull(Strip(PlaceOf(o))), k == BinaryOperatorKind.NotEquals);
        }
        // C# compares arrays as objects; here they are values.
        if (eq && b.OperatorMethod is null && ArrayOperand(b.LeftOperand) is { } la && ArrayOperand(b.RightOperand) is { } ra && Ty.Of(la.Type).Bare == Ty.Of(ra.Type).Bare)
        {
            var array = Ty.Of(la.Type).Bare;
            var first = Snapshot(Borrowed(la, array), HasEffects(ra));
            return Negated(Equal(first, Borrowed(ra, array), array), k == BinaryOperatorKind.NotEquals);
        }
        bool effects = HasEffects(b.RightOperand);
        bool structural = b.OperatorMethod is null or { IsImplicitlyDeclared: true } || b.OperatorMethod.ContainingType.SpecialType == SpecialType.System_String;
        if (b.OperatorMethod != null && !structural)
        {
            var args = b.OperatorMethod.Parameters.Zip([b.LeftOperand, b.RightOperand], (p, o) => Argument(p, o)).ToList();
            return Call(b.OperatorMethod, null, [.. args], CallKind.Direct, null, b);
        }
        if (b.IsLifted && !eq) return LiftedCompare(b, lt);
        var rt = Ty.Of(b.RightOperand.Type).Bare;
        var l = Snapshot(Borrowed(b.LeftOperand, lt), effects);
        var r = Borrowed(b.RightOperand, rt);
        if (eq)
        {
            if (lt.IsObject && b.OperatorMethod is null && !lt.Derives("Eq")) return new RBin(BinOp(k), l, r, lt, false, Ty.Bool);
            return lt.IsNumeric || lt.Kind is TyKind.Bool or TyKind.Pointer ? new RBin(BinOp(k), l, r, lt, false, Ty.Bool) : Negated(Equal(l, r, lt), k == BinaryOperatorKind.NotEquals);
        }
        if (b.OperatorMethod is null && lt.Derives("Ord")) return new RBin(BinOp(k), Operand.Of(Use.Copy, Hold(new RNative("$compareTo", [l, r], Ty.I32))), Operand.Const(0, Ty.I32), Ty.I32, false, Ty.Bool);
        return Compute(BinOp(k), l, r, lt, b.IsChecked, Ty.Of(b.Type), b);
    }

    /// <summary>The array that an implicit conversion turns into an object, or null.</summary>
    private static IOperation? ArrayOperand(IOperation o)
    {
        while (o is IConversionOperation { IsImplicit: true, OperatorMethod: null } c) o = c.Operand;
        return o.Type is IArrayTypeSymbol ? o : null;
    }

    /// <summary>Operation on T?: no value if either side has none (comparisons give false).</summary>
    private Rvalue LiftedCompare(IBinaryOperation b, Ty lt)
    {
        var ty = Ty.Of(b.Type);
        var res = Temp(ty);
        Emit(res, new RDefault(ty));
        var end = NewBlock();
        Place l = Strip(PlaceOf(b.LeftOperand)), r = Strip(PlaceOf(b.RightOperand));
        Block a = NewBlock(), c = NewBlock();
        var x = Present(l, a, end); _cur = a;
        var y = Present(r, c, end); _cur = c;
        bool cmp = ty.Kind == TyKind.Bool;
        var v = Hold(Compute(BinOp(b.OperatorKind), Borrow(x), Borrow(y), x.Ty.Bare, b.IsChecked, cmp ? Ty.Bool : ty.Args[0], b));
        Assign(res, cmp ? Operand.Of(Use.Copy, v) : NullableOf(Take(v), ty), true);
        Goto(end);
        _cur = end;
        return new RUse(Take(res));
    }

    private Rvalue Unary(IUnaryOperation u)
    {
        var ty = Ty.Of(u.Type);
        if (u.OperatorMethod is { } m) return Call(m, null, [Argument(m.Parameters[0], u.Operand)], CallKind.Direct, null, u);
        switch (u.OperatorKind)
        {
            case UnaryOperatorKind.Not: return new RUn("!", Bool(u.Operand), false, Ty.Bool);
            case UnaryOperatorKind.Minus when ty.IsDecimal: return Call(DecimalMethod("op_UnaryNegation", ty), null, [Eval(u.Operand, ty)], CallKind.Direct, null, u);
            case UnaryOperatorKind.Minus: return new RUn("-", Eval(u.Operand, ty), u.IsChecked, ty);
            case UnaryOperatorKind.Plus: return new RUse(Eval(u.Operand, ty));
            case UnaryOperatorKind.BitwiseNegation: return new RUn("~", Eval(u.Operand, ty), false, ty);
            case UnaryOperatorKind.Hat:
                var t = Temp(ty);
                Emit(t, new RDefault(ty));
                Emit(t.Field(ty.OwnFields[0].Name, Ty.I32), new RUn("~", Eval(u.Operand, Ty.I32), false, Ty.I32));
                return new RUse(Take(t));
        }
        Report("BS9001", u, u.OperatorKind);
        return new RDefault(ty);
    }

    /// <summary>An operation on two values of the same type. Those of `decimal` are methods of the library.</summary>
    private Rvalue Compute(string op, Operand l, Operand r, Ty ty, bool isChecked, Ty result, IOperation at)
    {
        if (!ty.IsDecimal) return new RBin(op, l, r, ty, isChecked, result);
        var name = op switch
        {
            "+" => "op_Addition", "-" => "op_Subtraction", "*" => "op_Multiply", "/" => "op_Division", "%" => "op_Modulus",
            "<" => "op_LessThan", "<=" => "op_LessThanOrEqual", ">" => "op_GreaterThan", ">=" => "op_GreaterThanOrEqual", "==" => "op_Equality", _ => "op_Inequality",
        };
        return Call(DecimalMethod(name, ty), null, [l, r], CallKind.Direct, null, at);
    }

    private static IMethodSymbol DecimalMethod(string name, Ty from, Ty? to = null)
    {
        var d = Frontend.Library.GetSpecialType(SpecialType.System_Decimal);
        return d.GetMembers(name).OfType<IMethodSymbol>().First(m => Ty.Of(m.Parameters[0].Type) == from && (to is null || Ty.Of(m.ReturnType) == to));
    }

    /// <summary>A conversion between numbers.</summary>
    private Rvalue Cast(Operand v, Ty from, bool isChecked, Ty to, IOperation at)
    {
        from = from.Bare;
        if (from.IsDecimal == to.IsDecimal) return new RCast(v, isChecked, to);
        if (from.Kind == TyKind.Enum) return Cast(Operand.Of(Use.Copy, Hold(new RCast(v, isChecked, Ty.I64))), Ty.I64, isChecked, to, at);
        if (to.Kind == TyKind.Enum) return new RCast(Operand.Of(Use.Copy, Hold(Cast(v, from, isChecked, Ty.I64, at))), isChecked, to);
        var name = to.IsDecimal && from.Kind != TyKind.Float ? "op_Implicit" : "op_Explicit";
        return Call(DecimalMethod(name, from, to), null, [v], CallKind.Direct, null, at);
    }

    private static Ty Promote(Ty a, Ty b)
    {
        if (a.Kind == TyKind.Float || b.Kind == TyKind.Float) return a.Kind == TyKind.Float && (b.Kind != TyKind.Float || a.Bits >= b.Bits) ? a : b;
        if (a.Kind is TyKind.Enum or TyKind.Bool or TyKind.Pointer) return a;
        if (a.Bits < 32 || a.Kind == TyKind.Char) a = Ty.I32;
        if (b.Bits < 32 || b.Kind == TyKind.Char) b = Ty.I32;
        if (a.Bits != b.Bits) return a.Bits > b.Bits ? a : b;
        return a.Signed == b.Signed ? a : a.Bits == 64 ? Ty.U64 : Ty.I64;
    }

    /// <summary>Reads, transforms and writes back to a place or property.</summary>
    /// <summary><paramref name="value"/> is what `change` works out itself, after the old value is read; null when it did not have to wait.</summary>
    private Rvalue Update(IOperation target, bool returnOld, Func<Operand, Rvalue> change, IOperation? value = null)
    {
        // The old value, out of reach of what comes next.
        Operand Old(Place p) => value is null ? Borrow(p)
            : Strip(p).Ty.IsCopy || Strip(p).Ty.Kind == TyKind.View && Strip(p).Ty.Elem!.IsCopy ? Operand.Of(Use.Copy, Hold(new RUse(Borrow(p))))
            : Strip(p).Ty.Bare.Kind == TyKind.String && Root(target) is { } r && Changes(value, r) ? Borrow(Hold(new RNative("$clone", [Borrow(p)], Ty.String)))
            : Borrow(p);
        if (target is IPropertyReferenceOperation p && !IsPlace(target))
        {
            var recv = p.Instance is null ? null : MutPlaceOf(p.Instance);
            var args = Arguments(p.Property.GetMethod!, p.Arguments).Select(a => a.Use == Use.Const ? a : Borrowish(Hold(new RUse(a)))).ToImmutableArray();
            Operand[] Recv(IMethodSymbol m) => recv is null ? [] : [ReceiverOf(recv, m)];
            var old = Hold(Call(p.Property.GetMethod!, recv is null ? null : ReceiverOf(recv, p.Property.GetMethod!), args, p.Instance is null ? CallKind.Direct : KindOf(p.Property.GetMethod!, p.Instance), recv?.Ty.Bare, target));
            var now = Hold(change(Old(old)));
            var set = p.Property.SetMethod!;
            Emit(null, Call(set, recv is null ? null : ReceiverOf(recv, set), [.. args, now.Ty.IsCopy ? Operand.Of(Use.Copy, now) : Operand.Of(Use.Move, now)], p.Instance is null ? CallKind.Direct : KindOf(set, p.Instance), recv?.Ty.Bare, target));
            return new RUse(Borrow(returnOld ? old : now));
        }
        if (target is IImplicitIndexerReferenceOperation { IndexerSymbol: IPropertySymbol { SetMethod: { } put, GetMethod: { } take } } e && !IsItem(e))
        {
            _wantMut = true;
            var (from, position) = FromEnd(e);
            _wantMut = false;
            var old = Hold(Call(take, ReceiverOf(from, take), [Operand.Of(Use.Copy, position)], KindOf(take, e.Instance), from.Ty.Bare, target));
            var now = Hold(change(Old(old)));
            Emit(null, Call(put, ReceiverOf(from, put), [Operand.Of(Use.Copy, position), Operand.Of(now.Ty.IsCopy ? Use.Copy : Use.Move, now)], KindOf(put, e.Instance), from.Ty.Bare, target));
            return new RUse(Borrow(returnOld ? old : now));
        }
        if (value != null)
        {
            var now = Hold(change(Old(PlaceOf(target))));
            var to = MutPlaceOf(target);
            Emit(to, new RUse(Take(now)), false);
            return new RUse(Borrow(to));
        }
        var at = MutPlaceOf(target);
        Place? before = returnOld && at.Ty.IsCopy ? Hold(new RUse(Operand.Of(Use.Copy, at))) : null;
        var v = change(Borrow(at));
        Emit(at, v is RUse ? v : new RUse(Take(Hold(v))), false);
        return new RUse(before is null ? Borrow(at) : Operand.Of(Use.Copy, before));
    }

    private Rvalue Arith(string op, Operand a, Ty at, Operand b, Ty bt, bool isChecked, IOperation where)
    {
        if (at.IsDecimal) return Compute(op, a, b.Use == Use.Const || bt.IsDecimal ? b : Operand.Of(Use.Copy, Hold(Cast(b, bt, isChecked, at, where))), at, isChecked, at, where);
        bool shift = op is "<<" or ">>" or ">>>";
        var ty = at.Kind == TyKind.Pointer ? at : Promote(at, shift ? at : bt);
        Operand To(Operand o, Ty from) => from == ty || at.Kind == TyKind.Pointer || o.Use == Use.Const && ty.Kind == TyKind.Int ? o with { Ty = o.Use == Use.Const ? ty : o.Ty } : Operand.Of(Use.Copy, Hold(new RCast(o, false, ty)));
        var r = new RBin(op, To(a, at), shift || at.Kind == TyKind.Pointer ? b : To(b, bt), ty, isChecked, ty);
        return ty == at ? r : new RCast(Operand.Of(Use.Copy, Hold(r)), isChecked, at);
    }

    private Rvalue Increment(IIncrementOrDecrementOperation i)
    {
        var ty = Ty.Of(i.Target.Type).Bare;
        if (i.OperatorMethod is null && ty.Def.IsRefinement())
        {
            var number = ty.OwnFields[0].Type;
            return Update(i.Target, i.IsPostfix, old => Refined(Arith(i.Kind == OperationKind.Increment ? "+" : "-", ValueOf(old), number, Operand.Const(1, number), number, i.IsChecked, i), ty, i));
        }
        return Update(i.Target, i.IsPostfix, old => i.OperatorMethod is { } m
            ? Call(m, null, [old], CallKind.Direct, null, i)
            : Arith(i.Kind == OperationKind.Increment ? "+" : "-", old, ty, Operand.Const(1, ty.Kind == TyKind.Pointer ? Ty.I32 : ty), ty, i.IsChecked, i));
    }

    /// <summary>`f + g` of two functions, or `f += g`.</summary>
    private bool NoCombining(IOperation at)
    {
        if (at.Type is not { TypeKind: TypeKind.Delegate } || at is IBinaryOperation { OperatorMethod: not null } or ICompoundAssignmentOperation { OperatorMethod: not null }) return false;
        Report("BS9002", at, "function + function", "keep them in a `List<" + at.Type.ToMinimalDisplayString(Model(at.Syntax), at.Syntax.SpanStart) + ">` and call each one");
        return true;
    }

    private Rvalue Compound(ICompoundAssignmentOperation c)
    {
        if (NoCombining(c)) return new RDefault(Ty.Of(c.Type));
        var ty = Ty.Of(c.Target.Type).Bare;
        Early(c.Target, c.Value);
        // The old value is read first, which only shows when the new one can change it.
        var waits = HasEffects(c.Value) && (!IsPlace(c.Target) || Root(c.Target) is { } r && Changes(c.Value, r)) ? c.Value : null;
        Func<Operand> Now(Func<Operand> make)
        {
            if (waits != null) return make;
            var made = make();
            return () => made;
        }
        if (ty.Kind == TyKind.String)
        {
            var text = Now(() => TextOf(c.Value));
            return Update(c.Target, false, old => Concat([old, text()]), waits);
        }
        if (c.OperatorMethod is { } m)
        {
            var arg = Now(() => Argument(m.Parameters[1], c.Value));
            return Update(c.Target, false, old => Call(m, null, [old, arg()], CallKind.Direct, null, c), waits);
        }
        var vt = Ty.Of(c.Value.Type).Bare;
        var v = Now(() => Snapshot(Eval(c.Value, vt), HasEffects(c.Target)));
        if (c.InConversion.MethodSymbol is { } read && c.OutConversion.MethodSymbol is { } write)
        {
            var number = Ty.Of(read.ReturnType);
            return Update(c.Target, false, old => Through(write, Arith(BinOp(c.OperatorKind), Through(read, old, c), number, v(), vt, c.IsChecked, c), ty, c), waits);
        }
        return Update(c.Target, false, old => Arith(BinOp(c.OperatorKind), old, ty, v(), vt, c.IsChecked, c), waits);
    }

    private Operand ValueOf(Operand refined)
    {
        var p = refined.Place ?? Hold(new RUse(refined));
        return Operand.Of(Use.Copy, Strip(p).Field("f_Value", refined.Ty.Bare.OwnFields[0].Type));
    }

    /// <summary>`x += 1` where the type of `x` converts to a number and back.</summary>
    private Operand Through(IMethodSymbol read, Operand old, IOperation at)
        => old.Ty.Bare.Def.IsRefinement() ? ValueOf(old) : Operand.Of(Use.Copy, Hold(Call(read, null, [old], CallKind.Direct, null, at)));
    private Rvalue Through(IMethodSymbol write, Rvalue now, Ty ty, IOperation at)
        => ty.Def.IsRefinement() ? Refined(now, ty, at) : Call(write, null, [Borrowish(Hold(now))], CallKind.Direct, null, at);
    private Rvalue Refined(Rvalue now, Ty ty, IOperation at)
        => Checked(Hold(now), ty.Def!.GetMembers("Check").OfType<IMethodSymbol>().First(), ty, at.Syntax, false);

    private Rvalue CoalesceAssign(ICoalesceAssignmentOperation c)
    {
        var at = MutPlaceOf(c.Target);
        Block has = NewBlock(), none = NewBlock();
        var some = Present(at, has, none);
        _cur = none;
        var v = Eval(c.Value, Ty.Of(c.Value.Type));
        var bare = at.Ty.Bare;
        if (bare.Kind == TyKind.Struct && bare.Def!.IsSystem("Nullable", 1) && v.Ty.Bare != bare) v = NullableOf(v, bare);
        Assign(at, v, false);
        Goto(has);
        _cur = has;
        return new RUse(Borrow(Ty.Of(c.Type) == some.Ty.Bare ? some : at));
    }

    // ---- assignment ----

    private Place AssignTo(ISimpleAssignmentOperation a)
    {
        var target = a.Target;
        while (target is IParenthesizedOperation pt) target = pt.Operand;
        var ty = Ty.Of(target.Type);
        if (target is IDiscardOperation) return Hold(new RUse(IsPlace(a.Value) && !IsMoved(a.Value) ? Borrowed(a.Value, ty) : Eval(a.Value, ty)));
        if (a.IsRef)
        {
            var r = PlaceOf(target);
            // The pointer itself changes, not the place it points to.
            if (target is ILocalReferenceOperation l) r = Variable(l.Local);
            Assign(r, Operand.Of(r.Ty.Mut ? Use.RefMut : Use.RefShare, r.Ty.Mut ? MutPlaceOf(a.Value) : Strip(PlaceOf(a.Value))), true);
            return r;
        }
        Early(target, a.Value);
        if (target is IPropertyReferenceOperation p && (!IsPlace(target) || p.Property is { ReturnsByRef: true, SetMethod: not null }))
        {
            // A constructor gives the first value of `override T P { get; }`.
            if (p.Property.SetMethod is null && Signature.Kept(p.Property) is { } kept)
            {
                var field = kept.IsStatic ? new Place(-1, [], ty, kept) : MutPlaceOf(p.Instance!).Field(Ty.FieldName(kept), ty);
                Assign(field, Eval(a.Value, ty), false);
                return field;
            }
            var set = p.Property.SetMethod!;
            var value = Snapshot(Eval(a.Value, ty), true);
            Operand? recv = p.Instance is null ? null : Receiver(p.Instance, set);
            var index = Arguments(set, p.Arguments, ref recv);
            Emit(null, Call(set, recv, [.. index, value], p.Instance is null ? CallKind.Direct : KindOf(set, p.Instance), p.Instance is null ? null : Ty.Of(p.Instance.Type).Bare, a));
            return value.Place ?? Hold(new RDefault(Ty.ViewOf(ty)));
        }
        if (target is IImplicitIndexerReferenceOperation { IndexerSymbol: IPropertySymbol { SetMethod: { } put } } e && !IsItem(e))
        {
            var given = Snapshot(Eval(a.Value, ty), true);
            var saved = _wantMut;
            _wantMut = true;
            var (from, position) = FromEnd(e);
            _wantMut = saved;
            Emit(null, Call(put, ReceiverOf(from, put), [Operand.Of(Use.Copy, position), given], KindOf(put, e.Instance), from.Ty.Bare, a));
            return given.Place ?? Hold(new RDefault(Ty.ViewOf(ty)));
        }
        if (target is ILocalReferenceOperation lr && Strip(Variable(lr.Local)) is { Ty.Kind: TyKind.View } view && !ty.IsBorrow)
        {
            if (Category(a.Value) is Cat.Own or Cat.Neutral && !a.Value.ConstantValue.HasValue)
            {
                if (!_owners.TryGetValue(lr.Local, out int o))
                {
                    _owners[lr.Local] = o = NewLocal("$own_" + lr.Local.Name, ty, LocalKind.Temp);
                    int at = _scopes.FindIndex(s => s.Items.Any(i => i is DropLocal d && d.Local == view.Local));
                    var scope = at >= 0 ? _scopes[at] : _scopes[0];
                    int pos = scope.Items.FindIndex(i => i is DropLocal d && d.Local == view.Local);
                    scope.Items.Insert(Math.Max(pos, 0), new DropLocal(o));
                }
                Assign(LocalPlace(o), Eval(a.Value, ty), false);
                Assign(view, Operand.Of(Use.Share, LocalPlace(o)), true);
            }
            else HoistTemps(() => Assign(view, Borrowed(a.Value, ty), true));
            return view;
        }
        var v = Snapshot(Eval(a.Value, ty), HasEffects(target) || target.DescendantsAndSelf().Any(o => o is IPropertyReferenceOperation q && !IsAuto(q)));
        var to = MutPlaceOf(target);
        Assign(to, v, false);
        return to;
    }

    private void DeconstructAssign(IDeconstructionAssignmentOperation d)
    {
        var target = d.Target is IDeclarationExpressionOperation e ? e.Expression : d.Target;
        if (target is not ITupleOperation t) { Report("BS9001", d, "deconstruction"); return; }
        DeconstructionInfo? how = d.Syntax is AssignmentExpressionSyntax written ? Model(written).GetDeconstructionInfo(written) : null;
        var value = d.Value;
        while (value is IConversionOperation { IsImplicit: true } c && c.Conversion.IsIdentity) value = c.Operand;
        if (IsPlace(value) && !IsMoved(value)) { Deconstruct(t, Strip(PlaceOf(value, hoist: true)), false, how); return; }
        var ty = Ty.Of(value.Type ?? (value as ITupleOperation)?.NaturalType);
        Early(t, value);
        Place v = null!;
        HoistTemps(() => v = Hold(new RUse(Eval(value, ty))));
        Deconstruct(t, v, true, how);
    }

    /// <summary>What a `Deconstruct` written in the program gives; null where the parts are the fields themselves.</summary>
    private List<Place>? PartsOf(Place from, IMethodSymbol? m, IOperation at)
    {
        if (m is null || m.IsImplicitlyDeclared) return null;
        from = Strip(from);
        if (m.ReducedFrom is { } whole) m = m.TypeArguments.IsEmpty ? whole : whole.Construct([.. m.TypeArguments]);
        var ps = m.Parameters.Skip(m.IsStatic ? 1 : 0).ToList();
        var parts = ps.ConvertAll(p =>
        {
            var place = Temp(Signature.ParamTy(p).Elem!, block: true);
            Emit(place, new RDefault(place.Ty));
            return place;
        });
        var args = parts.Select(p => Operand.Of(Use.RefMut, p));
        if (m.IsStatic)
        {
            var self = Signature.ParamTy(m.Parameters[0]);
            args = args.Prepend(self.Kind == TyKind.Ref ? Operand.Of(self.Mut ? Use.RefMut : Use.RefShare, from) : Borrow(from));
        }
        Hold(Call(m, m.IsStatic ? null : ReceiverOf(from, m), [.. args], m.IsStatic ? CallKind.Direct : KindOf(m, from.Ty.Bare), from.Ty.Bare, at));
        return parts;
    }

    private void Deconstruct(ITupleOperation t, Place from, bool owned = false, DeconstructionInfo? how = null)
    {
        from = Strip(from);
        if (PartsOf(from, how?.Method, t) is { } given)
        {
            for (int i = 0; i < given.Count; i++) Receive(t, i, given[i], true, how!.Value.Nested.ElementAtOrDefault(i));
            return;
        }
        var bare = from.Ty.Bare;
        var names = bare.Def is { Name: "ValueTuple" } ? Enumerable.Range(1, t.Elements.Length).Select(i => "f_Item" + i).ToList()
            : bare.Def?.InstanceConstructors.FirstOrDefault(c => c.Parameters.Length == t.Elements.Length && SymbolFacts.Syntax(c) is TypeDeclarationSyntax)?.Parameters.Select(p => "a_" + Names.Safe(p.Name)).ToList();
        if (names is null) { Report("BS9001", t, "deconstruction of " + bare); return; }
        for (int i = 0; i < names.Count; i++)
        {
            var f = bare.OwnFields.First(x => x.Name == names[i]);
            Receive(t, i, from.Field(f.Name, f.Type), owned, how?.Nested.ElementAtOrDefault(i));
        }
    }

    /// <summary>One part of a deconstruction goes to its variable or place.</summary>
    private void Receive(ITupleOperation t, int i, Place part, bool owned, DeconstructionInfo? how)
    {
        bool take = owned && part.Ty.Kind != TyKind.View;
        var e = t.Elements[i];
        bool declares = e is IDeclarationExpressionOperation || t.Syntax.Parent is DeclarationExpressionSyntax || t.Syntax is ParenthesizedVariableDesignationSyntax or DeclarationExpressionSyntax;
        if (e is IDeclarationExpressionOperation de) e = de.Expression;
        switch (e)
        {
            case IDiscardOperation: break;
            case ITupleOperation nested: Deconstruct(nested, part, owned, how); break;
            case ILocalReferenceOperation l when declares || l.IsDeclaration:
                _vars.Remove(l.Local);
                int v = DeclareLocal(l.Local, take ? part.Ty : Ty.ViewOf(part.Ty));
                Assign(LocalPlace(v), take ? Take(part) : Borrow(part), true);
                break;
            default:
                if (!take && !part.Ty.IsCopy) Report("BS1007", e, Describe(e));
                Assign(MutPlaceOf(e), Take(part), false);
                break;
        }
    }

    // ---- text ----

    private Rvalue Concat(IReadOnlyList<Operand> parts) => new RNative("$concat", [.. parts], Ty.String);

    private Operand Part(IInterpolatedStringContentOperation c)
    {
        if (c is IInterpolatedStringTextOperation t) return Operand.Const(t.Text.ConstantValue.Value, Ty.String);
        if (c is not IInterpolationOperation i) { Report("BS9001", c, c.Kind); return Operand.Const("", Ty.String); }
        Operand text;
        if (i.FormatString?.ConstantValue.Value is string f)
        {
            text = Formatted(i.Expression, f);
        }
        else text = TextOf(i.Expression);
        if (i.Alignment is { } a) text = Borrow(Hold(new RNative("bs_string_pad", [text, Eval(a, Ty.I32)], Ty.String)));
        return text;
    }

    /// <summary>`{x:format}`: the text `IFormattable` gives. A T? without a value writes nothing.</summary>
    private Operand Formatted(IOperation op, string format)
    {
        op = Unboxed(op);
        var p = Strip(PlaceOf(op));
        var bare = p.Ty.Bare;
        bool nullable = bare.Kind == TyKind.Struct && bare.Def!.IsSystem("Nullable", 1);
        Operand Write(Place at)
        {
            var ty = at.Ty.Bare;
            if (ty.Kind == TyKind.Enum && format is "d" or "D" or "x" or "X") { at = Hold(new RCast(Borrow(at), false, Ty.I64)); ty = Ty.I64; }
            var type = Frontend.Library.GetTypeByMetadataName("System.IFormattable")!;
            var sort = nullable ? ((INamedTypeSymbol)op.Type!).TypeArguments[0] : op.Type!;
            if (ty != Ty.I64 && !SymbolEqualityComparer.Default.Equals(sort, type) && !sort.AllInterfaces.Contains(type, SymbolEqualityComparer.Default)
                && !(sort is ITypeParameterSymbol tp && tp.ConstraintTypes.Any(c => SymbolEqualityComparer.Default.Equals(c, type) || c.AllInterfaces.Contains(type, SymbolEqualityComparer.Default))))
            {
                Report("BS7004", op, sort.ToDisplayString());
                return Operand.Const("", Ty.String);
            }
            var m = type.GetMembers("ToString").OfType<IMethodSymbol>().Single();
            return Take(Hold(new RCall(MethodRef.Of(m), KindOf(m, ty), [ReceiverOf(at, m), Operand.Const(format, Ty.String)], ty, [], Ty.String)));
        }
        if (!nullable) return Borrow(Hold(new RUse(Write(p))));
        var res = Temp(Ty.String);
        Block has = NewBlock(), none = NewBlock(), end = NewBlock();
        var some = Present(p, has, none);
        _cur = has;
        Assign(res, Write(some), true);
        Goto(end);
        _cur = none;
        Emit(res, new RDefault(Ty.String));
        Goto(end);
        _cur = end;
        return Borrow(res);
    }

    private Operand TextOf(IOperation op)
    {
        op = Unboxed(op);
        if (op.ConstantValue is { HasValue: true, Value: var k })
        {
            if (k is null) return Operand.Const("", Ty.String);
            if (k is string or char or decimal || k is int or long && op.Type is { TypeKind: not TypeKind.Enum }) return Operand.Const(System.Convert.ToString(k, System.Globalization.CultureInfo.InvariantCulture), Ty.String);
        }
        if (Ty.Of(op.Type).Bare.Kind == TyKind.String) return Snapshot(Borrowed(op, Ty.String), true);
        return Text(Strip(PlaceOf(op)));
    }

    private static IOperation Unboxed(IOperation op)
    {
        while (op is IConversionOperation { IsImplicit: true, OperatorMethod: null } c && (c.GetConversion().IsBoxing || c.Conversion.IsReference)) op = c.Operand;
        return op;
    }

    /// <summary>ToString of any place.</summary>
    private Operand Text(Place p)
    {
        p = Strip(p);
        if (p.Ty.Bare.Kind == TyKind.String) return Borrow(p);
        return Borrow(Hold(ObjectCall("ToString", p, [], Ty.String)));
    }

    private static Rvalue ObjectCall(string name, Place p, ImmutableArray<Operand> args, Ty ret)
    {
        var m = Frontend.Library.GetSpecialType(SpecialType.System_Object).GetMembers(name).OfType<IMethodSymbol>().First(x => !x.IsStatic);
        return new RCall(MethodRef.Of(m), CallKind.Constrained, [Operand.Of(Use.RefShare, p), .. args], p.Ty.Bare, [], ret);
    }

    // ---- conversions ----

    private Rvalue IsType(IIsTypeOperation i)
    {
        var p = Strip(PlaceOf(i.ValueOperand));
        var target = Ty.Of(i.TypeOperand);
        var bare = p.Ty.Bare;
        Rvalue v = bare.Kind == TyKind.Sum && bare.Cases.IndexOf(target) is >= 0 and var c ? new RTag(p, c)
            : bare.IsObject ? new RIsType(Borrow(p), target)
            : bare == target ? new RNative("$notnull", [Borrow(p)], Ty.Bool) : new RUse(Operand.Const(false, Ty.Bool));
        return Negated(v, i.IsNegated);
    }

    /// <summary>Refined value to its base type, or the checked opposite.</summary>
    private Rvalue Refine(IConversionOperation c, IMethodSymbol m, Ty from, Ty ty)
    {
        if (from.Bare.Def.IsRefinement())
        {
            var p = Strip(PlaceOf(c.Operand));
            var value = p.Field("f_Value", from.Bare.OwnFields[0].Type);
            if (ty.Kind == TyKind.View) return new RUse(Borrow(value));
            return new RUse(IsWholeLocal(p) && !ty.IsCopy ? Take(value) : Borrow(value));
        }
        var check = m.ContainingType.GetMembers("Check").OfType<IMethodSymbol>().First();
        bool? known = c.Operand.ConstantValue is { HasValue: true, Value: { } k } ? ConstantPredicate.Holds(check, k) : null;
        if (known == false) { Report("BS4001", c.Operand, c.Operand.Syntax, ty); return new RDefault(ty); }
        var v = Hold(new RUse(Eval(c.Operand, from, IsMoved(c))));
        if (known == true)
        {
            var r = Temp(ty);
            Emit(r, new RDefault(ty));
            Assign(r.Field("f_Value", from), Take(v), true);
            return new RUse(Take(r));
        }
        return Checked(v, check, ty, c.Operand.Syntax, !c.IsImplicit);
    }

    private Rvalue Checked(Place v, IMethodSymbol check, Ty ty, SyntaxNode at, bool isExplicit)
    {
        _cur.Stmts.Add(new SRefine(v, ty, isExplicit) { At = at });
        var ok = Hold(new RCall(MethodRef.Of(check), CallKind.Direct, [Borrow(v)], null, [], Ty.Bool));
        Block good = NewBlock(), bad = NewBlock();
        Branch(Operand.Of(Use.Copy, ok), good, bad);
        _cur = bad;
        Emit(null, new RNative("bs_panic", [Borrow(Hold(Concat([Text(v), Operand.Const($" does not satisfy `{ty}`", Ty.String)])))], Ty.Void));
        Terminate(new TUnreachable());
        _cur = good;
        var t = Temp(ty);
        Emit(t, new RDefault(ty));
        Assign(t.Field("f_Value", v.Ty), Take(v), true);
        return new RUse(Take(t));
    }

    private static ITypeSymbol ElementOwner(IOperation array) => array.Type is INamedTypeSymbol { TypeArguments: [var held] } view && view.IsSystem("View", 1) ? held : array.Type!;

    private Rvalue Convert(IConversionOperation c, Ty want)
    {
        var ty = Ty.Of(c.Type);
        var conv = c.GetConversion();
        var from = Ty.Of(c.Operand.Type);
        if (c.Operand is IThrowOperation th) { Fail(th); return new RDefault(ty); }
        if (IsNullConstant(c.Operand)) NotThere(c.Operand, c.Type);
        if (IsNullConstant(c.Operand) && c.OperatorMethod is null) return new RDefault(want.Kind == TyKind.View ? want : ty);

        if (conv.IsUnion)
        {
            int i = ty.Cases.IndexOf(from);
            if (i < 0) { Report("BS9001", c, $"conversion from {from} to {ty}"); return new RDefault(ty); }
            return new RSum(i, Eval(c.Operand, from, IsMoved(c)), ty);
        }
        if (c.OperatorMethod is { } m)
        {
            if (m.ContainingType.IsSystem("View", 1)) return new RUse(Borrowed(c.Operand, from.Bare));
            if (m.ContainingType.IsSystem("Result", 2))
            {
                var t = Temp(ty);
                Emit(t, new RDefault(ty));
                Assign(t.Field("f_value", ty.Args[0]), Eval(c.Operand, ty.Args[0], implicitMove: true), true);
                return new RUse(Take(t));
            }
            if (m.ContainingType.IsRefinement()) return Refine(c, m, from, ty);
            return Call(m, null, [Argument(m.Parameters[0], c.Operand)], CallKind.Direct, null, c);
        }
        if (conv.IsNullable)
        {
            bool fn = from.Kind == TyKind.Struct && from.Def!.IsSystem("Nullable", 1), tn = ty.Kind == TyKind.Struct && ty.Def!.IsSystem("Nullable", 1);
            if (!fn && tn)
            {
                var v = Eval(c.Operand, from);
                if (v.Use == Use.Const) v = Operand.Const(v.Value, ty.Args[0]);
                else if (from != ty.Args[0]) v = Operand.Of(Use.Copy, Hold(Cast(v, from, c.IsChecked, ty.Args[0], c)));
                return new RUse(NullableOf(v, ty));
            }
            if (fn)
            {
                var src = Strip(PlaceOf(c.Operand));
                Block has = NewBlock(), none = NewBlock(), end = NewBlock();
                var res = Temp(ty);
                var some = Present(src, has, none);
                _cur = has;
                var inner = tn ? ty.Args[0] : ty;
                Operand v = inner == some.Ty ? Take(some) : Operand.Of(Use.Copy, Hold(Cast(Borrow(some), some.Ty, c.IsChecked, inner, c)));
                Assign(res, tn ? NullableOf(v, ty) : v, true);
                Goto(end);
                _cur = none;
                if (tn) Emit(res, new RDefault(ty));
                else Emit(null, new RNative("bs_panic", [Operand.Const("T? has no value", Ty.String)], Ty.Void));
                Goto(end);
                _cur = end;
                return new RUse(Take(res));
            }
        }
        if (conv.IsInterpolatedStringHandler && c.Operand is IInterpolatedStringHandlerCreationOperation handler) return Handler(handler);
        if (conv.IsNumeric || conv.IsEnumeration || conv.IsPointer || conv.IsIntPtr) return Cast(Eval(c.Operand, from), from, c.IsChecked, ty, c);
        if (c.Conversion.IsReference || conv.IsBoxing || conv.IsUnboxing)
        {
            if (from.Kind == TyKind.Param && ty.Kind == TyKind.Param) return new RCast(Eval(c.Operand, from), true, ty);
            if (from.Bare.Kind == TyKind.Array && ty.Kind == TyKind.Interface && ty.Args.Length == 1)
            {
                // An array that somebody owns is walked where it is; a new one goes with the object.
                bool lent = Category(c.Operand) == Cat.Place;
                var make = Frontend.Library.GetTypeByMetadataName("System.Linq.Enumerable")!.GetMembers(lent ? "Lend" : "Keep").OfType<IMethodSymbol>().Single().Construct(((IArrayTypeSymbol)ElementOwner(c.Operand)).ElementType);
                return new RCast(Take(Hold(Call(make, null, [lent ? Borrowed(c.Operand, from.Bare) : Eval(c.Operand, from.Bare)], CallKind.Direct, null, c))), false, ty);
            }
            if (!from.Bare.IsObject && ty.IsObject)
            {
                bool borrow = Category(c.Operand) == Cat.Place && !from.IsCopy;
                return new RBox(borrow ? Borrowed(c.Operand, from) : Eval(c.Operand, from), ty);
            }
            bool view = Category(c.Operand) == Cat.Place;
            var v = view ? Borrowed(c.Operand, from) : Eval(c.Operand, from);
            return new RCast(v, !c.IsTryCast, view ? Ty.ViewOf(ty) : ty);
        }
        if (c.Operand is IObjectCreationOperation or ITupleOperation or ICollectionExpressionOperation or IInterpolatedStringOperation or IDefaultValueOperation || conv.IsIdentity || conv.IsConditionalExpression || conv.IsSwitchExpression || conv.IsTupleLiteralConversion || conv.IsDefaultLiteral)
        {
            var o = want.Kind == TyKind.View ? Borrowed(c.Operand, ty) : Eval(c.Operand, ty);
            return new RUse(o);
        }
        if (IsPlace(c.Operand) || conv.Exists) { Report("BS9001", c, $"conversion from {from} to {ty}"); }
        return new RDefault(ty);
    }
}
