using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using UnaryOperatorKind = Microsoft.CodeAnalysis.Operations.UnaryOperatorKind;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

namespace BSharp;

public enum Want { Own, Borrow }

/// <summary>Translates Roslyn's operation tree to MIR, one method at a time.</summary>
public sealed partial class Lowering
{
    private readonly MirBody _body;
    private readonly IMethodSymbol _method;
    private readonly List<Diag> _diags;
    private readonly Lowering? _parent;
    private readonly ClosureMode _mode;
    private bool _owned => _mode == ClosureMode.Owned; // `move`: takes its captures
    private Block _cur;
    private Block _exit = null!;
    private readonly Dictionary<ISymbol, int> _vars = new(SymbolEqualityComparer.Default);
    private readonly Dictionary<ISymbol, int> _owners = new(SymbolEqualityComparer.Default);
    private readonly Dictionary<ISymbol, int> _captures = new(SymbolEqualityComparer.Default);
    private readonly Dictionary<ISymbol, (Block Block, int Depth)> _labels = new(SymbolEqualityComparer.Default);
    private readonly List<Scope> _scopes = [];
    private readonly Stack<Place> _implicitReceivers = new();
    private readonly Stack<Place> _conditionalInstances = new();
    private IOperation? _root;
    private SyntaxNode? _at;
    private int _this = -1;
    /// <summary>The handlers around the current statement, with the place of their error.</summary>
    private readonly Stack<(Catching Catch, Place? Error)> _handling = new();

    private sealed class Scope
    {
        public bool Temp;
        public readonly List<Cleanup> Items = [];
        public ITryOperation? Try;
        public List<Catching>? Catches;
        public List<(INamedTypeSymbol Service, int Local)>? Provided;
        /// <summary>`scope { }`: local with the runtime handle.</summary>
        public int TaskScope = -1;
    }

    /// <summary>One `catch`: where it starts, the local that gets the error (-1 for a plain `catch`) and what may land there.</summary>
    private sealed record Catching(ICatchClauseOperation Clause, Block Block, int Var, Ty Ty, Scope Home)
    {
        /// <summary>The error may go on from here, through `throw;` or a `when` that says no.</summary>
        public bool GoesOn;
        /// <summary>Which of `Arrived` came, for a clause whose error may go on.</summary>
        public int Which = -1;
        /// <summary>The types that were raised here, and the local that keeps each one when the clause has no variable.</summary>
        public readonly List<(Ty Ty, int Kept)> Arrived = [];
    }

    private abstract record Cleanup;
    private sealed record DropLocal(int Local) : Cleanup;
    private sealed record Deferred(IOperation Body, bool OnlyOnError) : Cleanup;
    private sealed record DisposeLocal(int Local, IMethodSymbol Method) : Cleanup;

    private Lowering(IMethodSymbol method, string name, List<Diag> diags, Lowering? parent, ClosureMode mode)
    {
        _method = method;
        _diags = diags;
        _parent = parent;
        _mode = mode;
        _body = new MirBody { Method = method, Name = name };
        _cur = NewBlock();
    }

    // ---- entry ----

    public static MirBody? Lower(IMethodSymbol method, List<Diag> diags)
    {
        var l = new Lowering(method, method.ToDisplayString(), diags, null, ClosureMode.Borrowed);
        l._body.Needs = Signature.Needs(method);
        l.AddSignature();
        if (!l.LowerRoot()) return null;
        return l._body;
    }

    private void AddSignature()
    {
        NewReturn(Signature.ReturnTy(_method));
        if (Signature.ThisTy(_method) is { } t)
            if (Signature.Extended(_method) is { } x) _vars[x] = NewLocal(x.Name, t, LocalKind.Param, x);
            else _this = NewLocal("this", t, LocalKind.Param);
        foreach (var p in _method.Parameters) _vars[p] = NewLocal(p.Name, Signature.ParamTy(p), LocalKind.Param, p);
        _body.ParamCount = _body.Locals.Count - 1;
        // The services come after the parameters, in the order in which callers pass them.
        foreach (var n in _body.Needs) _vars[n.Def!] = NewLocal("$svc_" + n.Def!.Name, ServiceTy(n.Def!), LocalKind.Param, n.Def);
    }

    private void NewReturn(Ty ty)
    {
        if (_method.IsIterator()) _body.Sequence = ty;
        NewLocal("$ret", _body.Sequence?.Args[0] ?? ty, LocalKind.Return);
    }

