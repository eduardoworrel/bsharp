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
    // What a `$"..."` is created with has the syntax of the argument it stands for, and only reads it.
    private static bool IsMoved(IOperation op) => op is not IInterpolatedStringHandlerArgumentPlaceholderOperation && MarkedBy(op, "move");

    private static bool MarkedBy(IOperation op, string word)
    {
        for (var s = op.Syntax.Parent; s is ParenthesizedExpressionSyntax or CheckedExpressionSyntax; s = s.Parent)
            if (s is CheckedExpressionSyntax c && c.Keyword.Text == word) return true;
        return op.Syntax is CheckedExpressionSyntax own && own.Keyword.Text == word;
    }

    // ---- places ----

    private static int AnonymousItem(IPropertySymbol p) => p.ContainingType.IsAnonymousType ? p.ContainingType.GetMembers().OfType<IPropertySymbol>().ToList().FindIndex(x => x.Name == p.Name) : -1;
    private static bool IsAuto(IPropertyReferenceOperation p) => p.Property.ContainingType.IsAnonymousType || Signature.BackingField(p.Property) != null;

    private bool IsPlace(IOperation op) => op switch
    {
        ILocalReferenceOperation or IParameterReferenceOperation or IFieldReferenceOperation { Field.IsConst: false } or IArrayElementReferenceOperation
            or IInstanceReferenceOperation or IInterpolatedStringHandlerArgumentPlaceholderOperation or IConditionalAccessInstanceOperation => true,
        IPropertyReferenceOperation p => IsAuto(p) || p.Property.ReturnsByRef || p.Property.ReturnsByRefReadonly,
        IInvocationOperation i => i.TargetMethod.ReturnsByRef || i.TargetMethod.ReturnsByRefReadonly,
        IImplicitIndexerReferenceOperation i => IsItem(i),
        IParenthesizedOperation p => IsPlace(p.Operand),
        IUnaryOperation { OperatorKind: UnaryOperatorKind.None } => true,
        ISimpleAssignmentOperation => true,
        IDeclarationExpressionOperation d => IsPlace(d.Expression),
        IConversionOperation c => (PassThrough(c) || Unrefines(c)) && IsPlace(c.Operand),
        IDiscardOperation or IConditionalOperation { IsRef: true } => true,
        _ => op.Kind == OperationKind.None && (op.ChildOperations.Count == 1 && op.ChildOperations.First().Type is IPointerTypeSymbol || op.Syntax is ElementAccessExpressionSyntax && op.ChildOperations.Count == 2), // *p, p[i]
    };

    /// <summary>A refined text or list as its base type: it is the value inside, with the same owner.</summary>
    internal static bool Unrefines(IConversionOperation c) => c.OperatorMethod is { } m && m.ContainingType.IsRefinement() && Ty.Of(c.Operand.Type).Bare.Def.IsRefinement() && !Ty.Of(c.Type).IsCopy;

    /// <summary>Conversion that does not change the representation.</summary>
    private static bool PassThrough(IConversionOperation c)
    {
        if (c.OperatorMethod?.ContainingType.IsSystem("View", 1) == true) return true;
        if (c.OperatorMethod != null || c.GetConversion().IsUnion) return false;
        if (c.Conversion.IsIdentity) return true;
        if (!c.Conversion.IsReference || !c.Conversion.IsImplicit) return false;
        // string and arrays have their own representation: becoming object/interface needs a box.
        return Ty.Of(c.Operand.Type).Bare is { IsObject: true };
    }

    /// <summary>Place of an expression; values become temporaries.</summary>
    private Place PlaceOf(IOperation op, bool hoist = false)
    {
        if (_early.TryGetValue(op, out var early)) return early;
        var p = PlaceCore(op, hoist);
        if (IsAsserted(op) && IsPlace(op)) CheckAsserted(op, p);
        return p;
    }

    /// <summary>`x!` says that a value is there. The program checks it.</summary>
    private static bool IsAsserted(IOperation op)
    {
        var type = op.Type is INamedTypeSymbol n && n.IsSystem("View", 1) ? n.TypeArguments[0] : op.Type;
        if (type is not { IsReferenceType: true } || IsNullConstant(op) || op is IDefaultValueOperation or IConversionOperation { Operand: IDefaultValueOperation }) return false;
        for (var s = op.Syntax.Parent; s is ParenthesizedExpressionSyntax or CheckedExpressionSyntax or PostfixUnaryExpressionSyntax; s = s.Parent)
            if (s.RawKind == (int)SyntaxKind.SuppressNullableWarningExpression) return true;
        return false;
    }

    private void CheckAsserted(IOperation op, Place p)
    {
        p = Strip(p);
        if (p.Ty.Bare.Kind is not (TyKind.String or TyKind.Array or TyKind.Class or TyKind.Interface or TyKind.Delegate)) return;
        var there = Hold(new RNative("$notnull", [Borrow(p)], Ty.Bool));
        Block good = NewBlock(), bad = NewBlock();
        Branch(Operand.Of(Use.Copy, there), good, bad);
        _cur = bad;
        Emit(null, new RNative("bs_panic", [Operand.Const($"`{Describe(op)}!` has no value", Ty.String)], Ty.Void));
        Terminate(new TUnreachable());
        _cur = good;
    }

    private Place PlaceCore(IOperation op, bool hoist)
    {
        switch (op)
        {
            case ILocalReferenceOperation l: return Variable(l.Local);
            case IParameterReferenceOperation p: return Variable(p.Parameter);
            case IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ImplicitReceiver or InstanceReferenceKind.InterpolatedStringHandler or InstanceReferenceKind.PatternInput }: return _implicitReceivers.Peek();
            case IInterpolatedStringHandlerArgumentPlaceholderOperation { PlaceholderKind: InterpolatedStringArgumentPlaceholderKind.TrailingValidityArgument }: return _validity!;
            case IInterpolatedStringHandlerArgumentPlaceholderOperation h when _given.TryGetValue(h.PlaceholderKind == InterpolatedStringArgumentPlaceholderKind.CallsiteReceiver ? -1 : h.ArgumentIndex, out var given): return given;
            case IInterpolatedStringHandlerArgumentPlaceholderOperation: Report("BS9001", op, "text created with this argument"); return Hold(new RDefault(Ty.Of(op.Type)));
            case IInstanceReferenceOperation: return This();
            case IConditionalAccessInstanceOperation: return _conditionalInstances.Peek();
            case IParenthesizedOperation p: return PlaceOf(p.Operand, hoist);
            case IDiscardOperation: return Hold(new RDefault(Ty.Of(op.Type)));
            case IDeclarationExpressionOperation d: return PlaceOf(d.Expression, hoist);
            case IFieldReferenceOperation { Field.IsConst: false } f:
                if (f.Field.IsStatic) return new Place(-1, [], Ty.Of(f.Field.Type), f.Field.OriginalDefinition);
                var owner = Strip(PlaceOf(f.Instance!, hoist));
                if (owner.Ty.Bare.Kind is TyKind.Int or TyKind.Bool or TyKind.Char or TyKind.Float) return owner; // m_value of the primitives
                return owner.Field(Ty.FieldName(f.Field), Ty.Of(f.Field.Type));
            case IConditionalOperation { IsRef: true } c:
            {
                // `ref (test ? ref a : ref b)` is one of the two places.
                var chosen = Temp(Ty.RefTo(Ty.Of(c.Type), _wantMut), block: hoist);
                Block yes = NewBlock(), no = NewBlock(), end = NewBlock();
                Condition(c.Condition, yes, no);
                void Point(IOperation at) { Assign(chosen, Operand.Of(_wantMut ? Use.RefMut : Use.RefShare, Strip(PlaceOf(at, hoist))), true); Goto(end); }
                _cur = yes; Point(c.WhenTrue);
                _cur = no; Point(c.WhenFalse!);
                _cur = end;
                return Strip(chosen);
            }
            case IPropertyReferenceOperation p when AnonymousItem(p.Property) is >= 0 and var item:
                var whole = Strip(PlaceOf(p.Instance!, hoist));
                return whole.Field(whole.Ty.Bare.OwnFields[item].Name, whole.Ty.Bare.OwnFields[item].Type);
            case IPropertyReferenceOperation p when Signature.BackingField(p.Property) is { } bf:
                if (bf.IsStatic) return new Place(-1, [], Ty.Of(p.Type), bf);
                return Strip(PlaceOf(p.Instance!, hoist)).Field(Ty.FieldName(bf), Ty.Of(p.Type));
            case IArrayElementReferenceOperation { Indices: [var range] } a when range.Type is INamedTypeSymbol { Name: "Range" } rt && rt.IsSystem("Range", 0):
                return Slice(Strip(PlaceOf(a.ArrayReference, hoist)), range, a, hoist);
            case IArrayElementReferenceOperation { Indices.Length: 1 } a:
                var arr = Strip(PlaceOf(a.ArrayReference, hoist));
                var ix = Hold(new RUse(FromEnd(a.Indices[0], () => Operand.Of(Use.Copy, Hold(new RArrayLength(arr))))));
                return arr.Index(ix.Local, Ty.Of(a.Type));
            case IArrayElementReferenceOperation { Indices.Length: > 1 and <= 8 } a:
            {
                var grid = Strip(PlaceOf(a.ArrayReference, hoist));
                var parts = new List<Operand>();
                for (int d = 0; d < a.Indices.Length; d++)
                {
                    parts.Add(Side(grid, d));
                    parts.Add(Operand.Of(Use.Copy, Hold(new RUse(Eval(a.Indices[d], Ty.I32)))));
                }
                return ItemsOf(grid).Index(Hold(Dimensions("At", parts, a)).Local, Ty.Of(a.Type));
            }
            case IUnaryOperation { OperatorKind: UnaryOperatorKind.None } u: return Pointee(u.Operand);
            case ISimpleAssignmentOperation a: return AssignTo(a);
            case IImplicitIndexerReferenceOperation i when IsItem(i):
            {
                var (from, position) = FromEnd(i, hoist);
                if (from.Ty.Bare.Kind == TyKind.Array) return from.Index(position.Local, Ty.Of(i.Type));
                var getter = ((IPropertySymbol)i.IndexerSymbol).GetMethod!;
                var item = Call(getter, ReceiverOf(from, getter, _wantMut), [Operand.Of(Use.Copy, position)], KindOf(getter, i.Instance), from.Ty.Bare, i);
                if (!_wantMut) item = Narrowed(item);
                var slot = Temp(item.Ty, hoist);
                Emit(slot, item);
                return slot;
            }
            case IConversionOperation c when PassThrough(c) && IsPlace(c.Operand):
                return PlaceOf(c.Operand, hoist);
            case IConversionOperation c when Unrefines(c) && IsPlace(c.Operand):
                return Strip(PlaceOf(c.Operand, hoist)).Field("f_Value", Ty.Of(c.Type));
        }
        if (op.Kind == OperationKind.None && op.ChildOperations.Count == 1 && op.ChildOperations.First().Type is IPointerTypeSymbol) return Pointee(op.ChildOperations.First());
        if (op.Kind == OperationKind.None && op.Syntax is ElementAccessExpressionSyntax && op.ChildOperations.Count == 2)
        {
            var kids = op.ChildOperations.ToArray();
            var ptr = Eval(kids[0], Ty.Of(kids[0].Type));
            var off = Eval(kids[1], Ty.Of(kids[1].Type));
            return Hold(new RBin("+", ptr, off, ptr.Ty, false, ptr.Ty)).Deref();
        }

        if (IsPlace(op) && op is IInvocationOperation or IPropertyReferenceOperation && IsPlace(op))
        {
            Rvalue rv = null!;
            if (hoist) HoistTemps(() => rv = CallValue(op)!); else rv = CallValue(op)!;
            var t = Temp(rv.Ty, hoist);
            Emit(t, rv);
            return t; // Ref: the user removes it with Strip
        }

        // Value: materialise it.
        var ty = Ty.Of(op.Type);
        if (hoist)
        {
            Place r = null!;
            HoistTemps(() => r = Materialize(op, ty));
            return r;
        }
        return Materialize(op, ty);
    }

    private Place Pointee(IOperation pointer)
    {
        var o = Eval(pointer, Ty.Of(pointer.Type));
        return (o is { Use: Use.Copy, Place: { IsLocal: true } p } ? p : Hold(new RUse(o))).Deref();
    }

    private Place Materialize(IOperation op, Ty ty)
    {
        // A literal belongs to the program, so it outlives everything that borrows it.
        if (op.ConstantValue is { HasValue: true, Value: string }) return Hold(new RUse(Operand.Const(op.ConstantValue.Value, Ty.ViewOf(ty))));
        if (Category(op) == Cat.Place && !ty.IsCopy)
        {
            var b = Borrowed(op, ty);
            return b.Use == Use.Copy && b.Place!.IsLocal ? b.Place : Hold(new RUse(b));
        }
        return Hold(new RUse(Eval(op, ty)));
    }

    // ---- reading ----

    private Operand Borrow(Place p)
    {
        p = Strip(p);
        return Operand.Of(p.Ty.IsCopy ? Use.Copy : Use.Share, p);
    }

    /// <summary>Borrowed value, with the same bits. Rvalues become temporaries of the current scope.</summary>
    private Operand Borrowed(IOperation op, Ty ty)
    {
        if (_early.TryGetValue(op, out var early)) return Borrow(early);
        var saved = _wantMut;
        _wantMut = false;
        var at = _at;
        _at = op.Syntax;
        var r = BorrowedCore(op, ty);
        _at = at;
        _wantMut = saved;
        return r;
    }

    private Operand BorrowedCore(IOperation op, Ty ty)
    {
        if (op.ConstantValue is { HasValue: true, Value: null }) NotThere(op, op.Type);
        if (op.ConstantValue.HasValue) return Constant(op.ConstantValue.Value, ty);
        if (IsMoved(op)) return Borrow(Hold(new RUse(Eval(op, ty))));
        switch (op)
        {
            case IParenthesizedOperation p: return Borrowed(p.Operand, ty);
            case IConditionalOperation { WhenFalse: not null } or ICoalesceOperation or ISwitchExpressionOperation or IConditionalAccessOperation when !ty.IsCopy:
                // Literals belong to the program: choosing between them borrows.
                var t = Temp(Category(op) == Cat.Place || Category(op) == Cat.Neutral && ty.Kind == TyKind.String ? Ty.ViewOf(ty) : ty);
                Into(op, t, ty);
                return Borrow(t);
            case IDelegateCreationOperation d: return Closure(d, owned: false);
        }
        if (IsPlace(op)) return Borrow(PlaceOf(op));
        if (op is IConversionOperation c && PassThrough(c)) return Borrowed(c.Operand, ty);
        var v = Rvalue(op, ty);
        if (v is RUse { Value: { Use: Use.Const } k }) return k;
        return Borrow(Hold(v));
    }

    /// <summary>Owned value (or a copy, for Copy types).</summary>
    private Operand Eval(IOperation op, Ty ty, bool implicitMove = false)
    {
        if (_early.TryGetValue(op, out var early)) return Take(early);
        var saved = _wantMut;
        _wantMut = false;
        var at = _at;
        _at = op.Syntax;
        var r = EvalCore(op, ty, implicitMove);
        if (r.Place != null && IsAsserted(op) && !IsPlace(op)) CheckAsserted(op, r.Place);
        _at = at;
        _wantMut = saved;
        return r;
    }

    private Operand EvalCore(IOperation op, Ty ty, bool implicitMove)
    {
        if (op.ConstantValue is { HasValue: true, Value: null }) NotThere(op, op.Type);
        if (op.ConstantValue.HasValue && op is not IDelegateCreationOperation) return Constant(op.ConstantValue.Value, ty);
        if (ty.Kind == TyKind.View && op is IConversionOperation { OperatorMethod: { } vm } vc && vm.ContainingType.IsSystem("View", 1)) return Borrowed(vc.Operand, ty.Elem!);
        switch (op)
        {
            case IParenthesizedOperation p: return Eval(p.Operand, ty, implicitMove);
            case IConditionalOperation { WhenFalse: not null } or ICoalesceOperation or ISwitchExpressionOperation or IConditionalAccessOperation:
                var t = Temp(ty);
                Into(op, t, ty);
                return Take(t);
            case IDelegateCreationOperation d: return Closure(d, owned: true);
        }

        if (IsPlace(op))
        {
            var p = Strip(PlaceOf(op));
            if (p.Ty.IsCopy && !(p.Ty.Kind == TyKind.View && !ty.IsBorrow)) return Operand.Of(Use.Copy, p);
            if (p.Ty.Kind == TyKind.View && (ty.IsBorrow || p.Ty.Elem!.IsCopy)) return Operand.Of(Use.Copy, p);
            if (p.Ty.Kind == TyKind.View || !(IsMoved(op) || implicitMove && (IsWholeLocal(p) || op is IConversionOperation inside && Unrefines(inside) && p.Projs.Length == 1)))
                Report(IsMoved(op) ? "BS1003" : "BS1007", op, Describe(op));
            return Operand.Of(Use.Move, p);
        }
        if (op is IConversionOperation c && PassThrough(c))
        {
            var r = Eval(c.Operand, Ty.Of(c.Operand.Type) is { IsBorrow: true } b ? b : ty, implicitMove || IsMoved(op));
            if (r.Ty.Kind == TyKind.View && !ty.IsBorrow && !r.Ty.Elem!.IsCopy) Report("BS1007", op, Describe(op));
            return r;
        }

        var v = Rvalue(op, ty);
        if (v is RUse { Value: { Use: Use.Const, Ty.Kind: TyKind.View } } && !ty.IsBorrow) Report("BS1007", op, Describe(op));
        if (v is RUse { Value: { Use: not Use.Const, Ty: { Kind: TyKind.View, Elem.IsCopy: false } } } && !ty.IsBorrow) Report("BS1007", op, Describe(op));
        if (v is RUse u) return u.Value;
        var held = Hold(v);
        if (held.Ty.Kind == TyKind.View && !ty.IsBorrow && !held.Ty.Elem!.IsCopy) Report("BS1007", op, Describe(op));
        return Take(held);
    }

    private static bool IsWholeLocal(Place p) => p.IsLocal && p.Static is null;

    private static Operand Take(Place t) => Operand.Of(t.Ty.IsCopy ? Use.Copy : Use.Move, t);

    private static string Describe(IOperation op)
    {
        var s = op.Syntax.ToString();
        return s.Length > 40 ? s[..37] + "..." : s;
    }

    private Operand Constant(object? v, Ty ty)
    {
        if (v is null) return Operand.Const(null, ty.Bare);
        if (ty.Bare.Kind is TyKind.Struct && ty.Bare.Def!.IsSystem("Nullable", 1)) return NullableOf(Operand.Const(v, ty.Bare.Args[0]), ty.Bare);
        if (ty.Bare.IsObject) return Take(Hold(new RBox(Operand.Const(v, v switch { string => Ty.String, bool => Ty.Bool, char => Ty.Char, double => Ty.F64, float => Ty.F32, long => Ty.I64, uint => Ty.U32, ulong => Ty.U64, decimal => Ty.Of(Frontend.Library.GetSpecialType(SpecialType.System_Decimal)), _ => Ty.I32 }), ty.Bare)));
        return Operand.Const(v, ty.Bare);
    }

    private Operand NullableOf(Operand v, Ty ty)
    {
        var t = Temp(ty);
        Assign(t.Field("f_hasValue", Ty.Bool), Operand.Const(true, Ty.Bool), true);
        Assign(t.Field("f_value", ty.Args[0]), v, true);
        return Take(t);
    }

    private Operand Bool(IOperation op) => Eval(op, Ty.Bool);

    // ---- branching expressions ----

    /// <summary>Writes into <paramref name="to"/> an expression that picks between branches.</summary>
    private void Into(IOperation op, Place to, Ty ty)
    {
        Operand Arm(IOperation v) => to.Ty.Kind == TyKind.View ? Borrowed(v, ty) : Eval(v, ty);
        void Put(IOperation v)
        {
            var inner = Unconverted(v);
            if (inner is IThrowOperation t) { Fail(t); return; }
            Assign(to, Arm(v), true);
        }

        switch (op)
        {
            case IConditionalOperation c:
            {
                Block t = NewBlock(), f = NewBlock(), end = NewBlock();
                Condition(c.Condition, t, f);
                _cur = t; Put(c.WhenTrue); Goto(end);
                _cur = f; Put(c.WhenFalse!); Goto(end);
                _cur = end;
                break;
            }
            case ISwitchExpressionOperation s:
            {
                var end = NewBlock();
                var (input, owned) = Scrutinee(s.Value);
                foreach (var arm in s.Arms)
                {
                    Block body = NewBlock(), next = NewBlock();
                    Match(input, arm.Pattern, owned && arm.Guard is null, body, next, arm.Guard);
                    _cur = body;
                    Put(arm.Value);
                    Goto(end);
                    _cur = next;
                }
                Emit(null, new RNative("bs_no_match", [], Ty.Void));
                Terminate(new TUnreachable());
                _cur = end;
                break;
            }
            case ICoalesceOperation c:
            {
                Block has = NewBlock(), none = NewBlock(), end = NewBlock();
                bool own = to.Ty.Kind != TyKind.View;
                Place v;
                if (IsPlace(c.Value) && !IsMoved(c.Value))
                    v = Strip(PlaceOf(c.Value));
                else if (!own && Category(c.Value) == Cat.Place) v = Strip(Hold(new RUse(Borrowed(c.Value, Ty.Of(c.Value.Type)))));
                else v = Strip(Hold(new RUse(Eval(c.Value, Ty.Of(c.Value.Type)))));
                var bare = v.Ty.Bare;
                var some = Present(v, has, none);
                _cur = has;
                if (own && (some.Ty.Kind == TyKind.View && !some.Ty.Elem!.IsCopy || IsPlace(c.Value) && !IsMoved(c.Value) && !some.Ty.IsCopy)) Report("BS1007", c.Value, Describe(c.Value));
                Assign(to, own ? Take(some) : Borrow(some), true);
                Goto(end);
                _cur = none; Put(c.WhenNull); Goto(end);
                _cur = end;
                break;
            }
            case IConditionalAccessOperation c:
            {
                Block has = NewBlock(), none = NewBlock(), end = NewBlock();
                var v = Strip(PlaceOf(c.Operation));
                var some = Present(v, has, none);
                _cur = has;
                _conditionalInstances.Push(some);
                var inner = Ty.Of(c.WhenNotNull.Type);
                if (to.Ty.Kind == TyKind.Void) Discard(c.WhenNotNull);
                else if (ty.Kind == TyKind.Struct && ty.Def!.IsSystem("Nullable", 1) && inner != ty) Assign(to, NullableOf(Eval(c.WhenNotNull, inner), ty), true);
                else Assign(to, Arm(c.WhenNotNull), true);
                _conditionalInstances.Pop();
                Goto(end);
                _cur = none;
                if (to.Ty.Kind != TyKind.Void) Emit(to, new RDefault(to.Ty));
                Goto(end);
                _cur = end;
                break;
            }
        }
    }

    /// <summary>Tests whether T?, Option or Result holds a value and returns the place of the content.</summary>
    private Place Present(Place v, Block has, Block none)
    {
        var bare = v.Ty.Bare;
        if (bare.Kind == TyKind.Struct && bare.Def!.IsSystem("Nullable", 1))
        {
            Branch(Operand.Of(Use.Copy, v.Field("f_hasValue", Ty.Bool)), has, none);
            return v.Field("f_value", bare.Args[0]);
        }
        if (bare.Kind == TyKind.Struct && bare.Def!.IsSystem("Result", 2))
        {
            Branch(Operand.Of(Use.Copy, v.Field("f_failed", Ty.Bool)), none, has);
            return v.Field("f_value", bare.Args[0]);
        }
        if (bare.Kind == TyKind.Sum && bare.Def!.IsSystem("Option", 1))
        {
            var t = Hold(new RTag(v, 1));
            Branch(Operand.Of(Use.Copy, t), has, none);
            return v.Case(1, bare.Cases[1]).Field("a_Value", bare.Args[0]);
        }
        var isNull = Hold(IsNull(v));
        Branch(Operand.Of(Use.Copy, isNull), none, has);
        return v;
    }

    private Rvalue IsNull(Place v) => new RNative("$isnull", [Borrow(v)], Ty.Bool);

    /// <summary>The condition of a statement. Its temporaries, such as the guard of a lock, are gone when the statement goes on, unless a variable of the condition borrows them.</summary>
    private void Decide(IOperation op, Block t, Block f, bool negate = false)
    {
        if (op.DescendantsAndSelf().Any(x => x is IDeclarationExpressionOperation or ISimpleAssignmentOperation && x.Type != null && Ty.Of(x.Type) is { } ty && (ty.IsBorrow || ty.HoldsViews))) { Condition(op, t, f, negate); return; }
        PushScope(temp: true);
        Block yes = NewBlock(), no = NewBlock();
        Condition(op, yes, no, negate);
        _cur = yes; RunCleanup(Top, false); Goto(t);
        _cur = no; PopScope(); Goto(f);
        _cur = NewBlock();
    }

    private void Condition(IOperation op, Block t, Block f, bool negate = false)
    {
        if (negate) (t, f) = (f, t);
        switch (op)
        {
            case IParenthesizedOperation p: Condition(p.Operand, t, f); return;
            case IUnaryOperation { OperatorKind: UnaryOperatorKind.Not, OperatorMethod: null } u: Condition(u.Operand, f, t); return;
            case IBinaryOperation { OperatorKind: BinaryOperatorKind.ConditionalAnd, OperatorMethod: null } b:
            {
                var mid = NewBlock();
                Condition(b.LeftOperand, mid, f); _cur = mid; Condition(b.RightOperand, t, f);
                return;
            }
            case IBinaryOperation { OperatorKind: BinaryOperatorKind.ConditionalOr, OperatorMethod: null } b:
            {
                var mid = NewBlock();
                Condition(b.LeftOperand, t, mid); _cur = mid; Condition(b.RightOperand, t, f);
                return;
            }
            case IIsPatternOperation i:
            {
                var (input, owned) = Scrutinee(i.Value);
                Match(input, i.Pattern, owned, t, f, null);
                return;
            }
        }
        Branch(Bool(op), t, f);
        _cur = NewBlock();
    }

    // ---- patterns ----

    /// <summary>Place examined by a pattern. Owned: the pattern variables may take ownership of the parts.</summary>
    private (Place, bool) Scrutinee(IOperation op)
    {
        var ty = Ty.Of(op.Type);
        // What does not borrow is taken out, and the temporaries it came from end here: a lock is open again.
        bool alone = !ty.IsBorrow && !ty.HoldsViews;
        if (IsPlace(op) && !IsMoved(op))
        {
            if (!alone || !ty.IsCopy) return (Strip(PlaceOf(op, hoist: true)), false);
            PushScope(temp: true);
            var at = Strip(PlaceOf(op));
            if (Top.Items.Count > 0) at = Hold(new RUse(Operand.Of(Use.Copy, at)), block: true);
            PopScope();
            return (at, false);
        }
        if (op is IConversionOperation c && PassThrough(c) && !IsMoved(op)) return Scrutinee(c.Operand);
        Place p = null!;
        if (alone && (ty.IsCopy || IsMoved(op) || Category(op) != Cat.Place))
        {
            PushScope(temp: true);
            p = Hold(new RUse(Eval(op, ty)), block: true);
            PopScope();
            return (p, true);
        }
        HoistTemps(() => p = Category(op) == Cat.Place && !IsMoved(op) ? Hold(new RUse(Borrowed(op, ty))) : Hold(new RUse(Eval(op, ty))));
        return (Strip(p), p.Ty.Kind != TyKind.View);
    }

    private void Match(Place input, IPatternOperation pattern, bool owned, Block yes, Block no, IOperation? guard)
    {
        var binds = new List<(ILocalSymbol, Place)>();
        var bound = NewBlock();
        bool saved = _take;
        _take = owned && guard is null;
        Test(input, pattern, bound, no, binds);
        _cur = bound;
        Declare(binds);
        _take = saved;
        if (guard != null) Condition(guard, yes, no); else Goto(yes);
        _cur = NewBlock();
    }

    private bool _take;

    private void Declare(List<(ILocalSymbol, Place)> binds)
    {
        foreach (var (l, p) in binds)
        {
            _vars.Remove(l);
            bool take = _take && p.Ty.Kind != TyKind.View;
            int i = DeclareLocal(l, take || p.Ty.IsCopy ? p.Ty : Ty.ViewOf(p.Ty));
            Assign(LocalPlace(i), take ? Take(p) : Borrow(p), true);
        }
    }

    private void Test(Place p, IPatternOperation pattern, Block yes, Block no, List<(ILocalSymbol, Place)> binds)
    {
        void Bind(ISymbol? s, Place at) { if (s is ILocalSymbol l) binds.Add((l, at)); }
        switch (pattern)
        {
            case IDiscardPatternOperation: Goto(yes); return;
            case IConstantPatternOperation c:
            {
                if (c.Value.ConstantValue is { HasValue: true, Value: null })
                {
                    if (p.Ty.Bare is { Kind: TyKind.Struct } n && n.Def!.IsSystem("Nullable", 1)) { Branch(Operand.Of(Use.Copy, p.Field("f_hasValue", Ty.Bool)), no, yes); return; }
                    Branch(Operand.Of(Use.Copy, Hold(IsNull(p))), yes, no);
                    return;
                }
                p = Underlying(p, no);
                var ty = p.Ty.Bare;
                Branch(Operand.Of(Use.Copy, Hold(Equal(Borrow(p), Constant(c.Value.ConstantValue.Value, ty), ty))), yes, no);
                return;
            }
            case IRelationalPatternOperation r:
            {
                p = Underlying(p, no);
                Branch(Operand.Of(Use.Copy, Hold(Compute(BinOp(r.OperatorKind), Borrow(p), Constant(r.Value.ConstantValue.Value, p.Ty.Bare), p.Ty.Bare, false, Ty.Bool, r))), yes, no);
                return;
            }
            case IDeclarationPatternOperation d:
            {
                var at = d.MatchedType is null || d.MatchesNull ? p : Narrow(p, Ty.Of(d.MatchedType), no);
                Bind(d.DeclaredSymbol, at);
                Goto(yes);
                return;
            }
            case ITypePatternOperation t: Narrow(p, Ty.Of(t.MatchedType), no); Goto(yes); return;
            case INegatedPatternOperation n:
            {
                // `x is not T t`: the variable exists where the inner pattern matched.
                var inner = new List<(ILocalSymbol, Place)>();
                var matched = NewBlock();
                Test(p, n.Pattern, matched, yes, inner);
                _cur = matched;
                Declare(inner);
                Goto(no);
                return;
            }
            case IBinaryPatternOperation { OperatorKind: BinaryOperatorKind.And } b:
            {
                var mid = NewBlock();
                Test(p, b.LeftPattern, mid, no, binds); _cur = mid;
                var known = Ty.Of(b.RightPattern.InputType); // `Cat and var c`: the left side said what it is
                Test(known.Bare == p.Ty.Bare ? p : Narrow(p, known, no), b.RightPattern, yes, no, binds);
                return;
            }
            case IBinaryPatternOperation b:
            {
                var mid = NewBlock();
                Test(p, b.LeftPattern, yes, mid, binds); _cur = mid; Test(p, b.RightPattern, yes, no, binds);
                return;
            }
            case IRecursivePatternOperation r:
            {
                var at = Narrow(p, Ty.Of(r.MatchedType), no);
                Bind(r.DeclaredSymbol, at);
                var subs = new List<(Place, IPatternOperation)>();
                if (r.DeconstructionSubpatterns.Length > 0 && PartsOf(at, r.DeconstructSymbol as IMethodSymbol, r) is { } given)
                    for (int i = 0; i < given.Count; i++) subs.Add((given[i], r.DeconstructionSubpatterns[i]));
                else if (r.DeconstructionSubpatterns.Length > 0)
                {
                    var def = at.Ty.Bare.Def!;
                    var names = def.IsTupleType || def.Name == "ValueTuple"
                        ? Enumerable.Range(1, r.DeconstructionSubpatterns.Length).Select(i => "f_Item" + i).ToList()
                        : def.InstanceConstructors.First(c => c.Parameters.Length == r.DeconstructionSubpatterns.Length && SymbolFacts.Syntax(c) is TypeDeclarationSyntax)
                            .Parameters.Select(x => "a_" + Names.Safe(x.Name)).ToList();
                    for (int i = 0; i < names.Count; i++)
                    {
                        var f = AllFields(at.Ty.Bare).First(x => x.Name == names[i]);
                        subs.Add((at.Field(f.Name, f.Type), r.DeconstructionSubpatterns[i]));
                    }
                }
                foreach (var (sp, pat) in subs) Then(sp, pat);
                foreach (var s in r.PropertySubpatterns)
                {
                    // A property is read only when what comes before it fits.
                    _implicitReceivers.Push(at);
                    var member = Strip(PlaceOf(s.Member));
                    _implicitReceivers.Pop();
                    Then(member, s.Pattern);
                }
                void Then(Place part, IPatternOperation pattern)
                {
                    var next = NewBlock();
                    Test(part, pattern, next, no, binds);
                    _cur = next;
                }
                Goto(yes);
                return;
            }
            case IListPatternOperation l:
            {
                p = Narrow(p, p.Ty.Bare.Kind == TyKind.Struct && p.Ty.Bare.Def!.IsSystem("Nullable", 1) ? p.Ty.Bare.Args[0] : p.Ty.Bare, no);
                Bind(l.DeclaredSymbol, p);
                int rest = l.Patterns.IndexOf(l.Patterns.FirstOrDefault(x => x is ISlicePatternOperation)!);
                int fixedCount = l.Patterns.Length - (rest < 0 ? 0 : 1);
                bool array = p.Ty.Bare.Kind == TyKind.Array;
                IMethodSymbol? Getter(ISymbol? s) => (s as IPropertySymbol)?.GetMethod ?? s as IMethodSymbol;
                Place From(IMethodSymbol m, params ImmutableArray<Operand> args) => Strip(Hold(Call(m, ReceiverOf(p, m), args, KindOf(m, p.Ty.Bare), p.Ty.Bare, l)));
                var len = Operand.Of(Use.Copy, array ? Hold(new RArrayLength(p)) : From(Getter(l.LengthSymbol)!));
                var fits = NewBlock();
                Branch(Operand.Of(Use.Copy, Hold(new RBin(rest < 0 ? "==" : ">=", len, Operand.Const(fixedCount, Ty.I32), Ty.I32, false, Ty.Bool))), fits, no);
                _cur = fits;
                for (int i = 0; i < l.Patterns.Length; i++)
                {
                    Place item;
                    if (i == rest)
                    {
                        if (((ISlicePatternOperation)l.Patterns[i]).Pattern is not { } inside) continue;
                        var count = Operand.Of(Use.Copy, Hold(new RBin("-", len, Operand.Const(fixedCount, Ty.I32), Ty.I32, false, Ty.I32)));
                        var slice = ((ISlicePatternOperation)l.Patterns[i]).SliceSymbol;
                        item = array ? SliceOf(p, Operand.Const(i, Ty.I32), count) : From(Getter(slice)!, Operand.Const(i, Ty.I32), count);
                        var after = NewBlock();
                        Test(item, inside, after, no, binds);
                        _cur = after;
                        continue;
                    }
                    if (l.Patterns[i] is IDiscardPatternOperation) continue;
                    var at = rest >= 0 && i > rest ? Operand.Of(Use.Copy, Hold(new RBin("-", len, Operand.Const(l.Patterns.Length - i, Ty.I32), Ty.I32, false, Ty.I32))) : Operand.Const(i, Ty.I32);
                    item = array ? p.Index(Hold(new RUse(at)).Local, p.Ty.Bare.Elem!) : From(Getter(l.IndexerSymbol)!, at);
                    var next = NewBlock();
                    Test(item, l.Patterns[i], next, no, binds);
                    _cur = next;
                }
                Goto(yes);
                return;
            }
        }
        Report("BS9001", pattern, pattern.Kind);
        Goto(no);
    }

    private static IEnumerable<(string Name, Ty Type)> AllFields(Ty t)
    {
        for (var x = t; x != null; x = x.BaseClass) foreach (var f in x.OwnFields) yield return (f.Name, f.Type);
    }

    private Place Underlying(Place p, Block no)
    {
        if (p.Ty.Bare is { Kind: TyKind.Struct } n && n.Def!.IsSystem("Nullable", 1))
        {
            var next = NewBlock();
            var v = Present(p, next, no);
            _cur = next;
            return v;
        }
        if (p.Ty.Bare.Kind == TyKind.Struct && p.Ty.Bare.Def.IsRefinement()) return p.Field("f_Value", p.Ty.Bare.OwnFields[0].Type);
        return p;
    }

    /// <summary>Continues in the current block if p has the requested type; jumps to no otherwise.</summary>
    private Place Narrow(Place p, Ty target, Block no)
    {
        var bare = p.Ty.Bare;
        var next = NewBlock();
        if (bare.Kind == TyKind.Sum && bare != target)
        {
            int c = bare.Cases.IndexOf(target);
            if (c < 0) { Goto(no); _cur = next; return p; }
            Branch(Operand.Of(Use.Copy, Hold(new RTag(p, c))), next, no);
            _cur = next;
            return p.Case(c, target);
        }
        if (bare == target && !target.IsObject && target.Kind is not (TyKind.String or TyKind.Array)) { Goto(next); _cur = next; return p; }
        if (bare is { Kind: TyKind.Struct } n && n.Def!.IsSystem("Nullable", 1))
        {
            Goto(next);
            _cur = next;
            var inside = Underlying(p, no);
            return inside.Ty.Bare.Kind == TyKind.Sum && inside.Ty.Bare != target ? Narrow(inside, target, no) : inside;
        }
        if (bare.IsObject && bare != target)
        {
            Branch(Operand.Of(Use.Copy, Hold(new RIsType(Borrow(p), target))), next, no);
            _cur = next;
            var cast = Hold(new RCast(Borrow(p), false, Ty.ViewOf(target)));
            return cast;
        }
        Branch(Operand.Of(Use.Copy, Hold(IsNull(p))), no, next);
        _cur = next;
        return p;
    }

    private void Switch(ISwitchOperation s)
    {
        PushScope();
        var end = NewBlock();
        _labels[s.ExitLabel] = (end, _scopes.Count);
        var (input, owned) = Scrutinee(s.Value);
        var bodies = s.Cases.Select(_ => NewBlock()).ToList();
        Block? def = null;
        for (int i = 0; i < s.Cases.Length; i++)
        {
            foreach (var clause in s.Cases[i].Clauses)
            {
                if (clause.Label is { } label) _labels[label] = (bodies[i], _scopes.Count);
                var next = NewBlock();
                switch (clause)
                {
                    case IDefaultCaseClauseOperation: def = bodies[i]; continue;
                    case IPatternCaseClauseOperation p: Match(input, p.Pattern, owned && p.Guard is null, bodies[i], next, p.Guard); break;
                    case ISingleValueCaseClauseOperation v:
                        if (v.Value.ConstantValue is { HasValue: true, Value: null }) Branch(Operand.Of(Use.Copy, Hold(IsNull(input))), bodies[i], next);
                        else if (Unconverted(v.Value).Type is INamedTypeSymbol ct && Ty.Of(ct).Kind == TyKind.Case) { Narrow(input, Ty.Of(ct), next); Goto(bodies[i]); }
                        else
                        {
                            var at = Underlying(input, next);
                            Branch(Operand.Of(Use.Copy, Hold(Equal(Borrow(at), Constant(v.Value.ConstantValue.Value, at.Ty.Bare), at.Ty.Bare))), bodies[i], next);
                        }
                        break;
                    default: Report("BS9001", clause, clause.Kind); break;
                }
                _cur = next;
            }
        }
        if (def is null && input.Ty.Bare.Kind == TyKind.Sum) CheckExhaustive(s, input.Ty.Bare);
        Goto(def ?? end);
        for (int i = 0; i < s.Cases.Length; i++)
        {
            _cur = bodies[i];
            PushScope();
            foreach (var o in s.Cases[i].Body) Statement(o);
            PopScope();
            Goto(end);
        }
        _cur = end;
        PopScope();
    }

    private void CheckExhaustive(ISwitchOperation s, Ty sum)
    {
        var seen = new HashSet<Ty>();
        void Cover(IPatternOperation p)
        {
            switch (p)
            {
                case ITypePatternOperation t: seen.Add(Ty.Of(t.MatchedType)); break;
                case IDeclarationPatternOperation d: if (d.MatchedType is null) seen.UnionWith(sum.Cases); else seen.Add(Ty.Of(d.MatchedType)); break;
                case IDiscardPatternOperation: seen.UnionWith(sum.Cases); break;
                case IBinaryPatternOperation { OperatorKind: BinaryOperatorKind.Or } b: Cover(b.LeftPattern); Cover(b.RightPattern); break;
                case IRecursivePatternOperation r when r.DeconstructionSubpatterns.All(Total) && r.PropertySubpatterns.All(x => Total(x.Pattern)): seen.Add(Ty.Of(r.MatchedType)); break;
            }
        }
        static bool Total(IPatternOperation p) => p is IDiscardPatternOperation or IDeclarationPatternOperation { MatchedType: null } or IDeclarationPatternOperation { MatchesNull: true };
        foreach (var c in s.Cases)
            foreach (var clause in c.Clauses)
            {
                if (clause is IPatternCaseClauseOperation { Guard: null } p) Cover(p.Pattern);
                else if (clause is ISingleValueCaseClauseOperation v && Unconverted(v.Value).Type is { } t) seen.Add(Ty.Of(t));
            }
        var missing = sum.Cases.Where(c => !seen.Contains(c)).Select(c => c.Def?.Name ?? c.ToString()).ToList();
        if (missing.Count > 0) _diags.Add(Diag.Create("BS5001", ((SwitchStatementSyntax)s.Syntax).SwitchKeyword.GetLocation(), string.Join(", ", missing)));
    }
}
