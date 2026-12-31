using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace BSharp.Migrate;

/// <summary>
/// What B# writes down and C# leaves unsaid: who changes what, which errors leave a function and which services it uses.
/// The first guess comes from the C# program; the B# compiler then adds what it missed.
/// </summary>
internal sealed class Facts
{
    private readonly CSharpCompilation _c;
    private readonly IReadOnlyList<SyntaxTree> _trees;
    private static readonly SymbolEqualityComparer s_same = SymbolEqualityComparer.Default;

    /// <summary>Generic types whose arguments cannot be borrows, as the compiler has to know to take a part out of one.</summary>
    public readonly HashSet<ISymbol> OwnedType = new(s_same);
    public readonly HashSet<ISymbol> MutThis = new(s_same), MutLocal = new(s_same), ViewResult = new(s_same), OwnedProperty = new(s_same), MutGet = new(s_same);
    private readonly HashSet<(ISymbol, int)> _mutParameters = [], _moveParameters = [];
    /// <summary>Places of the source that need `move` or `.Clone()`.</summary>
    public readonly HashSet<SyntaxNode> Moved = [], Cloned = [];
    /// <summary>Places whose value is taken into a variable before the statement that uses it, and its name.</summary>
    public readonly Dictionary<SyntaxNode, string> Lifted = [];
    /// <summary>What could not be repaired, by place.</summary>
    public readonly Dictionary<SyntaxNode, (string Reason, string? Advice)> Unsolved = [];
    private readonly Dictionary<ISymbol, HashSet<INamedTypeSymbol>> _fails = new(s_same);
    private readonly Dictionary<ISymbol, SortedSet<string>> _needs = new(s_same);
    private readonly Dictionary<ISymbol, ISymbol> _family = new(s_same);
    private readonly List<(IMethodSymbol Caller, SyntaxNode At, IMethodSymbol Callee, bool Lambda)> _calls = [];
    public INamedTypeSymbol Exception { get; }
    public IReadOnlyList<SyntaxTree> Trees => _trees;

    /// <summary>One for all versions of a virtual or interface member: what one of them does, a caller must expect from every one.</summary>
    public ISymbol Family(ISymbol s)
    {
        s = s.OriginalDefinition;
        while (_family.TryGetValue(s, out var up) && !s_same.Equals(up, s)) s = up;
        return s;
    }
    private void Join(ISymbol a, ISymbol b) { a = Family(a); b = Family(b); if (!s_same.Equals(a, b)) { if (Shapes.InSource(b)) _family[a] = b; else _family[b] = a; } }

    private static readonly IReadOnlySet<INamedTypeSymbol> s_none = new HashSet<INamedTypeSymbol>(s_same);
    public IReadOnlySet<INamedTypeSymbol> Fails(IMethodSymbol m) => _fails.GetValueOrDefault(Family(m)) ?? s_none;
    public IEnumerable<string> Needs(IMethodSymbol m) => _needs.GetValueOrDefault(Family(m)) ?? [];
    public bool Mut(IParameterSymbol p) => Key(p) is { } k && _mutParameters.Contains(k);
    public bool Move(IParameterSymbol p) => Key(p) is { } k && _moveParameters.Contains(k);
    public bool SetMut(IParameterSymbol p) => Key(p) is { } k && !_moveParameters.Contains(k) && _mutParameters.Add(k);
    /// <param name="force">Also for one that was only lent to be changed: a function that keeps or gives back what it changed has to own it.</param>
    public bool SetMove(IParameterSymbol p, bool force = false) => Key(p) is { } k && (force ? _mutParameters.Remove(k) | _moveParameters.Add(k) : !_mutParameters.Contains(k) && _moveParameters.Add(k));
    private (ISymbol, int)? Key(IParameterSymbol p) => p.ContainingSymbol is IMethodSymbol m && Shapes.InSource(p) && m.MethodKind != MethodKind.AnonymousFunction
        ? (Family(m.MethodKind == MethodKind.PropertySet && m.AssociatedSymbol is not null ? m : m.ReducedFrom ?? m), p.Ordinal + (m.ReducedFrom != null ? 1 : 0)) : null;