    private bool LowerRoot()
    {
        _exit = NewBlock();
        PushScope();
        for (int i = 1; i <= _body.ParamCount; i++)
            if (!_body.Locals[i].Ty.IsBorrow && _body.Locals[i].Ty.NeedsDrop) Top.Items.Add(new DropLocal(i));

        var syntax = SymbolFacts.Syntax(_method);
        _at = syntax;
        if (_body.IsIterator) Suspend(first: true);
        if (_method.MethodKind == MethodKind.Constructor && !_method.IsStatic) LowerConstructor(syntax);
        else if (_method.AssociatedSymbol is IPropertySymbol auto && syntax is not (AccessorDeclarationSyntax { Body: not null } or AccessorDeclarationSyntax { ExpressionBody: not null } or ArrowExpressionClauseSyntax) && Signature.Kept(auto) is { } kept) Accessor(kept, Ty.Of(auto.Type));
        else
        {
            IOperation? op = syntax switch
            {
                null => null,
                CompilationUnitSyntax u => Model(u).GetOperation(u),
                _ => Model(syntax).GetOperation(syntax),
            };
            if (op is null && syntax is PropertyDeclarationSyntax or IndexerDeclarationSyntax) op = null;
            if (op is ILocalFunctionOperation f) op = f.Body;
            if (op is null) { PopScope(); return false; }
            _root = op;
            ScanLocals(op);
            LowerBody(op);
        }

        PopScope();
        Goto(_exit);
        _cur = _exit;
        Terminate(new TReturn());
        if (_method.MethodKind == MethodKind.Constructor && !_method.IsStatic && !(syntax is ConstructorDeclarationSyntax { Initializer: { } first } && first.IsKind(SyntaxKind.ThisConstructorInitializer))) SetsMembers();
        if (_method.ContainingAssembly?.Name != "bsharp.core") LeavesNothingEmpty();
        return true;
    }

    /// <summary>The body of `get;` or `set;`. Code that knows the object reads the field itself; this is for calls through an interface or a base class.</summary>
    private void Accessor(IFieldSymbol kept, Ty ty)
    {
        var place = kept.IsStatic ? new Place(-1, [], ty, kept) : Strip(LocalPlace(1)).Field(Ty.FieldName(kept), ty);
        if (_method.MethodKind == MethodKind.PropertyGet) Assign(LocalPlace(0), Borrow(place), true);
        else Assign(place, Take(LocalPlace(_body.ParamCount)), false);
    }

    private void Suspend(bool first)
    {
        // Whoever walks the sequence is not inside the scopes that are open here.
        int[] open = [.. _scopes.Where(s => s.TaskScope >= 0).Select(s => s.TaskScope)];
        foreach (int s in open.Reverse()) ScopeCall("Leave", s);
        Block resume = NewBlock(), abandon = NewBlock();
        Terminate(new TYield(resume, abandon, first));
        _cur = abandon;
        // Nobody wants the rest: the tasks are asked to stop, and waited for.
        foreach (int s in open) { ScopeCall("Return", s); ScopeCall("Cancel", s); }
        CleanupTo(0, false);
        Goto(_exit);
        _cur = resume;
        foreach (int s in open) ScopeCall("Return", s);
    }

    private void LowerBody(IOperation op)
    {
        switch (op)
        {
            case IMethodBodyOperation m: LowerBody((IOperation?)m.BlockBody ?? m.ExpressionBody!); break;
            case IConstructorBodyOperation c when (c.BlockBody ?? c.ExpressionBody) is { } b: LowerBody(b); break;
            case IConstructorBodyOperation: break;
            default: Statement(op); break;
        }
    }

    private static SemanticModel Model(SyntaxNode node, IAssemblySymbol? assembly = null) => Models.For(node.SyntaxTree);

