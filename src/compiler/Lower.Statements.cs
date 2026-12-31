using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

namespace BSharp;

public sealed partial class Lowering
{
    private void Statement(IOperation op)
    {
        var saved = _at;
        _at = op.Syntax;
        switch (op)
        {
            case IBlockOperation b: BlockStatement(b); break;
            case IExpressionStatementOperation e when IsFork(e.Operation): WithTemps(e.Syntax, () => ForkStatement((IInvocationOperation)e.Operation)); break;
            case IExpressionStatementOperation e: WithTemps(e.Syntax, () => Discard(e.Operation, true)); break;
            case IVariableDeclarationGroupOperation g: foreach (var d in g.Declarations) foreach (var v in d.Declarators) Declarator(v, d.Initializer); break;
            case IVariableDeclarationOperation d: foreach (var v in d.Declarators) Declarator(v, d.Initializer); break;
            case IReturnOperation { Kind: not OperationKind.Return } y when !_body.IsIterator: Report("BS8001", y); break;
            case IReturnOperation r: Return(r); break;
            case IConditionalOperation c: If(c); break;
            case IWhileLoopOperation w: While(w); break;
            case IForLoopOperation f: For(f); break;
            case IForEachLoopOperation f: ForEach(f); break;
            case ISwitchOperation s: Switch(s); break;
            case IBranchOperation b: Jump(b); break;
            case ILabeledOperation l:
                var lb = Label(l.Label);
                Goto(lb); _cur = lb;
                if (l.Operation != null) Statement(l.Operation);
                break;
            case IEmptyOperation: break;
            case ILockOperation l: Provide(l); break;
            case ITryOperation t: Try(t); break;
            case IUsingOperation u:
                PushScope();
                Statement(u.Resources is IVariableDeclarationGroupOperation ? u.Resources : u.Resources);
                if (u.Resources is IVariableDeclarationGroupOperation ug) RegisterDispose(ug);
                Statement(u.Body);
                PopScope();
                break;
            case IUsingDeclarationOperation u: Statement(u.DeclarationGroup); RegisterDispose(u.DeclarationGroup); break;
            case ILocalFunctionOperation f:
                // One that captures is compiled when called.
                if (!CapturesOf(f.Symbol) && Lower(f.Symbol, _diags) is { } alone) _body.Functions.Add(alone);
                break;
            case IThrowOperation t: WithTemps(t.Syntax, () => Fail(t)); break;
            default: WithTemps(op.Syntax, () => Discard(op, true)); break;
        }
        _at = saved;
    }

    private void BlockStatement(IBlockOperation b)
    {
        if (b.Syntax.Parent is UnsafeStatementSyntax { UnsafeKeyword.Text: "defer" or "errdefer" } u)
        {
            (_scopes.FindLast(s => !s.Temp) ?? Top).Items.Add(new Deferred(b, u.UnsafeKeyword.Text == "errdefer"));
            return;
        }
        bool isScope = b.Syntax.Parent is UnsafeStatementSyntax { UnsafeKeyword.Text: "scope" };
        PushScope();
        if (isScope) EnterTaskScope();
        foreach (var o in b.Operations) Statement(o);
        PopScope();
    }

    private void EnterTaskScope()
    {
        var t = TaskScopeType();
        if (t is null) return;
        int i = NewLocal("$scope", t, LocalKind.Temp);
        Top.Items.Add(new DropLocal(i));
        Top.TaskScope = i;
        var ctor = t.Def!.InstanceConstructors.First(c => c.Parameters.IsEmpty);
        Emit(LocalPlace(i), new RNew(t));
        Emit(null, new RCall(MethodRef.Of(ctor), CallKind.Direct, [Operand.Of(Use.Mut, LocalPlace(i))], null, [], Ty.Void));
    }

    private void ScopeCall(string name, int scope, params Operand[] args)
    {
        var m = TaskScopeType()!.Def!.GetMembers(name).OfType<IMethodSymbol>().First();
        Emit(null, new RCall(MethodRef.Of(m), CallKind.Direct, [Operand.Of(Use.Mut, LocalPlace(scope)), .. args], null, [], Ty.Void));
    }