    /// <summary>The errors that `call` leaves to whoever makes it.</summary>
    public IReadOnlySet<INamedTypeSymbol> ErrorsOf(SyntaxNode call) => _errors.GetValueOrDefault(call) ?? s_none;
    private readonly Dictionary<SyntaxNode, HashSet<INamedTypeSymbol>> _errors = [];
    /// <summary>What can reach each `catch`.</summary>
    public readonly Dictionary<CatchClauseSyntax, HashSet<INamedTypeSymbol>> Caught = [];

    private readonly Func<SyntaxNode, SemanticModel, (IEnumerable<INamedTypeSymbol> Errors, IEnumerable<string> Services)?> _library;

    public SemanticModel Model(SyntaxNode n) => _models.TryGetValue(n.SyntaxTree, out var m) ? m : _models[n.SyntaxTree] = _c.GetSemanticModel(n.SyntaxTree);
    private readonly Dictionary<SyntaxTree, SemanticModel> _models = [];

    /// <param name="library">Errors and services that B# has where C# only calls .NET.</param>
    public Facts(CSharpCompilation c, IReadOnlyList<SyntaxTree> trees, Func<SyntaxNode, SemanticModel, (IEnumerable<INamedTypeSymbol>, IEnumerable<string>)?> library)
    {
        (_c, _trees, _library) = (c, trees, library);
        Exception = ((Compilation)c).GetTypeByMetadataName("System.Exception")!;
        FindGuards();
        Families();
        Collect();
        Errors();
        Services();
        Streams();
        Changes();
    }

    // ---- sequences ----

    private readonly HashSet<(ISymbol, int)> _streams = [];
    /// <summary>Collections that have to be asked for their items before they go where they go.</summary>
    public readonly HashSet<SyntaxNode> Iterated = [];
    /// <summary>A parameter `IEnumerable&lt;T&gt;` that somebody gives a query, which can be read once. Without that it only receives collections.</summary>
    public bool IsStream(IParameterSymbol p) => Key(p) is { } k && _streams.Contains(k);
    public static bool IsSequence(ITypeSymbol? t) => t is INamedTypeSymbol { Name: "IEnumerable" or "IOrderedEnumerable", Arity: 1 };

    /// <summary>Whether what a parameter receives is borrowed from collections, in some call.</summary>
    public bool LentTo(IParameterSymbol p, Func<ExpressionSyntax, bool> lent, SyntaxNode at) =>
        _calls.Where(c => s_same.Equals(Family(c.Callee), Family(p.ContainingSymbol))).SelectMany(c => Arguments(c.At, c.Callee)).Any(x => x.Parameter.Ordinal == p.Ordinal && lent(x.Argument));

    private void Streams()
    {
        for (int before = -1; before != _streams.Count;)
        {
            before = _streams.Count;
            foreach (var (_, at, callee, _) in _calls)
                if (Shapes.InSource(callee))
                    foreach (var (arg, p) in Arguments(at, callee))
                        if (IsSequence(p.Type) && Flows(arg) && Key(p) is { } k) { _streams.Add(k); _moveParameters.Add(k); }
        }
    }
    /// <summary>Whether an expression gives a query, and not a collection.</summary>
    public bool Flows(ExpressionSyntax e) => IsSequence(Model(e).GetTypeInfo(e).Type) && !(Model(e).GetSymbolInfo(e).Symbol is IParameterSymbol q && !IsStream(q));

    /// <summary>The function a node belongs to, seen from outside its lambdas.</summary>
    public (IMethodSymbol? Method, bool Lambda) Owner(SyntaxNode n)
    {
        bool lambda = false;
        var s = Model(n).GetEnclosingSymbol(n.SpanStart);
        while (s is IMethodSymbol { MethodKind: MethodKind.AnonymousFunction }) { lambda = true; s = s.ContainingSymbol; }
        return (s as IMethodSymbol, lambda);
    }