    private void LowerConstructor(SyntaxNode? syntax)
    {
        var type = _method.ContainingType;
        var self = Strip(LocalPlace(_this));
        IOperation? op = syntax is ConstructorDeclarationSyntax ? Model(syntax).GetOperation(syntax) : null;
        bool delegates = syntax is ConstructorDeclarationSyntax { Initializer: { } init } && init.IsKind(SyntaxKind.ThisConstructorInitializer);

        if (!delegates)
        {
            foreach (var m in type.OriginalDefinition.GetMembers())
            {
                if (m.IsStatic) continue;
                var field = m as IFieldSymbol;
                EqualsValueClauseSyntax? value = null;
                if (field != null && SymbolFacts.Syntax(field) is VariableDeclaratorSyntax v) value = v.Initializer;
                else if (m is IPropertySymbol p && SymbolFacts.Syntax(p) is PropertyDeclarationSyntax { Initializer: { } pi }) { value = pi; field = Signature.Kept(p); }
                if (value is null || field is null || Model(value).GetOperation(value) is not ISymbolInitializerOperation iv) continue;
                WithTemps(value, () =>
                {
                    ScanLocals(iv.Value);
                    var fty = Ty.Of(field.Type);
                    Assign(self.Field(Ty.FieldName(field), fty), Eval(iv.Value, fty), init: true);
                });
            }
        }

        if (syntax is TypeDeclarationSyntax { ParameterList: not null })
        {
            // Primary constructor: each parameter is an owner and becomes a field or property.
            var captured = Ty.CapturedPrimaryParameters(type.OriginalDefinition).Select(p => p.Ordinal).ToHashSet();
            foreach (var p in _method.Parameters)
            {
                string? target = null;
                if (type.IsRecord && type.OriginalDefinition.GetMembers(p.Name).OfType<IPropertySymbol>().FirstOrDefault() is { } prop && Signature.BackingField(prop) is { } bf) target = Ty.FieldName(bf);
                else if (captured.Contains(p.Ordinal)) target = Ty.CaptureName(p);
                if (target is null) continue;
                var src = LocalPlace(_vars[p]);
                Assign(self.Field(target, Ty.Of(p.Type)), Operand.Of(src.Ty.IsCopy ? Use.Copy : Use.Move, src), init: true);
            }
        }

        if (op is IConstructorBodyOperation c)
        {
            _root = op;
            ScanLocals(op);
            if (c.Initializer is IExpressionStatementOperation { Operation: IInvocationOperation call } && !IsTrivialBase(call.TargetMethod)) WithTemps(call.Syntax, () => Discard(call));
            LowerBody(c);
        }
        else if (type.TypeKind == TypeKind.Class && type.BaseType is { SpecialType: not SpecialType.System_Object } b)
        {
            if (syntax is TypeDeclarationSyntax { BaseList: { } bases } && bases.Types.OfType<PrimaryConstructorBaseTypeSyntax>().FirstOrDefault() is { } pb
                && Model(pb).GetOperation(pb) is IInvocationOperation call) WithTemps(pb, () => Discard(call));
            else if (b.InstanceConstructors.FirstOrDefault(x => x.Parameters.IsEmpty) is { } bc && !IsTrivialBase(bc))
                Emit(null, new RCall(MethodRef.Of(bc), CallKind.Direct, [Operand.Of(Use.Mut, LocalPlace(_this))], null, ServicesOf(bc, op ?? _root!), Ty.Void));
        }
    }

    private static bool IsTrivialBase(IMethodSymbol m) => m.ContainingType.SpecialType is SpecialType.System_Object or SpecialType.System_ValueType;

    // ---- blocks, locals and scopes ----

    private Block NewBlock() { var b = new Block(_body.Blocks.Count); _body.Blocks.Add(b); return b; }

    private int NewLocal(string name, Ty ty, LocalKind kind, ISymbol? symbol = null)
    {
        _body.Locals.Add(new Local(_body.Locals.Count, name, ty, kind) { At = _at, Symbol = symbol });
        return _body.Locals.Count - 1;
    }

    private Place LocalPlace(int i) => new(i, [], _body.Locals[i].Ty);

    private void Emit(Place? to, Rvalue v, bool init = true) => _cur.Stmts.Add(new SAssign(to, v, init) { At = _at });
    private void Assign(Place to, Operand v, bool init) => Emit(to, new RUse(v), init);
    private void Terminate(Term t) { if (_cur.Term is null) { t.At = _at; _cur.Term = t; } }
    private void Goto(Block b) => Terminate(new TGoto(b));
    private void Branch(Operand c, Block t, Block f) => Terminate(new TBranch(c, t, f));
    private void Unreachable() { Terminate(new TUnreachable()); _cur = NewBlock(); }