    /// <summary>`fork work();` as a statement: the innermost `scope` owns the task.</summary>
    private void ForkStatement(IInvocationOperation i)
    {
        var scope = _scopes.FindLast(s => s.TaskScope >= 0);
        if (scope is null) { Report("BS6001", i); return; }
        if (i.TargetMethod.TypeArguments is [INamedTypeSymbol r] && r.IsSystem("Result", 2)) Report("BS3002", i);
        var m = TaskScopeType()!.Def!.GetMembers("Spawn").OfType<IMethodSymbol>().First(x => x.Arity == i.TargetMethod.Arity);
        if (m.Arity > 0) m = m.Construct([.. i.TargetMethod.TypeArguments]);
        var body = Argument(m.Parameters[0], i.Arguments[0].Value);
        Emit(null, new RCall(MethodRef.Of(m), CallKind.Direct, [Operand.Of(Use.Mut, LocalPlace(scope.TaskScope)), body], null, [], Ty.Void));
    }

    private static bool IsFork(IOperation op) => op is IInvocationOperation { TargetMethod.Name: "Fork" } i && i.TargetMethod.ContainingType.IsIn("System.Threading.Tasks", "Task") && i.TargetMethod.ContainingType.Arity == 0;

    private static Ty? TaskScopeType() => Frontend.Library.GetTypeByMetadataName("System.Threading.Tasks.TaskScope") is { } t ? Ty.Of(t) : null;

    private void Declarator(IVariableDeclaratorOperation v, IVariableInitializerOperation? shared)
    {
        var init = (v.Initializer ?? shared)?.Value;
        _at = v.Syntax;
        if (init is null)
        {
            _vars.Remove(v.Symbol);
            int e = DeclareLocal(v.Symbol);
            return;
        }
        PushScope(temp: true);
        _vars.Remove(v.Symbol);
        var ty = Ty.Of(v.Symbol.Type);
        if (v.Symbol.IsRef)
        {
            bool mut = v.Symbol.RefKind != RefKind.RefReadOnly;
            var place = mut ? MutPlaceOf(init) : Strip(PlaceOf(init));
            int r = DeclareLocal(v.Symbol);
            Assign(LocalPlace(r), Operand.Of(mut ? Use.RefMut : Use.RefShare, place), true);
        }
        else if (_cats.GetValueOrDefault(v.Symbol) == Cat.Place && (!ty.IsCopy || ty.IsBorrow || ty.HoldsViews))
        {
            // Borrow: temporaries of the initialiser live until the end of the block.
            HoistTemps(() =>
            {
                var o = Borrowed(init, ty);
                int i = DeclareLocal(v.Symbol);
                Assign(LocalPlace(i), o, true);
            });
        }
        else
        {
            var o = Eval(init, ty);
            int i = DeclareLocal(v.Symbol);
            Assign(LocalPlace(i), o, true);
        }
        PopScope();
    }

    /// <summary>Temporaries created inside move to the block scope.</summary>
    private void HoistTemps(Action a)
    {
        var target = _scopes.FindLast(s => !s.Temp) ?? Top;
        int before = target.Items.Count;
        PushScope(temp: true);
        a();
        var items = Top.Items;
        _scopes.RemoveAt(_scopes.Count - 1);
        // Temporaries go before the variable declared with them, so they die after it.
        int at = target.Items.Count;
        if (at > before && target.Items[^1] is DropLocal { Local: var last } && _body.Locals[last].Kind == LocalKind.Var) at--;
        target.Items.InsertRange(at, items);
    }

    private void RegisterDispose(IVariableDeclarationGroupOperation g)
    {
        foreach (var d in g.Declarations)
            foreach (var v in d.Declarators)
            {
                var type = v.Symbol.Type;
                var m = type.GetMembers("Dispose").OfType<IMethodSymbol>().FirstOrDefault(x => x.Parameters.IsEmpty)
                    ?? type.AllInterfaces.SelectMany(i => i.GetMembers("Dispose")).OfType<IMethodSymbol>().FirstOrDefault();
                if (m != null) Top.Items.Add(new DisposeLocal(_vars[v.Symbol], m));
            }
    }