    private IEnumerable<SyntaxNode> Nodes => _trees.SelectMany(t => t.GetRoot().DescendantNodes(n => !Guards.Contains(n))).Where(n => !Guards.Contains(n));

    // ---- null ----

    /// <summary>Tests for null of a parameter that cannot be null in B#: the statement, or the `throw` after `??`.</summary>
    public readonly HashSet<SyntaxNode> Guards = [];
    private readonly HashSet<ISymbol> _guarded = new(s_same);
    /// <summary>Places that hold null somewhere in the program, though their type does not say so.</summary>
    public readonly HashSet<ISymbol> Nullable = new(s_same);
    /// <summary>What is used as if it could not be null, which C# only finds out while it runs.</summary>
    public readonly HashSet<SyntaxNode> Present = [];
    /// <summary>What is copied and may be null: the copy is null then.</summary>
    public readonly HashSet<SyntaxNode> Perhaps = [];
    /// <summary>Fields that change through another name, so they cannot be `readonly`.</summary>
    public readonly HashSet<ISymbol> Rewritten = new(s_same);

    public bool SetNullable(ISymbol? s)
    {
        if (s is null || !Shapes.InSource(s) || s is IParameterSymbol g && _guarded.Contains(g.OriginalDefinition)) return false;
        var type = s switch { ILocalSymbol l => l.Type, IParameterSymbol p => p.Type, IFieldSymbol f => f.Type, IPropertySymbol p => p.Type, IMethodSymbol m => m.ReturnType, _ => null };
        if (type is null || type.IsValueType || type.NullableAnnotation == Microsoft.CodeAnalysis.NullableAnnotation.Annotated || IsSequence(type)) return false;
        if (s is IParameterSymbol { ContainingSymbol: IMethodSymbol { MethodKind: MethodKind.AnonymousFunction } }) return false;
        return Nullable.Add(s is IParameterSymbol or ILocalSymbol ? s.OriginalDefinition : Family(s));
    }
    /// <summary>Whether the type of this place gets a `?`. Every version of a virtual member says the same.</summary>
    public bool IsNullable(ISymbol s) => s is IParameterSymbol { ContainingSymbol: IMethodSymbol m } p
        ? Nullable.Contains(p.OriginalDefinition) || Nullable.OfType<IParameterSymbol>().Any(x => x.Ordinal == p.Ordinal && x.ContainingSymbol is IMethodSymbol o && s_same.Equals(Family(o), Family(m)))
        : Nullable.Contains(s is ILocalSymbol ? s : Family(s));