    private Scope Top => _scopes[^1];
    private void PushScope(bool temp = false) => _scopes.Add(new Scope { Temp = temp });
    private void PopScope()
    {
        var s = Top;
        RunCleanup(s, false);
        _scopes.RemoveAt(_scopes.Count - 1);
    }

    private void RunCleanup(Scope s, bool error)
    {
        // Leaving with an error cancels the tasks before waiting for them.
        if (error && s.TaskScope >= 0) ScopeCall("Cancel", s.TaskScope);
        for (int i = s.Items.Count - 1; i >= 0; i--)
        {
            switch (s.Items[i])
            {
                case DropLocal d:
                    if (_body.Locals[d.Local].Ty.NeedsDrop) _cur.Stmts.Add(new SDrop(LocalPlace(d.Local)) { At = _at });
                    _cur.Stmts.Add(new SDead(d.Local) { At = _at });
                    break;
                case Deferred d when error || !d.OnlyOnError:
                    // The deferred body runs with the scopes outside this point.
                    var saved = _scopes.ToList();
                    int at = _scopes.IndexOf(s);
                    _scopes.RemoveRange(at + 1, _scopes.Count - at - 1);
                    var items = s.Items.ToList();
                    s.Items.RemoveRange(i, s.Items.Count - i);
                    PushScope();
                    foreach (var o in d.Body is IBlockOperation b ? b.Operations : [d.Body]) Statement(o);
                    PopScope();
                    s.Items.Clear(); s.Items.AddRange(items);
                    _scopes.Clear(); _scopes.AddRange(saved);
                    break;
                case DisposeLocal d:
                    var m = MethodRef.Of(d.Method);
                    var self = Strip(LocalPlace(d.Local));
                    Emit(null, new RCall(m, KindOf(d.Method, self.Ty.Bare), [ReceiverOf(self, d.Method, true)], self.Ty.Bare, [], Ty.Void));
                    break;
            }
        }
    }

    private void CleanupTo(int depth, bool error)
    {
        for (int i = _scopes.Count - 1; i >= depth; i--) RunCleanup(_scopes[i], error);
    }

    private void WithTemps(SyntaxNode at, Action a)
    {
        var saved = _at; _at = at;
        PushScope(temp: true);
        a();
        PopScope();
        _at = saved;
    }

    private Place Temp(Ty ty, bool block = false)
    {
        int i = NewLocal("$t" + _body.Locals.Count, ty, LocalKind.Temp);
        if (!ty.IsBorrow || ty.NeedsDrop)
        {
            var s = block ? _scopes.FindLast(x => !x.Temp)! : Top;
            s.Items.Add(new DropLocal(i));
        }
        return LocalPlace(i);
    }

    private Place Hold(Rvalue v, bool block = false) { var t = Temp(v.Ty, block); Emit(t, v); return t; }

    private Location Loc(IOperation? op) => op?.Syntax.Where() ?? _method.Locations[0];
    private void Report(string id, IOperation op, params object?[] args) => _diags.Add(Diag.Create(id, Loc(op), args));

    /// <summary>Removes references: the place it points to.</summary>
    private static Place Strip(Place p) { while (p.Ty.Kind == TyKind.Ref) p = p.Deref(); return p; }

    // ---- variables ----

    internal enum Cat { Neutral, Own, Place }

    /// <summary>Decides whether each variable is an owner or a borrow by looking at all its assignments.</summary>
    private readonly Dictionary<ISymbol, Cat> _cats = new(SymbolEqualityComparer.Default);
    private readonly HashSet<ISymbol> _explicitOwner = new(SymbolEqualityComparer.Default);

    private void ScanLocals(IOperation root)
    {
        void Note(ILocalSymbol l, IOperation? v)
        {
            var c = v is null ? Cat.Neutral : Category(v);
            if (!_cats.TryGetValue(l, out var old) || old == Cat.Neutral) _cats[l] = c;
        }
        foreach (var op in root.DescendantsAndSelf())
        {
            switch (op)
            {
                case IVariableDeclaratorOperation d: Note(d.Symbol, d.GetVariableInitializer()?.Value); break;
                case ISimpleAssignmentOperation { Target: ILocalReferenceOperation l } a: Note(l.Local, a.Value); break;
            }
        }
    }