    /// <summary>`return`, `yield return` and `yield break`.</summary>
    private void Return(IReturnOperation r)
    {
        if (r.ReturnedValue is { } v)
        {
            var ret = LocalPlace(0);
            WithTemps(r.Syntax, () =>
            {
                if (_method.ReturnsVoid) { Discard(v); return; }
                if (ret.Ty.Kind == TyKind.Ref)
                {
                    var p = Strip(PlaceOf(v));
                    Assign(ret, Operand.Of(ret.Ty.Mut ? Use.RefMut : Use.RefShare, p), true);
                }
                else if (ret.Ty.Kind == TyKind.View && !IsViewTyped(v)) Assign(ret, Borrowed(v, ret.Ty.Elem!), true);
                else Assign(ret, Eval(v, ret.Ty, implicitMove: true), true);
            });
        }
        if (r.Kind == OperationKind.YieldReturn) { Suspend(first: false); return; }
        CleanupTo(0, false);
        Goto(_exit);
        _cur = NewBlock();
    }

    private static bool IsViewTyped(IOperation v) => v.Type is INamedTypeSymbol n && n.IsSystem("View", 1);

    private void If(IConditionalOperation c)
    {
        PushScope(temp: true);
        Block t = NewBlock(), f = NewBlock(), end = c.WhenFalse is null ? f : NewBlock();
        Decide(c.Condition, t, f);
        _cur = t;
        Statement(c.WhenTrue);
        Goto(end);
        if (c.WhenFalse != null)
        {
            _cur = f;
            Statement(c.WhenFalse);
            Goto(end);
        }
        _cur = end;
        PopScope();
    }

    private void Loop(ILoopOperation loop, Action<Block, Block> body)
    {
        Block next = NewBlock(), exit = NewBlock();
        _labels[loop.ContinueLabel] = (next, _scopes.Count);
        _labels[loop.ExitLabel] = (exit, _scopes.Count);
        body(next, exit);
        _cur = exit;
    }

    private void While(IWhileLoopOperation w) => Loop(w, (next, exit) =>
    {
        var body = NewBlock();
        if (!w.ConditionIsTop)
        {
            // do { } while (c)
            Goto(body); _cur = body;
            Statement(w.Body);
            Goto(next); _cur = next;
            PushScope(temp: true);
            Block t = NewBlock(), f = NewBlock();
            Condition(w.Condition!, t, f, w.ConditionIsUntil);
            _cur = t; RunCleanup(Top, false); Goto(body);
            _cur = f; PopScope(); Goto(exit);
            return;
        }
        Goto(next); _cur = next;
        PushScope(); // pattern variables of the condition live for one iteration
        Block test = NewBlock();
        Decide(w.Condition!, body, test, w.ConditionIsUntil);
        _cur = body;
        Statement(w.Body);
        RunCleanup(Top, false);
        Goto(next);
        _cur = test;
        PopScope();
        Goto(exit);
    });

    private void For(IForLoopOperation f)
    {
        PushScope();
        foreach (var o in f.Before) Statement(o);
        Loop(f, (next, exit) =>
        {
            Block head = NewBlock(), body = NewBlock(), done = NewBlock();
            Goto(head); _cur = head;
            PushScope();
            if (f.Condition != null) Decide(f.Condition, body, done); else Goto(body);
            _cur = body;
            Statement(f.Body);
            RunCleanup(Top, false);
            Goto(next); _cur = next;
            foreach (var o in f.AtLoopBottom) Statement(o);
            Goto(head);
            _cur = done;
            PopScope();
            Goto(exit);
        });
        PopScope();
    }

    private void ForEach(IForEachLoopOperation f)
    {
        PushScope();
        var source = f.Collection;
        while (source is IConversionOperation { IsImplicit: true, OperatorMethod: null } c) source = c.Operand;
        var local = f.LoopControlVariable switch { IVariableDeclaratorOperation d => d.Symbol, _ => null };
        Block next = NewBlock(), exit = NewBlock();
        _labels[f.ContinueLabel] = (next, _scopes.Count);
        _labels[f.ExitLabel] = (exit, _scopes.Count);
        Walk(source, f, item => { BindLoopVariable(f, local, item); Statement(f.Body); }, local?.IsRef == true, next, exit);
        PopScope();
    }