    private void FindGuards()
    {
        foreach (var n in _trees.SelectMany(t => t.GetRoot().DescendantNodes()).ToList())
            switch (n)
            {
                case IfStatementSyntax { Else: null } i when Tested(i.Condition) is { } p && Throws(i.Statement): Guards.Add(i); _guarded.Add(p); break;
                case BinaryExpressionSyntax { RawKind: (int)SyntaxKind.CoalesceExpression, Right: ThrowExpressionSyntax t } b when Always(b.Left) is { } p && IsArgumentNull(t.Expression): Guards.Add(t); _guarded.Add(p); break;
                case ExpressionStatementSyntax { Expression: InvocationExpressionSyntax { ArgumentList.Arguments: [{ Expression: var x }, ..] } c } s
                    when Model(c).GetSymbolInfo(c).Symbol is IMethodSymbol { Name: "ThrowIfNull" } m && m.ContainingType.Is("System.ArgumentNullException") && Always(x) is { } p: Guards.Add(s); _guarded.Add(p); break;
            }

        // A parameter whose type has no null in it.
        IParameterSymbol? Always(ExpressionSyntax e) => Model(e).GetSymbolInfo(Shapes.Bare(e)).Symbol is IParameterSymbol { RefKind: RefKind.None, Type: { IsReferenceType: true, NullableAnnotation: not Microsoft.CodeAnalysis.NullableAnnotation.Annotated } } p && p.ContainingSymbol is IMethodSymbol { MethodKind: not MethodKind.AnonymousFunction } ? p.OriginalDefinition : null;
        IParameterSymbol? Tested(ExpressionSyntax c) => Shapes.Bare(c) switch
        {
            BinaryExpressionSyntax { RawKind: (int)SyntaxKind.EqualsExpression } b when IsNull(b.Right) => Always(b.Left),
            BinaryExpressionSyntax { RawKind: (int)SyntaxKind.EqualsExpression } b when IsNull(b.Left) => Always(b.Right),
            IsPatternExpressionSyntax { Pattern: ConstantPatternSyntax { Expression: var k } } i when IsNull(k) => Always(i.Expression),
            _ => null,
        };
        bool IsArgumentNull(ExpressionSyntax? e) => e != null && Model(e).GetTypeInfo(e).Type.Is("System.ArgumentNullException");
        // The error itself, or a function that does nothing but give it.
        bool Throws(StatementSyntax s) => s switch
        {
            BlockSyntax { Statements: [var only] } => Throws(only),
            ThrowStatementSyntax t => IsArgumentNull(t.Expression),
            ExpressionStatementSyntax { Expression: InvocationExpressionSyntax c } => Model(c).GetSymbolInfo(c).Symbol is IMethodSymbol { IsStatic: true, ReturnsVoid: true } m && m.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() is MethodDeclarationSyntax d
                && (d.ExpressionBody?.Expression is ThrowExpressionSyntax x ? IsArgumentNull(x.Expression) : d.Body is { Statements: [ThrowStatementSyntax y] } && IsArgumentNull(y.Expression)),
            _ => false,
        };
    }
    public static bool IsNull(ExpressionSyntax e) => Shapes.Bare(e).IsKind(SyntaxKind.NullLiteralExpression);

    private void Families()
    {
        foreach (var d in Nodes.OfType<BaseTypeDeclarationSyntax>())
            if (Model(d).GetDeclaredSymbol(d) is INamedTypeSymbol t)
            {
                foreach (var m in t.GetMembers().Where(m => m is IMethodSymbol or IPropertySymbol && !m.IsImplicitlyDeclared))
                    if (((m as IMethodSymbol)?.OverriddenMethod ?? (ISymbol?)(m as IPropertySymbol)?.OverriddenProperty) is { } up) Join(m, up);
                foreach (var i in t.AllInterfaces)
                    foreach (var m in i.GetMembers())
                        if (t.FindImplementationForInterfaceMember(m) is { } own && Shapes.InSource(own)) Join(own, m);
            }
        foreach (var s in _family.Keys.Where(s => !Shapes.InSource(s)).ToList()) _outside.TryAdd(Family(s), s);
    }
    private readonly Dictionary<ISymbol, ISymbol> _outside = new(s_same);
    /// <summary>The member of .NET that this one takes the place of, when B# has it too: what it may do was settled there.</summary>
    public ISymbol? Outside(ISymbol s) => _outside.GetValueOrDefault(Family(s)) is { ContainingType: { } t } up && Library.Type(t) != null ? up : null;
    /// <summary>The errors that this function gives and that nobody can receive.</summary>
    public bool Closed(SyntaxNode n) => Owner(n) is ({ } m, false) && Outside(m) != null;

    private void Collect()
    {
        foreach (var n in Nodes)
        {
            IMethodSymbol? callee = n switch
            {
                InvocationExpressionSyntax or BaseObjectCreationExpressionSyntax or ConstructorInitializerSyntax or PrimaryConstructorBaseTypeSyntax => Model(n).GetSymbolInfo(n).Symbol as IMethodSymbol,
                SimpleNameSyntax or ElementAccessExpressionSyntax => Model(n).GetSymbolInfo(n).Symbol is IPropertySymbol p ? IsWritten(n) ? p.SetMethod : p.GetMethod : null,
                _ => null,
            };
            if (Owner(n) is not ({ } caller, var lambda)) continue;
            if (callee != null) _calls.Add((caller, n, callee, lambda));
        }
    }