    internal static Cat Category(IOperation op)
    {
        if (op.ConstantValue.HasValue) return Cat.Neutral;
        if (IsMoved(op)) return Cat.Own;
        switch (op)
        {
            case ILocalReferenceOperation or IParameterReferenceOperation or IFieldReferenceOperation or IArrayElementReferenceOperation or IInstanceReferenceOperation or IConditionalAccessInstanceOperation: return Cat.Place;
            case IPropertyReferenceOperation p: return p.Property is { GetMethod: { } g } && Getters.GivesOwned(g) ? Cat.Own : Cat.Place;
            case IInvocationOperation i when i.TargetMethod.ReturnsByRef || i.TargetMethod.ReturnsByRefReadonly: return Cat.Place;
            case IUnaryOperation { OperatorKind: UnaryOperatorKind.None }: return Cat.Place;
            case IParenthesizedOperation p: return Category(p.Operand);
            case IDefaultValueOperation: return Cat.Neutral;
            case IDelegateCreationOperation or IUtf8StringOperation: return Cat.Place;
            case IConversionOperation c:
                if (c.OperatorMethod?.ContainingType.IsSystem("View", 1) == true) return Cat.Place;
                if (Unrefines(c)) return Category(c.Operand);
                if (Ty.Of(c.Type).Kind == TyKind.View) return Cat.Place;
                if (c.OperatorMethod != null || c.GetConversion().IsUnion) return Cat.Own;
                return c.Conversion.IsIdentity || c.Conversion.IsReference && !(c.Operand.Type is IArrayTypeSymbol && c.Type is { TypeKind: TypeKind.Interface }) ? Category(c.Operand) : Cat.Own;
            case IConditionalOperation { WhenFalse: { } f } c: return Join(Category(c.WhenTrue), Category(f));
            case ICoalesceOperation c: return Join(Category(c.Value), Category(c.WhenNull));
            case IConditionalAccessOperation c: return Category(c.WhenNotNull);
            case ISwitchExpressionOperation s: return s.Arms.Select(a => a.Value is IConversionOperation { Operand: IThrowOperation } or IThrowOperation ? Cat.Neutral : Category(a.Value)).Aggregate(Cat.Neutral, Join);
            default: return Cat.Own;
        }
        static Cat Join(Cat a, Cat b) => a == Cat.Place || b == Cat.Place ? Cat.Place : a == Cat.Own || b == Cat.Own ? Cat.Own : Cat.Neutral;
    }

    private int DeclareLocal(ILocalSymbol l, Ty? ty = null)
    {
        if (_vars.TryGetValue(l, out int old) && _body.Locals[old].Symbol != null && ty is null) return old;
        if (ty is null)
        {
            ty = Ty.Of(l.Type);
            if (l.IsRef) ty = Ty.RefTo(ty, l.RefKind != RefKind.RefReadOnly);
            else if (_cats.GetValueOrDefault(l) == Cat.Place && !ty.IsCopy) ty = Ty.ViewOf(ty);
        }
        int i = NewLocal(l.Name, ty, LocalKind.Var, l);
        _vars[l] = i;
        (_scopes.FindLast(s => !s.Temp) ?? Top).Items.Add(new DropLocal(i));
        return i;
    }

    /// <summary>Place of a variable, capturing it if it belongs to an outer function.</summary>
    private Place Variable(ISymbol s)
    {
        if (_vars.TryGetValue(s, out int i)) return LocalPlace(i);
        if (_captures.TryGetValue(s, out int c)) return CapturePlace(c);
        if (s is ILocalSymbol l && (_parent is null || !_parent.Knows(s))) return LocalPlace(DeclareLocal(l));
        if (s is IParameterSymbol p && _this >= 0 && !SymbolEqualityComparer.Default.Equals(p.ContainingSymbol, _method) && p.ContainingSymbol is IMethodSymbol { MethodKind: MethodKind.Constructor })
            return Strip(LocalPlace(_this)).Field(Ty.CaptureName(p), Ty.Of(p.Type));
        if (_parent != null) return Capture(s);
        return LocalPlace(NewLocal(s.Name, Ty.Error, LocalKind.Var));
    }

    private bool Knows(ISymbol s) => _vars.ContainsKey(s) || _captures.ContainsKey(s) || (_parent?.Knows(s) ?? false);

    private Place This()
    {
        if (_this >= 0) return LocalPlace(_this);
        if (_parent != null)
        {
            var key = _method.ContainingType;
            return _captures.TryGetValue(key, out int c) ? CapturePlace(c) : Capture(key);
        }
        return LocalPlace(0);
    }