    /// <summary>Runs code for each item of a collection, which is borrowed meanwhile.</summary>
    private void Walk(IOperation source, IOperation at, Action<Place> each, bool mut = false, Block? next = null, Block? exit = null)
    {
        next ??= NewBlock();
        exit ??= NewBlock();
        if (source.Type is IArrayTypeSymbol)
        {
            var arr = Strip(PlaceOf(source, hoist: true));
            if (arr.Ty.Bare.Rank > 1) arr = ItemsOf(arr);
            var held = Temp(Ty.ViewOf(arr.Ty, mut), block: true);
            Assign(held, mut ? Operand.Of(Use.Mut, arr) : Borrow(arr), true);
            int ix = NewLocal("$i", Ty.I32, LocalKind.Var);
            Assign(LocalPlace(ix), Operand.Const(0, Ty.I32), true);
            Block head = NewBlock(), body = NewBlock();
            Goto(head); _cur = head;
            var len = Hold(new RArrayLength(held));
            var cond = Hold(new RBin("<", Operand.Of(Use.Copy, LocalPlace(ix)), Operand.Of(Use.Copy, len), Ty.I32, false, Ty.Bool));
            Branch(Operand.Of(Use.Copy, cond), body, exit);
            _cur = body;
            PushScope();
            each(held.Index(ix, held.Ty.Bare.Elem!));
            PopScope();
            Goto(next); _cur = next;
            Emit(LocalPlace(ix), new RBin("+", Operand.Of(Use.Copy, LocalPlace(ix)), Operand.Const(1, Ty.I32), Ty.I32, false, Ty.I32));
            Goto(head);
            _cur = exit;
            return;
        }

        var info = Signature2.ForEach(source);
        if (info is null) { Report("BS9001", at, "a walk over " + source.Type); _cur = exit; return; }
        var (get, moveNext, current) = info.Value;
        Place en;
        if (Signature2.OwnSteps(source) is { } own)
        {
            // A sequence walks itself. What it lends then depends on what it reads from, and not on the sequence.
            (moveNext, current) = own;
            var from = MutPlaceOf(source, hoist: true);
            en = Temp(Ty.ViewOf(from.Ty.Bare, true), block: true);
            Emit(en, new RUse(Operand.Of(Use.Mut, from)));
        }
        else if (Signature2.Lazily(source) is { } lazy)
        {
            // Nobody else sees the list, so its items are found one by one while the loop runs.
            var call = (IInvocationOperation)source;
            var recv = Snapshot(Receiver(call.Instance!, lazy.Start, hoist: true), call.Arguments.Any(a => HasEffects(a.Value)));
            en = Temp(Signature.ReturnTy(lazy.Start), block: true);
            Emit(en, Call(lazy.Start, recv, Arguments(call.TargetMethod, call.Arguments), CallKind.Direct, Ty.Of(call.Instance!.Type).Bare, call));
            (moveNext, current) = (lazy.MoveNext, lazy.Current);
        }
        else
        {
            var recv = Receiver(source, get, hoist: true);
            en = Temp(Signature.ReturnTy(get).Subst(MethodRef.Of(get).Map), block: true);
            Emit(en, new RCall(MethodRef.Of(get), KindOf(get, source), [recv], Ty.Of(source.Type).Bare, [], en.Ty));
        }
        var step = NewBlock();
        Goto(next); _cur = next;
        var more = Hold(new RCall(MethodRef.Of(moveNext), KindOf(moveNext, en.Ty.Bare), [ReceiverOf(en, moveNext, true)], en.Ty.Bare, [], Ty.Bool));
        Branch(Operand.Of(Use.Copy, more), step, exit);
        _cur = step;
        PushScope();
        var getter = current.GetMethod!;
        var gm = MethodRef.Of(getter);
        var cty = Signature.ReturnTy(getter).Subst(gm.Map);
        var item = Temp(cty);
        Emit(item, new RCall(gm, KindOf(getter, en.Ty.Bare), [ReceiverOf(en, getter)], en.Ty.Bare, [], cty));
        each(Strip(item));
        PopScope();
        Goto(next);
        _cur = exit;
    }