    private HashSet<ISymbol>? _walked;
    /// <summary>Whether the program goes through the items of a collection of this type.</summary>
    public bool Walked(INamedTypeSymbol t)
    {
        _walked ??= Nodes.Select(n => n switch
        {
            ForEachStatementSyntax f => Model(f).GetTypeInfo(f.Expression).Type,
            InvocationExpressionSyntax i when Model(i).GetSymbolInfo(i).Symbol is IMethodSymbol { ContainingType: var on } m && (Shapes.Full(on) == "System.Linq.Enumerable" || m.Name == "Join") => m.Name == "Join" ? Model(i).GetTypeInfo(i.ArgumentList.Arguments[^1].Expression).Type : Receiver(i) is { } r ? Model(r).GetTypeInfo(r).Type : null,
            _ => null,
        }).Select(x => x is INamedTypeSymbol { ContainingType: { } outer } ? outer : x).OfType<ISymbol>().ToHashSet(s_same);
        return _walked.Contains(t);
    }

    /// <summary>Whether this function, or one that it reaches, may look at a member. A function given as a value may do anything.</summary>
    public bool MayRead(IMethodSymbol m, ISymbol member)
    {
        var seen = new HashSet<ISymbol>(s_same);
        var next = new Stack<ISymbol>([Family(m)]);
        var calls = _calls.ToLookup(c => Family(c.Caller), s_same);
        var names = Nodes.OfType<SimpleNameSyntax>().Where(n => s_same.Equals(Model(n).GetSymbolInfo(n).Symbol?.OriginalDefinition, member.OriginalDefinition)).Select(n => Owner(n).Method).OfType<IMethodSymbol>().Select(Family).ToHashSet(s_same);
        while (next.TryPop(out var f))
        {
            if (!seen.Add(f)) continue;
            if (names.Contains(f) || f is IMethodSymbol { MethodKind: MethodKind.DelegateInvoke }) return true;
            foreach (var c in calls[f]) next.Push(Family(c.Callee));
        }
        return false;
    }

    public static bool IsWritten(SyntaxNode n)
    {
        var e = n.Parent is MemberAccessExpressionSyntax m && m.Name == n ? m : n;
        return e.Parent is AssignmentExpressionSyntax a && a.Left == e;
    }

    // ---- errors ----

    private void Errors()
    {
        var throws = Nodes.Where(n => n is ThrowStatementSyntax or ThrowExpressionSyntax).ToList();
        bool more = true;
        while (more)
        {
            more = false;
            foreach (var (caller, at, callee, lambda) in _calls)
            {
                var set = new HashSet<INamedTypeSymbol>(Fails(callee), s_same);
                if (!Shapes.InSource(callee) && _library(at, Model(at)) is { } l) set.UnionWith(l.Errors);
                if (set.Count > 0) { _errors[at] = set; if (!lambda) Raise(at, set, caller); }
            }
            foreach (var t in throws)
                if (Owner(t) is ({ } owner, false)) Raise(t, Thrown(t), owner);
        }

        void Raise(SyntaxNode at, IEnumerable<INamedTypeSymbol> set, IMethodSymbol owner)
        {
            var left = Escaping(at, set, ref more);
            if (left.Count == 0) return;
            if (Outside(owner) != null) return;
            var key = Family(owner);
            if (!_fails.TryGetValue(key, out var all)) _fails[key] = all = new(s_same);
            if (Many.TryGetValue(key, out var ways)) { foreach (var x in left) if (ways.Add(x.Name)) more = true; if (all.Contains(Exception)) return; }
            int before = all.Count;
            all.UnionWith(left);
            more |= all.Count != before;
            // `fails` takes four: past that the function says that it gives any error.
            if (all.Count <= 4) return;
            Many[key] = new(all.Select(x => x.Name), StringComparer.Ordinal);
            all.Clear(); all.Add(Exception);
        }
    }

    /// <summary>What a function that `fails Exception` may give, when it was too much to write down.</summary>
    public readonly Dictionary<ISymbol, SortedSet<string>> Many = new(s_same);