    private Place CapturePlace(int i) => new Place(1, [], _body.Locals[1].Ty).With(new Proj(ProjKind.Capture, "c" + i, i, _body.Captures[i].Ty));

    private Place OuterPlace(ISymbol s) => s is INamedTypeSymbol { TypeKind: not TypeKind.Interface } ? _parent!.This() : s is INamedTypeSymbol svc ? _parent!.ServicePlace(svc)!  : _parent!.Variable(s);

    private Place Capture(ISymbol s)
    {
        var outer = OuterPlace(s);
        Ty ty;
        bool mutated = _mutated.Contains(s);
        if (outer.Ty.Kind == TyKind.View && _assigned.Contains(s)) ty = Ty.RefTo(outer.Ty, true);
        else if (outer.Ty.IsBorrow) ty = outer.Ty is { Kind: TyKind.View, Mut: true } && !mutated && s is not INamedTypeSymbol ? Ty.ViewOf(outer.Ty.Elem!) : outer.Ty;
        else if (_owned || _movedOut.Contains(s)) ty = outer.Ty;
        else if (outer.Ty.IsCopy && !mutated) ty = outer.Ty;
        else ty = Ty.RefTo(outer.Ty, mutated);
        _body.Captures.Add((s, ty));
        _captures[s] = _body.Captures.Count - 1;
        return CapturePlace(_body.Captures.Count - 1);
    }

    private readonly HashSet<ISymbol> _movedOut = new(SymbolEqualityComparer.Default);
    private HashSet<ISymbol> _mutated = new(SymbolEqualityComparer.Default);
    /// <summary>Variables from outside that get another value here.</summary>
    private readonly HashSet<ISymbol> _assigned = new(SymbolEqualityComparer.Default);

    // ---- services ----

    private Place? ServicePlace(INamedTypeSymbol service)
    {
        for (int i = _scopes.Count - 1; i >= 0; i--)
            if (_scopes[i].Provided is { } ps)
                for (int j = ps.Count - 1; j >= 0; j--)
                    if (SymbolEqualityComparer.Default.Equals(ps[j].Service, service)) return LocalPlace(ps[j].Local);
        if (_vars.TryGetValue(service, out int l)) return LocalPlace(l);
        if (_captures.TryGetValue(service, out int c)) return CapturePlace(c);
        if (_parent != null) return _parent.ServicePlace(service) is null ? null : Capture(service);
        return null;
    }

    public static Ty ServiceTy(ITypeSymbol service) => Ty.ViewOf(Ty.Of(service), !service.IsShareableService());

    private Operand ServiceOperand(ITypeSymbol service, IOperation at, string user)
    {
        if (ServicePlace((INamedTypeSymbol)service) is { } p)
            return service.IsShareableService() ? Borrow(p) : Operand.Of(Use.Mut, p);
        // An override that names a service the base does not is reported where it is declared.
        if (_method?.OverriddenMethod is null || !Signature.ClauseTypes(_method, "needs").Contains(Ty.Of(service))) Report("BS2001", at, user, service.Name, OwnerName());
        return Operand.Const(null, Ty.Of(service));
    }

    private string OwnerName() => _parent?.OwnerName() ?? (_method.Name == "<Main>$" ? "the program" : _method.MethodKind == MethodKind.Constructor ? _method.ContainingType.Name : _method.Name);
}

/// <summary>Passing conventions derived from the signature.</summary>
public static class Signature
{
    public static Ty ParamTy(IParameterSymbol p)
    {
        var t = Ty.Of(p.Type);
        return p.RefKind switch
        {
            RefKind.Ref or RefKind.Out => Ty.RefTo(t, true),
            RefKind.None => p.IsMoveParam() || IsState(p) ? t : Ty.ViewOf(t),
            _ => Ty.RefTo(t, false),
        };
    }

    // Primary constructor parameters and the `value` of a setter transfer ownership.
    private static bool IsState(IParameterSymbol p) => p.ContainingSymbol switch
    {
        IMethodSymbol { MethodKind: MethodKind.PropertySet } m => SymbolEqualityComparer.Default.Equals(m.Parameters[^1], p),
        IMethodSymbol { MethodKind: MethodKind.Constructor } m => SymbolFacts.Syntax(m) is TypeDeclarationSyntax,
        _ => false,
    };