    private void BindLoopVariable(IForEachLoopOperation f, ILocalSymbol? local, Place item)
    {
        if (local is null)
        {
            if (f.LoopControlVariable is IDeclarationExpressionOperation { Expression: ITupleOperation t }) Deconstruct(t, item, how: f.Syntax is ForEachVariableStatementSyntax each ? Model(each).GetDeconstructionInfo(each) : null);
            else Report("BS9001", f, "foreach variable");
            return;
        }
        _vars.Remove(local);
        if (local.IsRef)
        {
            int r = DeclareLocal(local);
            Assign(LocalPlace(r), Operand.Of(_body.Locals[r].Ty.Mut ? Use.RefMut : Use.RefShare, item), true);
            return;
        }
        // The symbol of `var x` over a `T[,]` has the type of the whole array.
        var ty = f.Syntax is ForEachStatementSyntax { Type.IsVar: true } ? item.Ty : Ty.Of(local.Type);
        // foreach (view/var x): borrows; Copy types are copied.
        int i = DeclareLocal(local, Ty.ViewOf(ty));
        Assign(LocalPlace(i), ConvertPlace(item, ty, f), true);
    }

    /// <summary>Reads a borrowed place into a variable of the given type (with a numeric or base conversion if needed).</summary>
    private Operand ConvertPlace(Place p, Ty ty, IOperation at)
    {
        var o = Borrow(p);
        if (o.Ty.Bare == ty.Bare || ty.Bare.IsObject) return o;
        return Operand.Of(Use.Copy, Hold(Cast(o, o.Ty, false, ty, at)));
    }

    private Block Label(ILabelSymbol l)
    {
        if (!_labels.TryGetValue(l, out var b)) _labels[l] = b = (NewBlock(), _scopes.Count);
        return b.Block;
    }

    private void Jump(IBranchOperation b)
    {
        if (!_labels.TryGetValue(b.Target, out var t)) t = (Label(b.Target), _scopes.Count);
        CleanupTo(Math.Min(t.Depth, _scopes.Count), false);
        Goto(t.Block);
        _cur = NewBlock();
    }

    private void Provide(ILockOperation l)
    {
        if (l.Syntax is LockStatementSyntax { LockKeyword.Text: "lock" }) { Report("BS9002", l, "lock", "keep what it protects in a `Mutex<T>`: `var guard = mutex.Lock();`"); return; }
        PushScope();
        var layer = PlaceOf(l.LockedValue, hoist: true);
        var services = (l.LockedValue.Type as INamedTypeSymbol)?.AllInterfaces.Where(i => i.IsService()).ToList() ?? [];
        if (l.LockedValue.Type.IsService()) services.Add((INamedTypeSymbol)l.LockedValue.Type!);
        bool mut = !services.All(s => s.IsShareableService());
        var held = Temp(Ty.ViewOf(layer.Ty.Bare, mut), block: true);
        Assign(held, mut ? Operand.Of(Use.Mut, Strip(layer)) : Borrow(Strip(layer)), true);
        if (services.Count == 0) Report("BS2002", l.LockedValue, l.LockedValue.Type?.Name);
        Top.Provided = [];
        foreach (var s in services)
        {
            if (!s.IsShareableService()) { Top.Provided.Add((s, held.Local)); continue; }
            var shared = Temp(ServiceTy(s), block: true);
            Assign(shared, Operand.Of(Use.Copy, held with { Ty = Ty.ViewOf(held.Ty.Elem!) }), true);
            Top.Provided.Add((s, shared.Local));
            if (Ty.Of(l.LockedValue.Type).Bare.WhyNotShareable() is { } why) Report("BS6002", l.LockedValue, l.LockedValue.Type!.Name, why);
        }
        Statement(l.Body);
        PopScope();
    }