    /// <summary>The types a `throw` can throw.</summary>
    public IReadOnlyCollection<INamedTypeSymbol> Thrown(SyntaxNode at)
    {
        var e = (at as ThrowStatementSyntax)?.Expression ?? (at as ThrowExpressionSyntax)?.Expression;
        var clause = at.FirstAncestorOrSelf<CatchClauseSyntax>();
        // What was caught and is thrown again keeps the type it had.
        if (clause != null && (e is null || e is IdentifierNameSyntax id && id.Identifier.ValueText == clause.Declaration?.Identifier.ValueText)) return Caught.GetValueOrDefault(clause) ?? [];
        return e != null && Model(e).GetTypeInfo(e).Type is INamedTypeSymbol t ? [t] : [];
    }

    private List<INamedTypeSymbol> Escaping(SyntaxNode at, IEnumerable<INamedTypeSymbol> set, ref bool more)
    {
        var left = set.ToList();
        for (SyntaxNode n = at; n.Parent is { } p && left.Count > 0; n = p)
        {
            if (p is AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax or MemberDeclarationSyntax and not GlobalStatementSyntax) break;
            if (p is not TryStatementSyntax t || t.Block != n) continue;
            foreach (var c in t.Catches)
            {
                var type = c.Declaration is { } d ? Model(d).GetTypeInfo(d.Type).Type : Exception;
                var hit = left.Where(x => type != null && Shapes.Derives(x, type)).ToList();
                if (hit.Count == 0 && type is INamedTypeSymbol narrow && left.Any(x => Shapes.Derives(narrow, x))) hit = [narrow];
                if (hit.Count == 0) continue;
                if (!Caught.TryGetValue(c, out var all)) Caught[c] = all = new(s_same);
                foreach (var x in hit) more |= all.Add(x);
                if (c.Filter is null) left.RemoveAll(hit.Contains);
            }
        }
        return left;
    }

    // ---- services ----

    private void Services()
    {
        for (bool more = true; more;)
        {
            more = false;
            foreach (var (caller, at, callee, _) in _calls)
                foreach (var s in Shapes.InSource(callee) ? Needs(callee).ToList() : _library(at, Model(at))?.Services ?? [])
                {
                    if (caller.MethodKind == MethodKind.Ordinary && IsMain(caller) || caller.IsImplicitlyDeclared) { _mainNeeds.Add(s); continue; }
                    var key = Family(caller);
                    if (!_needs.TryGetValue(key, out var all)) _needs[key] = all = new(StringComparer.Ordinal);
                    more |= all.Add(s);
                }
        }
    }
    private readonly SortedSet<string> _mainNeeds = new(StringComparer.Ordinal);
    /// <summary>Services that the program has to provide where it starts.</summary>
    public IReadOnlyCollection<string> MainNeeds => _mainNeeds;
    public static bool IsMain(IMethodSymbol m) => m is { Name: "Main", IsStatic: true, MethodKind: MethodKind.Ordinary, ContainingType: not null };

    // ---- changes ----