    public static Ty ReturnTy(IMethodSymbol m)
    {
        var t = Ty.Of(m.ReturnType);
        if (m.ReturnsByRef) return Ty.RefTo(t, true);
        if (m.ReturnsByRefReadonly) return Ty.RefTo(t, false);
        return m.MethodKind == MethodKind.PropertyGet && !Getters.GivesOwned(m) ? Ty.ViewOf(t) : t;
    }

    public static bool Modifier(IMethodSymbol m, string text)
    {
        var s = SymbolFacts.Syntax(m);
        if (s is AccessorDeclarationSyntax a && a.Modifiers.Any(x => x.Text == text)) return true;
        return (s as MemberDeclarationSyntax ?? s?.FirstAncestorOrSelf<BasePropertyDeclarationSyntax>())?.Modifiers.Any(x => x.Text == text) ?? false;
    }

    public static bool IsMut(IMethodSymbol m) => m.ContainingType is not { IsExtension: true } && (m.MethodKind is MethodKind.Constructor or MethodKind.PropertySet or MethodKind.Destructor || Modifier(m, "mut") || m.ContainingType.IsService() && !m.ContainingType.IsShareableService());

    /// <summary>`x` of the block `extension(int x) { … }` where the member is written. It takes the place of `this`.</summary>
    public static IParameterSymbol? Extended(IMethodSymbol m) => m.IsStatic ? null : m.ContainingType?.ExtensionParameter;

    /// <summary>Receiver type, or null for static methods.</summary>
    public static Ty? ThisTy(IMethodSymbol m)
    {
        if (m.IsStatic || m.MethodKind is MethodKind.LocalFunction or MethodKind.AnonymousFunction) return null;
        if (Extended(m.OriginalDefinition) is { } extended) return ParamTy(extended);
        var t = m.ContainingType is { } c ? Self(c.OriginalDefinition) : Ty.Error;
        if (Modifier(m, "move")) return t;
        bool mut = IsMut(m);
        return t.Kind is TyKind.Class or TyKind.Interface or TyKind.String or TyKind.Delegate ? Ty.ViewOf(t, mut) : Ty.RefTo(t, mut);
    }

    private static Ty Self(INamedTypeSymbol def) => Ty.Of(def);

    public static ImmutableArray<Ty> Needs(IMethodSymbol m)
    {
        for (; m.OverriddenMethod != null; m = m.OverriddenMethod) { }
        // The constructor of a class that writes none only calls the one of its base, with what that one needs.
        while (m is { MethodKind: MethodKind.Constructor, IsImplicitlyDeclared: true, Parameters.IsEmpty: true, ContainingType: { TypeKind: TypeKind.Class, BaseType: { } up } }
            && up.InstanceConstructors.FirstOrDefault(c => c.Parameters.IsEmpty) is { } inherited) m = inherited.OriginalDefinition;
        return ClauseTypes(m, "needs").OrderBy(t => t.ToString(), StringComparer.Ordinal).ToImmutableArray();
    }

    public static IEnumerable<Ty> ClauseTypes(IMethodSymbol m, string keyword)
    {
        var clauses = SymbolFacts.Syntax(m) switch { MethodDeclarationSyntax d => d.ConstraintClauses, LocalFunctionStatementSyntax l => l.ConstraintClauses, TypeDeclarationSyntax t => t.ConstraintClauses, _ => default };
        foreach (var c in clauses)
            if (c.WhereKeyword.Text == keyword)
                foreach (var t in c.Constraints.OfType<TypeConstraintSyntax>())
                    if (Models.For(t.SyntaxTree).GetTypeInfo(t.Type).Type is { } ty) yield return Ty.Of(ty);
        if (SymbolFacts.Syntax(m) is ConstructorDeclarationSyntax or OperatorDeclarationSyntax or ConversionOperatorDeclarationSyntax)
            foreach (var a in ((MemberDeclarationSyntax)SymbolFacts.Syntax(m)!).AttributeLists.SelectMany(l => l.Attributes))
                if (a.Name is IdentifierNameSyntax { Identifier.ValueText: var name } && name == keyword + "Attribute")
                    foreach (var x in a.ArgumentList!.Arguments)
                        if (x.Expression is TypeOfExpressionSyntax of && Models.For(of.SyntaxTree).GetTypeInfo(of.Type).Type is { } ty) yield return Ty.Of(ty);
    }