    private void Try(ITryOperation t)
    {
        PushScope(); // finally
        if (t.Finally != null) Top.Items.Add(new Deferred(t.Finally, false));
        var end = NewBlock();
        PushScope(); // catch variables live here
        var catches = new List<Catching>();
        foreach (var c in t.Catches)
        {
            var ty = Ty.Of(c.ExceptionType);
            int v = -1;
            if (c.ExceptionType.SpecialType != SpecialType.System_Object)
            {
                v = NewLocal("$err", ty, LocalKind.Temp);
                Top.Items.Add(new DropLocal(v));
            }
            bool goesOn = c.Filter != null || c.Syntax.DescendantNodes(n => n == c.Syntax || n is not CatchClauseSyntax).OfType<ThrowStatementSyntax>().Any(x => x.Expression is null);
            catches.Add(new Catching(c, NewBlock(), v, ty, Top) { GoesOn = goesOn, Which = goesOn ? NewLocal("$which", Ty.I32, LocalKind.Temp) : -1 });
        }
        PushScope();
        Top.Catches = catches;
        Statement(t.Body);
        PopScope();
        Goto(end);
        for (int k = 0; k < catches.Count; k++)
        {
            var caught = catches[k];
            var c = caught.Clause;
            _cur = caught.Block;
            PushScope();
            var error = caught.Var >= 0 ? LocalPlace(caught.Var) : null;
            if (error != null && c.ExceptionDeclarationOrExpression is IVariableDeclaratorOperation d)
            {
                _vars.Remove(d.Symbol);
                int i = DeclareLocal(d.Symbol, caught.Ty);
                Assign(LocalPlace(i), Operand.Of(Use.Move, error), true);
                error = LocalPlace(i);
            }
            _handling.Push((caught, error));
            if (c.Filter != null)
            {
                Block yes = NewBlock(), no = NewBlock();
                Decide(c.Filter, yes, no);
                _cur = no;
                // The clauses after this one are next.
                PushScope();
                Top.Catches = catches[(k + 1)..];
                Rethrow(c.Filter);
                _scopes.RemoveAt(_scopes.Count - 1);
                Terminate(new TUnreachable());
                _cur = yes;
            }
            Statement(c.Handler);
            _handling.Pop();
            PopScope();
            Goto(end);
        }
        _cur = end;
        PopScope();
        PopScope();
    }

    // ---- errors ----

    private void Fail(IThrowOperation t)
    {
        if (t.Exception is null) { Rethrow(t); return; }
        var ty = Ty.Of(Unconverted(t.Exception!).Type);
        var e = Eval(Unconverted(t.Exception!), ty);
        Raise(e, t);
    }

    private static IOperation Unconverted(IOperation o)
    {
        while (o is IConversionOperation { IsImplicit: true } c) o = c.Operand;
        return o;
    }

    /// <summary>The error of the current `catch` goes on, as the type it had when it was raised.</summary>
    private void Rethrow(IOperation at)
    {
        var (from, error) = _handling.Peek();
        for (int i = 0; i < from.Arrived.Count; i++)
        {
            var (ty, kept) = from.Arrived[i];
            Block? next = null;
            if (i < from.Arrived.Count - 1)
            {
                var mine = NewBlock();
                next = NewBlock();
                Branch(Operand.Of(Use.Copy, Hold(new RBin("==", Operand.Of(Use.Copy, LocalPlace(from.Which)), Operand.Const(i, Ty.I32), Ty.I32, false, Ty.Bool))), mine, next);
                _cur = mine;
            }
            if (kept >= 0) Raise(Take(LocalPlace(kept)), at);
            else if (from.Ty == ty) Raise(Take(error!), at);
            else if (from.Ty.Kind == TyKind.Sum && from.Ty.Cases.IndexOf(ty) is >= 0 and var c) Raise(Take(error!.Case(c, ty)), at);
            else Raise(Take(Hold(new RCast(Take(error!), true, ty))), at);
            if (next != null) { Terminate(new TUnreachable()); _cur = next; }
        }
        Terminate(new TUnreachable());
        _cur = NewBlock();
    }