    private void Changes()
    {
        foreach (var d in Nodes.OfType<MethodDeclarationSyntax>())
            if (Model(d).GetDeclaredSymbol(d) is { IsStatic: false } m && Library.IsMut(Family(m) as IMethodSymbol)) MutThis.Add(Family(m));

        for (int before = -1, now = 0; before != now; now = Size())
        {
            before = Size();
            foreach (var n in Nodes)
                switch (n)
                {
                    // Another name for a second place, through which that one changes too.
                    case AssignmentExpressionSyntax { RawKind: (int)SyntaxKind.SimpleAssignmentExpression } a when Model(a).GetSymbolInfo(a.Left).Symbol is ILocalSymbol l && MutLocal.Contains(l) && IsPlace(a.Right): Changed(a.Right, a); break;
                    case AssignmentExpressionSyntax a when a.Left is not (TupleExpressionSyntax or DeclarationExpressionSyntax): Written(a.Left); break;
                    case AssignmentExpressionSyntax { Left: TupleExpressionSyntax t }: foreach (var x in t.Arguments) Written(x.Expression); break;
                    case PostfixUnaryExpressionSyntax { RawKind: (int)SyntaxKind.PostIncrementExpression or (int)SyntaxKind.PostDecrementExpression } u: Written(u.Operand); break;
                    case PrefixUnaryExpressionSyntax { RawKind: (int)SyntaxKind.PreIncrementExpression or (int)SyntaxKind.PreDecrementExpression } u: Written(u.Operand); break;
                }
            foreach (var (_, at, callee, _) in _calls)
            {
                if (!callee.IsStatic && callee.MethodKind is not (MethodKind.Constructor or MethodKind.PropertySet) && Mutates(callee)) Changed(Receiver(at), at);
                foreach (var (arg, p) in Arguments(at, callee)) if (p.RefKind is RefKind.Ref or RefKind.Out && arg is not DeclarationExpressionSyntax) Written(arg); else if (Mut(p)) Changed(arg, at);
                if (Library.Changed(callee) is { } i && Arguments(at, callee).FirstOrDefault(x => x.Parameter.Ordinal == i).Argument is { } first) Changed(first, at);
            }
        }
        int Size() => MutThis.Count + MutLocal.Count + _mutParameters.Count + _moveParameters.Count + MutGet.Count;
    }

    public bool Mutates(IMethodSymbol m) => Shapes.InSource(m) ? MutThis.Contains(Family(m)) || m.AssociatedSymbol is { } p && m.MethodKind == MethodKind.PropertyGet && MutGet.Contains(Family(p)) : Library.IsMut(m);

    /// <summary>Arguments and the parameters they go to.</summary>
    public IEnumerable<(ExpressionSyntax Argument, IParameterSymbol Parameter)> Arguments(SyntaxNode call, IMethodSymbol callee)
    {
        var list = call switch { InvocationExpressionSyntax i => i.ArgumentList, BaseObjectCreationExpressionSyntax o => o.ArgumentList, ConstructorInitializerSyntax c => c.ArgumentList, PrimaryConstructorBaseTypeSyntax p => p.ArgumentList, _ => null };
        for (int i = 0; i < list?.Arguments.Count; i++)
        {
            var a = list.Arguments[i];
            var p = a.NameColon is { } name ? callee.Parameters.FirstOrDefault(x => x.Name == name.Name.Identifier.ValueText) : i < callee.Parameters.Length ? callee.Parameters[i] : callee.Parameters.LastOrDefault(x => x.IsParams);
            if (p != null) yield return (a.Expression, p);
        }
    }

    /// <summary>The object a call or a member is asked of; null is `this`.</summary>
    public static ExpressionSyntax? Receiver(SyntaxNode at)
    {
        var e = at is InvocationExpressionSyntax i ? i.Expression : at is ElementAccessExpressionSyntax x ? x.Expression : at;
        if (e is SimpleNameSyntax && e.Parent is MemberAccessExpressionSyntax m && m.Name == e) e = m;
        return e switch
        {
            MemberAccessExpressionSyntax a => a.Expression,
            MemberBindingExpressionSyntax b => b.FirstAncestorOrSelf<ConditionalAccessExpressionSyntax>()?.Expression,
            SimpleNameSyntax => null,
            _ => e as ExpressionSyntax,
        };
    }

    /// <summary>A place gets another value: what holds it changes.</summary>
    private void Written(ExpressionSyntax place)
    {
        place = Shapes.Bare(place);
        var s = Model(place).GetSymbolInfo(place).Symbol;
        if (s is IFieldSymbol { IsStatic: false } or IPropertySymbol { IsStatic: false } && place is not ElementAccessExpressionSyntax) Changed(Receiver(place), place);
        else if (place is ElementAccessExpressionSyntax e) Changed(e.Expression, place);
    }