    public static IFieldSymbol? BackingField(IPropertySymbol p)
    {
        p = p.OriginalDefinition;
        if (p.IsVirtual || p.IsAbstract || p.IsOverride || p.ContainingType.TypeKind == TypeKind.Interface) return null;
        if (SymbolFacts.Syntax(p) is PropertyDeclarationSyntax d && (d.ExpressionBody != null || d.AccessorList!.Accessors.Any(a => a.Body != null || a.ExpressionBody != null))) return null;
        return Kept(p);
    }

    /// <summary>The field behind `get;` or `set;`, also of a virtual property.</summary>
    public static IFieldSymbol? Kept(IPropertySymbol p)
    {
        p = p.OriginalDefinition;
        return p.ContainingType.GetMembers().OfType<IFieldSymbol>().FirstOrDefault(f => SymbolEqualityComparer.Default.Equals(f.AssociatedSymbol, p));
    }
}

/// <summary>Semantic model for any tree of the compilations in use.</summary>
public static class Models
{
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<SyntaxTree, SemanticModel> s_models = new();
    private static readonly List<CSharpCompilation> s_compilations = [];

    private static HashSet<SyntaxTree>? s_markedModels;
    private static HashSet<CSharpCompilation>? s_markedCompilations;
    /// <summary>See <see cref="Analysis.Mark"/>.</summary>
    public static void Mark() { lock (s_compilations) { s_markedModels = [.. s_models.Keys]; s_markedCompilations = [.. s_compilations]; } }
    public static void Release()
    {
        lock (s_compilations) { s_compilations.RemoveAll(c => s_markedCompilations?.Contains(c) == false); s_derived = null; }
        foreach (var t in s_models.Keys) if (s_markedModels?.Contains(t) == false) s_models.TryRemove(t, out _);
    }

    public static void Register(CSharpCompilation c) { lock (s_compilations) if (!s_compilations.Contains(c)) { s_compilations.Add(c); s_derived = null; } }

    private static Dictionary<INamedTypeSymbol, List<INamedTypeSymbol>>? s_derived;
    /// <summary>Every type of the program and library that extends or implements `t`.</summary>
    public static IEnumerable<INamedTypeSymbol> Derived(INamedTypeSymbol t)
    {
        static IEnumerable<INamedTypeSymbol> All(INamespaceOrTypeSymbol s) => s.GetMembers().SelectMany(m => m switch { INamespaceSymbol n => All(n), INamedTypeSymbol x => All(x).Prepend(x), _ => [] });
        lock (s_compilations)
        {
            if (s_derived is null)
            {
                s_derived = new(SymbolEqualityComparer.Default);
                foreach (var x in s_compilations.SelectMany(c => All(((Compilation)c).Assembly.GlobalNamespace)))
                {
                    var bases = x.AllInterfaces.Select(i => i.OriginalDefinition).ToHashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default);
                    for (var b = x.BaseType; b != null; b = b.BaseType) bases.Add(b.OriginalDefinition);
                    foreach (var b in bases) { if (!s_derived.TryGetValue(b, out var l)) s_derived[b] = l = []; l.Add(x); }
                }
            }
            return s_derived.TryGetValue(t.OriginalDefinition, out var found) ? found : [];
        }
    }

    /// <summary>Every class that some other class extends.</summary>
    public static HashSet<INamedTypeSymbol> Extended()
    {
        static IEnumerable<INamedTypeSymbol> All(INamespaceOrTypeSymbol s) => s.GetMembers().SelectMany(m => m switch { INamespaceSymbol n => All(n), INamedTypeSymbol x => All(x).Prepend(x), _ => [] });
        List<CSharpCompilation> cs;
        lock (s_compilations) cs = [.. s_compilations];
        return cs.SelectMany(c => All(((Compilation)c).Assembly.GlobalNamespace)).Select(x => x.BaseType?.OriginalDefinition).OfType<INamedTypeSymbol>().ToHashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default);
    }

    public static SemanticModel For(SyntaxTree tree) => s_models.GetOrAdd(tree, static t =>
    {
        lock (s_compilations)
            foreach (var c in s_compilations)
                if (c.ContainsSyntaxTree(t)) return c.GetSemanticModel(t);
        throw new InvalidOperationException("tree without a compilation: " + t.FilePath);
    });
}