    /// <summary>Takes the error to the nearest catch that accepts it, or to the function's Result.</summary>
    private void Raise(Operand error, IOperation at)
    {
        if (error.Ty.Kind == TyKind.Sum && GoesSeparately(error.Ty))
        {
            var e = Hold(new RUse(error));
            for (int i = 0; i < error.Ty.Cases.Length; i++)
            {
                Block mine = NewBlock(), next = NewBlock();
                Branch(Operand.Of(Use.Copy, Hold(new RTag(e, i))), mine, next);
                _cur = mine;
                Raise(Take(e.Case(i, error.Ty.Cases[i])), at);
                Terminate(new TUnreachable());
                _cur = next;
            }
            Terminate(new TUnreachable());
            _cur = NewBlock();
            return;
        }

        for (int i = _scopes.Count - 1; i >= 0; i--)
        {
            if (_scopes[i].Catches is not { } cs) continue;
            foreach (var c in cs)
            {
                var fits = c.Var < 0 ? Fit.Always : Fits(c.Ty, error.Ty);
                if (fits == Fit.Never) continue;
                Block? next = null;
                if (fits == Fit.Sometimes)
                {
                    // What was raised is known as a base class of what is caught here: the object says what it is.
                    if (error.Place is null || error.Use != Use.Move) error = Take(Hold(new RUse(error)));
                    Block mine = NewBlock();
                    next = NewBlock();
                    Branch(Operand.Of(Use.Copy, Hold(new RIsType(Borrow(error.Place!), c.Ty))), mine, next);
                    _cur = mine;
                }
                Land(c, error, fits);
                CleanupTo(i, true);
                Goto(c.Block);
                _cur = next ?? NewBlock();
                if (next is null) return;
            }
        }

        var ret = _body.ReturnTy;
        if (ret.Kind == TyKind.Struct && ret.Def!.IsSystem("Result", 2))
        {
            var target = ret.Args[1];
            if (Fits(target, error.Ty) != Fit.Always) { Report("BS3001", at, error.Ty, OwnerName()); }
            else
            {
                Emit(LocalPlace(0).Field("f_error", target), ErrorValue(error, target));
                Assign(LocalPlace(0).Field("f_failed", Ty.Bool), Operand.Const(true, Ty.Bool), true);
            }
        }
        else if (IsRootFunction())
        {
            // main and tests: an unhandled error ends the program with its message.
            var held = Hold(new RUse(error));
            var text = Text(held);
            Emit(null, new RNative("bs_unhandled", [text], Ty.Void));
        }
        else if (_method is null || !SymbolFacts.CannotFail(_method)) Report("BS3001", at, error.Ty, OwnerName());
        CleanupTo(0, true);
        Goto(_exit);
        _cur = NewBlock();
    }

    private void Land(Catching c, Operand error, Fit fits)
    {
        if (c.GoesOn)
        {
            int which = c.Arrived.FindIndex(a => a.Ty == error.Ty);
            if (which < 0)
            {
                which = c.Arrived.Count;
                int kept = c.Var >= 0 ? -1 : NewLocal("$err", error.Ty, LocalKind.Temp);
                if (kept >= 0) c.Home.Items.Add(new DropLocal(kept));
                c.Arrived.Add((error.Ty, kept));
            }
            Assign(LocalPlace(c.Which), Operand.Const(which, Ty.I32), true);
            if (c.Arrived[which].Kept is >= 0 and var k) Emit(LocalPlace(k), new RUse(error));
        }
        if (c.Var >= 0) Emit(LocalPlace(c.Var), fits == Fit.Sometimes ? new RCast(error, true, c.Ty) : ErrorValue(error, c.Ty));
    }

    /// <summary>The cases of the error do not all go to the same place in the same form.</summary>
    private bool GoesSeparately(Ty error)
    {
        for (int i = _scopes.Count - 1; i >= 0; i--)
            foreach (var c in _scopes[i].Catches ?? [])
            {
                if (c.Var < 0 || Accepts(c.Ty, error)) return false;
                if (error.Cases.Any(x => Fits(c.Ty, x) != Fit.Never)) return true;
            }
        var ret = _body.ReturnTy;
        return ret.Kind == TyKind.Struct && ret.Def!.IsSystem("Result", 2) && !Accepts(ret.Args[1], error) && error.Cases.All(x => Fits(ret.Args[1], x) == Fit.Always);
    }

    private enum Fit { Never, Sometimes, Always }

    /// <summary>Whether an error of a type can be given as another: the same, one of its cases, or a class derived from either.</summary>
    private static Fit Fits(Ty target, Ty error)
    {
        if (Accepts(target, error)) return Fit.Always;
        if (target.Kind == TyKind.Sum) return target.Cases.Any(c => Inherits(error, c)) ? Fit.Always : Fit.Never;
        return Inherits(error, target) ? Fit.Always : Inherits(target, error) ? Fit.Sometimes : Fit.Never;
    }

    private static bool Inherits(Ty derived, Ty from)
    {
        for (var t = derived.BaseClass; t != null; t = t.BaseClass) if (t == from) return true;
        return false;
    }