    /// <summary>An object changes: so does everything it is part of, up to where it came from.</summary>
    public bool Changed(ExpressionSyntax? e, SyntaxNode at)
    {
        e = e is null ? null : Shapes.Bare(e);
        if (e is null or ThisExpressionSyntax or BaseExpressionSyntax) return ThisChanges(at);
        var s = Model(e).GetSymbolInfo(e).Symbol;
        switch (e)
        {
            case ElementAccessExpressionSyntax x: return Changed(x.Expression, at);
            case CastExpressionSyntax c: return Changed(c.Expression, at);
            case MemberAccessExpressionSyntax or IdentifierNameSyntax when s is IFieldSymbol { IsStatic: false } or IPropertySymbol { IsStatic: false }: return Changed(Receiver(e), e);
            case IdentifierNameSyntax when s is IParameterSymbol p:
                if (p.RefKind != RefKind.None) return false;
                // A constructor called with `new` in place owns what it is given, and so does a structure given by value.
                return p.Type.IsValueType || (p.ContainingSymbol as IMethodSymbol)?.MethodKind == MethodKind.Constructor ? SetMove(p) : SetMut(p);
            case IdentifierNameSyntax when s is ILocalSymbol l:
                if (Borrowed(l) is not { } from) return false;
                bool added = MutLocal.Add(l);
                return Changed(from, at) || added;
            default: return false;
        }
    }

    private bool ThisChanges(SyntaxNode at)
    {
        for (var s = Model(at).GetEnclosingSymbol(at.SpanStart); s != null; s = s.ContainingSymbol)
            if (s is IMethodSymbol { MethodKind: not (MethodKind.AnonymousFunction or MethodKind.LocalFunction) } m)
                return m.MethodKind switch
                {
                    // What `ToString` may do was settled by the one that this takes the place of.
                    MethodKind.Ordinary or MethodKind.ExplicitInterfaceImplementation => !m.IsStatic && (Outside(m) is not IMethodSymbol up || Library.IsMut(up)) && MutThis.Add(Family(m)),
                    MethodKind.PropertyGet => MutGet.Add(Family(m.AssociatedSymbol!)),
                    _ => false,
                };
        return false;
    }

    /// <summary>The place that a local variable is another name for, or null when it has a value of its own.</summary>
    public ExpressionSyntax? Borrowed(ILocalSymbol l)
    {
        if (l.Type.IsValueType || l.Type.SpecialType == SpecialType.System_String) return null;
        var from = l.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() switch
        {
            VariableDeclaratorSyntax { Initializer.Value: var v } => v,
            ForEachStatementSyntax f => f.Expression,
            SingleVariableDesignationSyntax v when Lookup(v) is { } call => Receiver(call),
            _ => null,
        };
        return from != null && IsPlace(from) ? Shapes.Bare(from) : null;
    }

    /// <summary>The `TryGetValue` that gives a variable its value: another name for what a dictionary holds.</summary>
    public InvocationExpressionSyntax? Lookup(SingleVariableDesignationSyntax v) =>
        v.Parent is DeclarationExpressionSyntax { Parent: ArgumentSyntax { Parent.Parent: InvocationExpressionSyntax { ArgumentList.Arguments.Count: 2 } i } } && Model(i).GetSymbolInfo(i).Symbol is IMethodSymbol { Name: "TryGetValue" } m && Library.Known(m) != null ? i : null;

    public bool IsPlace(ExpressionSyntax e) => Shapes.Bare(e) switch
    {
        ThisExpressionSyntax => true,
        ElementAccessExpressionSyntax x => Model(x).GetSymbolInfo(x).Symbol is null or IPropertySymbol,
        IdentifierNameSyntax x => IsPlaceName(x),
        MemberAccessExpressionSyntax x => IsPlaceName(x),
        _ => false,
    };
    private bool IsPlaceName(ExpressionSyntax x) => Model(x).GetSymbolInfo(x).Symbol is ILocalSymbol or IParameterSymbol or IFieldSymbol { IsConst: false } or IPropertySymbol { ContainingType.IsAnonymousType: false };
}