    private static bool Accepts(Ty target, Ty error) => target == error || target.Kind == TyKind.Sum && target.Cases.Contains(error)
        || target.Kind == TyKind.Sum && error.Kind == TyKind.Sum && error.Cases.All(c => target.Cases.Contains(c));

    private Rvalue ErrorValue(Operand error, Ty target)
    {
        if (target == error.Ty) return new RUse(error);
        if (target.Kind != TyKind.Sum || error.Ty.Kind == TyKind.Sum) return new RCast(error, false, target);
        int c = target.Cases.IndexOf(error.Ty);
        if (c >= 0) return new RSum(c, error, target);
        var up = target.Cases.First(x => Inherits(error.Ty, x));
        return new RSum(target.Cases.IndexOf(up), Take(Hold(new RCast(error, false, up))), target);
    }

    private bool IsRootFunction() => _parent is null && (_method.Name is "<Main>$" or "Main" && _method.IsStatic || _method.HasAttribute("testAttribute"));
}

internal static class Signature2
{
    /// <summary>Member of the type, its base classes or its interfaces.</summary>
    private static T? Find<T>(ITypeSymbol? type, string name, Func<T, bool> ok) where T : class, ISymbol
    {
        for (var t = type; t != null; t = t.BaseType) if (t.GetMembers(name).OfType<T>().FirstOrDefault(ok) is { } m) return m;
        return type?.AllInterfaces.SelectMany(i => i.GetMembers(name).OfType<T>()).FirstOrDefault(ok);
    }

    /// <summary>MoveNext and Current of a `Seq`.</summary>
    public static (IMethodSymbol, IPropertySymbol)? OwnSteps(IOperation source)
    {
        var type = source.Type is INamedTypeSymbol n && n.IsSystem("View", 1) ? n.TypeArguments[0] : source.Type;
        if (type is not INamedTypeSymbol { Name: "Seq", Arity: 1 } s || s.ContainingNamespace?.ToDisplayString() != "System.Collections.Generic") return null;
        return (Find<IMethodSymbol>(type, "MoveNext", m => m.Parameters.IsEmpty)!, Find<IPropertySymbol>(type, "Current", _ => true)!);
    }

    /// <summary>For a call to a library method marked `[Lazily("Name")]`, the method of that name with the same parameters, and the steps of the walk it returns.</summary>
    public static (IMethodSymbol Start, IMethodSymbol MoveNext, IPropertySymbol Current)? Lazily(IOperation source)
    {
        if (source is not IInvocationOperation { Instance: not null, TargetMethod: { } m } || m.OriginalDefinition.GetAttributes().FirstOrDefault(a => a.AttributeClass?.Name == "LazilyAttribute") is not { } mark) return null;
        var start = m.ContainingType.GetMembers((string)mark.ConstructorArguments[0].Value!).OfType<IMethodSymbol>().First(x => x.Parameters.Select(p => p.Type).SequenceEqual(m.Parameters.Select(p => p.Type), SymbolEqualityComparer.Default));
        return (start, Find<IMethodSymbol>(start.ReturnType, "MoveNext", _ => true)!, Find<IPropertySymbol>(start.ReturnType, "Current", _ => true)!);
    }

    /// <summary>GetEnumerator, MoveNext and Current of a pattern-based foreach.</summary>
    public static (IMethodSymbol, IMethodSymbol, IPropertySymbol)? ForEach(IOperation source)
    {
        var type = source.Type is INamedTypeSymbol n && n.IsSystem("View", 1) ? n.TypeArguments[0] : source.Type;
        // What a type parameter can do is written in its constraints.
        if (type is ITypeParameterSymbol p) type = p.ConstraintTypes.FirstOrDefault(c => Find<IMethodSymbol>(c, "GetEnumerator", m => m.Parameters.IsEmpty) != null);
        var get = Find<IMethodSymbol>(type, "GetEnumerator", m => m.Parameters.IsEmpty);
        if (get is null) return null;
        var move = Find<IMethodSymbol>(get.ReturnType, "MoveNext", m => m.Parameters.IsEmpty);
        var cur = Find<IPropertySymbol>(get.ReturnType, "Current", _ => true);
        return move is null || cur is null ? null : (get, move, cur);
    }
}
