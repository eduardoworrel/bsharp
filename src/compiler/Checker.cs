using System.Collections.Concurrent;
using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace BSharp;

/// <summary>
/// Ownership and borrow checker. Lifetimes are never written: every borrow is a loan, every variable carries the
/// loans its value may hold at each point, and a loan counts only while some live variable holds it.
/// Between functions the same analysis yields a summary: which parameters reach the result and which are stored in others.
/// </summary>
public sealed class Checker
{
    // ---- summaries ----

    /// <summary>Outer: the borrow itself. Inner: borrows kept inside the value.</summary>
    public readonly record struct Flow(int From, bool FromInner, bool ToInner);
    public sealed record Summary(ImmutableHashSet<Flow> Returns, ImmutableHashSet<(int From, bool FromInner, int To)> Stores)
    {
        public static readonly Summary Nothing = new([], []);
        public Summary Union(Summary o) => new(Returns.Union(o.Returns), Stores.Union(o.Stores));
        public bool Same(Summary o) => Returns.SetEquals(o.Returns) && Stores.SetEquals(o.Stores);
        public override string ToString() => string.Join(',', Returns.Select(f => $"{f.From}{Bit(f.FromInner)}{Bit(f.ToInner)}").Order(StringComparer.Ordinal)) + "/"
            + string.Join(',', Stores.Select(f => $"{f.From}{Bit(f.FromInner)}{f.To}").Order(StringComparer.Ordinal));
        private static char Bit(bool b) => b ? 'i' : 'o';
        public static Summary Parse(string s)
        {
            var p = s.Split('/');
            static int At(string x) => x.IndexOfAny(['i', 'o']);
            return new([.. p[0].Split(',', StringSplitOptions.RemoveEmptyEntries).Select(x => new Flow(int.Parse(x[..At(x)]), x[At(x)] == 'i', x[^1] == 'i'))],
                [.. p[1].Split(',', StringSplitOptions.RemoveEmptyEntries).Select(x => (int.Parse(x[..At(x)]), x[At(x)] == 'i', int.Parse(x[(At(x) + 1)..])))]);
        }
    }

    public sealed class Summaries(Func<IMethodSymbol, MirBody?> bodies)
    {
        /// <summary>Summaries of the library that earlier runs left.</summary>
        internal Incremental.Library? Library;
        private readonly Dictionary<IMethodSymbol, HashSet<IMethodSymbol>> _uses = new(SymbolEqualityComparer.Default);

        internal void Learn(IMethodSymbol m, Summary s) => _done[m] = s;
        internal Summary? Done(IMethodSymbol m) => _done.GetValueOrDefault(m);
        /// <summary>The summary of a function, as a call to it with the types of its declaration would see it.</summary>
        internal Summary? Find(IMethodSymbol m)
        {
            if (bodies(m) is not { } b) return null;
            Of(m, [.. b.Locals.Skip(1).Take(b.ParamCount).Select(l => l.Ty)], b.ReturnTy);
            return Done(m);
        }
        /// <summary>The functions of the program that a checked one calls.</summary>
        internal IEnumerable<IMethodSymbol> Uses(IMethodSymbol m) => _uses.TryGetValue(m, out var u) ? u : [];
        internal void Used(IMethodSymbol by, IMethodSymbol m)
        {
            if (Stamps.InLibrary(m)) return;
            if (!_uses.TryGetValue(by, out var u)) _uses[by] = u = new(SymbolEqualityComparer.Default);
            u.Add(m);
        }
        private readonly ConcurrentDictionary<IMethodSymbol, Summary> _done = new(SymbolEqualityComparer.Default);

        /// <summary>
        /// The functions being summarized on this thread. Functions that call each other start from "nothing flows" and are summarized
        /// again until no answer changes, so the result does not depend on which of them was asked for first.
        /// </summary>
        private sealed class Walk
        {
            public readonly Dictionary<IMethodSymbol, Entry> Entries = new(SymbolEqualityComparer.Default);
            public readonly List<IMethodSymbol> Order = [];
            public int Depth, Changes;
            /// <summary>The outermost unfinished function that the current one depends on.</summary>
            public int Low = int.MaxValue;
        }
        private sealed class Entry { public Summary Now = Summary.Nothing; public bool Seen, Running; public int Low; }
        private readonly ThreadLocal<Walk> _walk = new(() => new());

        public Summary Of(IMethodSymbol m, ImmutableArray<Ty> args, Ty ret)
        {
            if (_done.TryGetValue(m, out var s)) return s;
            var w = _walk.Value!;
            if (w.Entries.TryGetValue(m, out var e) && (e.Running || e.Seen)) { w.Low = Math.Min(w.Low, e.Low); return e.Now; }
            // Hides its borrows from the types on purpose (tasks, guards).
            if (m.IsIterator() || m.ContainingType.HasAttribute("HoldsBorrowsAttribute") || m.ReturnType.HasAttribute("HoldsBorrowsAttribute")) return ByTypes(args, ret);
            if (Library is { } l && Stamps.InLibrary(m) && l.Find(m) is { } known) return _done[m] = known;
            if (bodies(m) is not { } body) return ByTypes(args, ret);

            if (e == null) w.Entries[m] = e = new();
            var (outer, depth, first) = (w.Low, w.Depth++, w.Order.Count);
            w.Order.Add(m);
            e.Running = true; e.Low = depth;
            try
            {
                while (true)
                {
                    int changes = w.Changes;
                    w.Low = int.MaxValue;
                    s = e.Now.Union(new Checker(body, this, null).Run());
                    if (!s.Same(e.Now)) { e.Now = s; w.Changes++; }
                    e.Seen = true;
                    if (w.Low < depth) { e.Low = w.Low; w.Low = Math.Min(outer, w.Low); return s; } // finished by the caller it depends on
                    if (w.Low == int.MaxValue || w.Changes == changes) break;
                    for (int i = first + 1; i < w.Order.Count; i++) w.Entries[w.Order[i]].Seen = false;
                    w.Order.RemoveRange(first + 1, w.Order.Count - first - 1);
                }
                for (int i = first; i < w.Order.Count; i++) { _done[w.Order[i]] = w.Entries[w.Order[i]].Now; if (Library != null && Stamps.InLibrary(w.Order[i])) Library.Add(w.Order[i], w.Entries[w.Order[i]].Now); w.Entries.Remove(w.Order[i]); }
                w.Order.RemoveRange(first, w.Order.Count - first);
                w.Low = outer;
                return s;
            }
            finally { e.Running = false; w.Depth--; }
        }
    }

    /// <summary>What a function may keep, in a variable that it changes, of the values it is given: those its type shows as borrows (`Action<view T>`) and the borrows inside them. The rest is BS1018.</summary>
    private static (bool Outer, bool Inner) Receives(Ty t)
    {
        if (t.Kind != TyKind.Delegate || t.Def?.DelegateInvokeMethod is not { } invoke) return (false, false);
        var map = new TyMap(Ty.FlatParams(t.Def.OriginalDefinition), t.Args);
        var given = invoke.Parameters.Select(p => Ty.Of(p.Type).Subst(map)).ToList();
        return (given.Any(g => g.IsBorrow && !IsPlainNumber(g.Bare)), given.Any(g => g.HoldsViews));
    }

    /// <summary>What a call may do when only its types are known: virtual calls, closures and native code.</summary>
    private static Summary ByTypes(ImmutableArray<Ty> args, Ty ret)
    {
        var r = ImmutableHashSet.CreateBuilder<Flow>();
        var s = ImmutableHashSet.CreateBuilder<(int, bool, int)>();
        for (int i = 0; i < args.Length; i++)
        {
            if (ret.HoldsViews)
            {
                if (Points(args[i]) && !IsPlainNumber(args[i].Bare)) r.Add(new(i, false, !Points(ret)));
                if (args[i].Bare.HoldsViews) { r.Add(new(i, true, !Points(ret))); r.Add(new(i, true, true)); }
            }
            for (int j = 0; j < args.Length; j++)
                if (i != j && (args[j] is { IsBorrow: true, Mut: true } && args[j].Bare.HoldsViews && args[j].Bare.Kind != TyKind.Delegate))
                {
                    if (args[i].IsBorrow) s.Add((i, false, j));
                    if (args[i].Bare.HoldsViews) s.Add((i, true, j));
                }
                else if (i != j && Receives(args[j].Bare) is { Inner: true } keeps)
                {
                    if (args[i].IsBorrow && keeps.Outer) s.Add((i, false, j));
                    if (args[i].Bare.HoldsViews) s.Add((i, true, j));
                }
        }
        return new(r.ToImmutable(), s.ToImmutable());
    }

    /// <summary>A value that is itself a borrow: a view, a reference or a raw pointer into memory someone owns.</summary>
    private static bool Points(Ty t) => t.IsBorrow || t.Kind == TyKind.Pointer;

    private static bool IsPlainNumber(Ty t) => t.IsNumeric || t.Kind == TyKind.Bool;

    // ---- state ----

    private sealed record Loan(int Id, string Path, Place? Place, bool Mut, SyntaxNode? At, int Param, bool Inner);

    private struct Held
    {
        public ImmutableHashSet<int> Outer, Inner;
        public static readonly Held None = new() { Outer = [], Inner = [] };
        public readonly Held Union(Held o) => new() { Outer = Outer.Union(o.Outer), Inner = Inner.Union(o.Inner) };
        public readonly ImmutableHashSet<int> All => Outer.Union(Inner);
        public readonly Held Sunk => new() { Outer = [], Inner = All };
        public readonly bool Same(Held o) => Outer.SetEquals(o.Outer) && Inner.SetEquals(o.Inner);
    }

    private sealed class State(int locals)
    {
        public Held[] Held = Enumerable.Repeat(Checker.Held.None, locals).ToArray();
        public ImmutableDictionary<string, SyntaxNode?> Moved = ImmutableDictionary<string, SyntaxNode?>.Empty;
        public State Copy() => new(0) { Held = (Held[])Held.Clone(), Moved = Moved };
        public bool Join(State o)
        {
            bool changed = false;
            for (int i = 0; i < Held.Length; i++)
            {
                var u = Held[i].Union(o.Held[i]);
                if (!u.Same(Held[i])) { Held[i] = u; changed = true; }
            }
            foreach (var (k, v) in o.Moved) if (!Moved.ContainsKey(k)) { Moved = Moved.Add(k, v); changed = true; }
            return changed;
        }
    }

    private readonly MirBody _b;
    private readonly Summaries _summaries;
    private readonly List<Diag>? _diags;
    private readonly HashSet<(string, int, string)> _reported = [];
    private readonly List<Loan> _loans = [];
    private readonly Dictionary<(object, int), int> _loanIds = [];
    private readonly HashSet<(int, bool, int)> _stores = [];
    private readonly HashSet<Flow> _returns = [];
    private HashSet<int>[] _liveOut = [];
    private HashSet<int> _live = [];
    private State _s = null!;
    private Stmt? _stmt;
    private SyntaxNode? _returnAt, _keptAt;
    private int _operand;
    private bool _reporting;

    private Checker(MirBody b, Summaries s, List<Diag>? diags) { _b = b; _summaries = s; _diags = diags; }

    /// <param name="owner">The function that the closures inside it belong to.</param>
    public static void Check(MirBody body, Summaries summaries, List<Diag> diags, IMethodSymbol? owner = null)
    {
        owner ??= body.Method;
        var c0 = new Checker(body, summaries, diags) { _owner = owner };
        c0.Conforms(c0.Run());
        foreach (var c in body.Closures.Concat(body.Functions)) Check(c, summaries, diags, owner);
    }
    private IMethodSymbol? _owner;

    /// <summary>Callers of a virtual method only see its declaration, so an implementation cannot do more with the borrows.</summary>
    private void Conforms(Summary s)
    {
        var m = _b.Method;
        if (_b.IsClosure && m != null)
        {
            _reporting = true;
            foreach (var f in s.Stores)
                if (f is { FromInner: false, From: > 0, To: 0 } && f.From <= m.Parameters.Length && m.Parameters[f.From - 1] is { } p && !Ty.Of(p.Type).IsBorrow) Report("BS1018", _b.Locals[f.From + 1].Symbol is { } ? _keptAt : null, null, p.Name);
        }
        if (m is null || _b.IsClosure || m.IsStatic || m.MethodKind is MethodKind.Constructor or MethodKind.LocalFunction || SymbolFacts.Syntax(m) is not { } at) return;
        var bases = m.OverriddenMethod is { } o ? [o] : m.ContainingType.AllInterfaces.SelectMany(i => i.GetMembers().OfType<IMethodSymbol>()).Where(x => SymbolEqualityComparer.Default.Equals(m.ContainingType.FindImplementationForInterfaceMember(x), m)).ToArray();
        _reporting = true;
        foreach (var b in bases)
        {
            var allowed = Declared(b.OriginalDefinition);
            if (s.Returns.Any(f => !f.FromInner && !allowed.Return(f.From)) || s.Stores.Any(f => !f.FromInner && !ByPointer(m, f.From) && !ByPointer(m, f.To) && !allowed.Store(f.From, f.To))) { Report("BS1014", at, null, m.Name); return; }
        }
    }

    private static bool ByPointer(IMethodSymbol m, int param) => param > 0 && param <= m.Parameters.Length && m.Parameters[param - 1].Type.TypeKind == TypeKind.Pointer;

    /// <summary>Which borrows a virtual method may return or store, read from its declaration.</summary>
    private static (Func<int, bool> Return, Func<int, int, bool> Store) Declared(IMethodSymbol def)
    {
        bool shows = Signature.ReturnTy(def).ShowsBorrow;
        return (i => i > 0 || shows, (i, to) => to > 0 && to <= def.Parameters.Length && def.Parameters[to - 1].Type.TypeKind == TypeKind.Delegate || i > 0 && i <= def.Parameters.Length && (def.Parameters[i - 1].RefKind != RefKind.None || def.Parameters[i - 1].Type is INamedTypeSymbol n && n.IsSystem("View", 1)));
    }

    // ---- driver ----

    private Summary Run()
    {
        Liveness();
        var entry = new State(_b.Locals.Count);
        for (int i = 1; i <= _b.ParamCount + _b.Needs.Length; i++)
        {
            var t = _b.Locals[i].Ty;
            var h = Held.None;
            if (Points(t)) h.Outer = [ParamLoan(i, false)];
            if (t.Bare.HoldsViews) h.Inner = [ParamLoan(i, true)];
            entry.Held[i] = h;
        }
        var input = new State?[_b.Blocks.Count];
        input[0] = entry;
        var work = new SortedSet<int> { 0 };
        while (work.Count > 0)
        {
            int id = work.Min;
            work.Remove(id);
            _s = input[id]!.Copy();
            Walk(_b.Blocks[id]);
            foreach (var n in _b.Blocks[id].Successors)
            {
                if (input[n.Id] is not { } old) { input[n.Id] = _s.Copy(); work.Add(n.Id); }
                else if (old.Join(_s)) work.Add(n.Id);
            }
        }
        if (_diags != null)
        {
            _reporting = true;
            foreach (var b in _b.Blocks)
                if (input[b.Id] is { } s) { _s = s.Copy(); Walk(b); }
        }
        return new([.. _returns], [.. _stores]);
    }

    private int ParamLoan(int param, bool inner)
    {
        if (_loanIds.TryGetValue((_b, param * 2 + (inner ? 1 : 0)), out int id)) return id;
        _loans.Add(new Loan(_loans.Count, "", null, false, null, param - 1, inner));
        return _loanIds[(_b, param * 2 + (inner ? 1 : 0))] = _loans.Count - 1;
    }

    internal static IEnumerable<Operand> Operands(Rvalue v) => v switch
    {
        RUse u => [u.Value], RBin b => [b.A, b.B], RUn u => [u.A], RCast c => [c.A], RCall c => c.Args.Concat(c.Services), RInvoke i => i.Args.Prepend(i.Fn),
        RNative n => n.Args, RRaw r => r.Args, RSum s => [s.Payload], RArray a => [a.Length], RClosure c => c.Captures, RMethodGroup m => m.Receiver, RBox b => [b.A], RIsType t => [t.A],
        _ => [],
    };

    internal static IEnumerable<Place> Reads(Rvalue v) => v switch { RTag t => [t.Place], RArrayLength a => [a.Array], _ => [] };

    /// <summary>Which locals are read later, per block.</summary>
    private void Liveness()
    {
        var preds = _b.Blocks.ToDictionary(b => b.Id, _ => new List<Block>());
        foreach (var b in _b.Blocks) foreach (var s in b.Successors) preds[s.Id].Add(b);
        _liveOut = _b.Blocks.Select(_ => new HashSet<int>()).ToArray();
        var work = new Stack<Block>(_b.Blocks);
        while (work.TryPop(out var b))
        {
            var live = new HashSet<int>(_liveOut[b.Id]);
            Terminator(b.Term, live);
            for (int i = b.Stmts.Count - 1; i >= 0; i--) Back(b.Stmts[i], live);
            foreach (var p in preds[b.Id])
            {
                int n = _liveOut[p.Id].Count;
                _liveOut[p.Id].UnionWith(live);
                if (_liveOut[p.Id].Count != n) work.Push(p);
            }
        }
    }

    private void Terminator(Term? t, HashSet<int> live)
    {
        if (t is TBranch { Cond.Place: { } p }) MarkUse(p, live);
        if (t is TReturn or TYield { First: false }) live.Add(0);
    }

    private static void MarkUse(Place p, HashSet<int> live)
    {
        if (p.Static is null) live.Add(p.Local);
        foreach (var x in p.Projs) if (x.Kind == ProjKind.Index) live.Add(x.Index);
    }

    private void Back(Stmt s, HashSet<int> live)
    {
        switch (s)
        {
            case SAssign a:
                if (a.To != null) { if (a.To.IsLocal) live.Remove(a.To.Local); else MarkUse(a.To, live); }
                foreach (var o in Operands(a.Value)) if (o.Place != null) MarkUse(o.Place, live);
                foreach (var p in Reads(a.Value)) MarkUse(p, live);
                break;
            case SDrop d when RunsUserCode(d.Place.Ty): MarkUse(d.Place, live); break;
        }
    }

    private static readonly ConcurrentDictionary<Ty, bool> s_userDrop = new();
    /// <summary>Dropping the value runs a destructor written outside the base library that can see its borrows.</summary>
    private static bool RunsUserCode(Ty t, int depth = 0)
    {
        if (!t.NeedsDrop || !t.HoldsViews || depth > 6) return false;
        if (s_userDrop.TryGetValue(t, out var known)) return known;
        bool r = t.Def?.HasAttribute("HoldsBorrowsAttribute") == true || t.Kind switch
        {
            TyKind.Class or TyKind.Struct or TyKind.Case => t.Def!.ContainingAssembly.Name != "bsharp.core" && t.Def.GetMembers().OfType<IMethodSymbol>().Any(m => m.MethodKind == MethodKind.Destructor)
                || t.Args.Any(a => RunsUserCode(a, depth + 1)) || t.OwnFields.Any(f => RunsUserCode(f.Type, depth + 1)),
            TyKind.Sum => t.Cases.Any(c => RunsUserCode(c, depth + 1)),
            TyKind.Array => RunsUserCode(t.Elem!, depth + 1),
            _ => false,
        };
        if (depth == 0) s_userDrop[t] = r;
        return r;
    }

    // ---- statements ----

    private void Walk(Block b)
    {
        // Live sets before each statement, computed backwards once.
        var live = new HashSet<int>(_liveOut[b.Id]);
        Terminator(b.Term, live);
        var after = new HashSet<int>[b.Stmts.Count + 1];
        after[b.Stmts.Count] = live;
        for (int i = b.Stmts.Count - 1; i >= 0; i--) { live = new HashSet<int>(live); Back(b.Stmts[i], live); after[i] = live; }

        for (int i = 0; i < b.Stmts.Count; i++)
        {
            _stmt = b.Stmts[i];
            _operand = 0;
            _live = after[i + 1];
            switch (_stmt)
            {
                case SAssign a: _live = [.. after[i + 1], .. LocalsOf(a.Value)]; Assign(a, after[i + 1]); break;
                case SDrop d: Drop(d); break;
                case SDead d: Dead(d.Local); break;
            }
        }
        if (b.Term is TReturn) Refilled();
        if (b.Term is TReturn && !_b.IsIterator || b.Term is TYield { First: false }) { _returnAt = b.Term.At; Return(); }
        // The item belongs to whoever asked for it.
        if (b.Term is TYield) _s.Held[0] = Held.None;
    }

    private static IEnumerable<int> LocalsOf(Rvalue v) => Operands(v).Where(o => o.Place is { Static: null }).Select(o => o.Place!.Local);

    private void Assign(SAssign a, HashSet<int> liveAfter)
    {
        // A variable about to get its first value no longer holds what it had in the previous turn of a loop.
        if (a is { Init: true, To.IsLocal: true } && !LocalsOf(a.Value).Contains(a.To.Local)) _s.Held[a.To.Local] = Held.None;
        foreach (var p in Reads(a.Value)) Read(p);
        var ops = Operands(a.Value).ToList();
        var held = new Held[ops.Count];
        bool isReturnRef = a.To is { IsLocal: true, Local: 0 } && _b.ReturnTy.Kind == TyKind.Ref;
        for (int i = 0; i < ops.Count; i++) held[i] = Operand(ops[i], isReturnRef);
        if (a.Value is RCall or RInvoke or RNative) Exclusive(ops);

        var result = Held.None;
        switch (a.Value)
        {
            case RCall or RInvoke or RNative or RRaw: result = Call(a.Value, ops, held); break;
            case RClosure or RMethodGroup or RSum or RBox: foreach (var h in held) result = result.Union(h.Sunk);
                if (a.Value is RClosure made)
                    for (int i = 0; i < ops.Count; i++)
                        if (ops[i] is { Use: Use.Mut or Use.RefMut, Place: { } kept } && Keeps(kept))
                        {
                            var others = held.Where((_, j) => j != i && !KeepsToItself(made, j)).Aggregate(ImmutableHashSet<int>.Empty, (all, h) => all.Union(h.All));
                            if (others.Count > 0) Store(kept, others);
                        }
                if (a.Value is RClosure { Frame: { } frame })
                {
                    Write(frame);
                    result.Outer = result.Outer.Add(LoanId(frame, false, 1000));
                }
                break;
            case RUse or RCast: result = held[0]; break;
            case RBin when a.To?.Ty.Kind == TyKind.Pointer: foreach (var h in held) result = result.Union(h); break; // pointer arithmetic stays in the same block of memory
        }
        if (a.To is null) return;
        var ty = a.To.Ty;
        if (!ty.HoldsViews && a.Value is not RBox && !(ty.IsObject && result.All.Count > 0)) result = Held.None;
        else if (!Points(ty)) result = result.Sunk;

        _live = liveAfter;
        if (a.To.IsLocal)
        {
            int l = a.To.Local;
            if (!a.Init) Write(a.To);
            else KillLoans(l);
            _s.Held[l] = result;
            _s.Moved = _s.Moved.RemoveRange(_s.Moved.Keys.Where(k => Overlap(k, Path(a.To))));
            return;
        }
        if (!a.Init || a.To.Projs.Any(p => p.Kind == ProjKind.Deref)) { Mutable(a.To, false); Write(a.To); }
        if (a.To.Projs.Any(p => p.Kind is ProjKind.Deref or ProjKind.Field) && !a.Init) ParentInitialised(a.To);
        _s.Moved = _s.Moved.RemoveRange(_s.Moved.Keys.Where(k => IsPrefix(Path(a.To), k)));
        if (a.To.Static is null && result.All.Count > 0)
        {
            BorrowsItself(a.To, result.All);
            Store(a.To, result.All);
        }
    }

    /// <summary>A value that borrows from itself would be left behind when that part changes.</summary>
    private void BorrowsItself(Place to, ImmutableHashSet<int> loans)
    {
        if (!_reporting || to.Static != null) return;
        foreach (int id in loans)
            if (_loans[id] is { Mut: false, Place: { Static: null } own } && own.Ty.Bare.Kind != TyKind.Delegate && own.Local == to.Local && !to.IsLocal) { Report("BS1006", _stmt?.At, null, Name(own)); return; }
    }

    /// <summary>Services are used and never kept.</summary>
    /// <summary>A service that lends nothing: no call to it gives a view, so what the closure keeps does not come from it.</summary>
    private static bool KeepsToItself(RClosure c, int capture) => capture < c.Body.Captures.Count && c.Body.Captures[capture].Symbol is INamedTypeSymbol { TypeKind: TypeKind.Interface } service
        && !service.AllInterfaces.Prepend(service).SelectMany(i => i.GetMembers().OfType<IMethodSymbol>()).Any(m => Signature.ReturnTy(m).HoldsViews || m.Parameters.Any(p => p.RefKind is RefKind.Ref or RefKind.Out && Ty.Of(p.Type).HoldsViews));

    /// <summary>A borrow can be put in this place.</summary>
    private static bool Keeps(Place p) => p.Ty.Bare.HoldsViews || p.Ty is { Kind: TyKind.View, Mut: false };

    private void ParentInitialised(Place p)
    {
        var parent = new Place(p.Local, p.Projs.RemoveAt(p.Projs.Length - 1), p.Ty, p.Static);
        var path = Path(parent);
        foreach (var (k, at) in _s.Moved) if (IsPrefix(k, path)) { ReportMoved(parent, at); return; }
    }

    /// <summary>Puts loans inside the value a place belongs to, following references to the variable they point at.</summary>
    private void Store(Place to, ImmutableHashSet<int> loans, int depth = 0)
    {
        if (to.Static != null) return;
        int l = to.Local;
        var before = _s.Held[l];
        if (to.Ty.Bare.Kind == TyKind.Delegate)
        {
            // The function may keep them in what it changes.
            foreach (int id in before.All)
                if (_loans[id] is { Param: >= 0 } given) { if (_b.Locals[given.Param + 1].Ty is var held && !held.Bare.HoldsViews && !held.Mut) continue; foreach (int x in loans) if (_loans[x].Param >= 0 && _loans[x].Param != given.Param) _stores.Add((_loans[x].Param, _loans[x].Inner, given.Param)); else if (_loans[x].Param < 0) Escapes(_loans[x]); }
                else if (_loans[id] is { Mut: true, Place: { } kept } && Keeps(kept) && kept.Local != l && depth <= 8) Store(kept, loans, depth + 1);
            return;
        }
        _s.Held[l] = before with { Inner = before.Inner.Union(loans) };
        if (!_b.Locals[l].Ty.IsBorrow || depth > 8) return;
        foreach (int id in before.Outer)
        {
            var loan = _loans[id];
            if (loan.Param >= 0) { foreach (int x in loans) if (_loans[x].Param >= 0 && _loans[x].Param != loan.Param) { _stores.Add((_loans[x].Param, _loans[x].Inner, loan.Param)); if (loan.Param == 0 && !_loans[x].Inner) _keptAt = _stmt?.At; } else if (_loans[x].Param < 0) Escapes(_loans[x]); }
            else if (loan.Place != null && loan.Place.Local != l) Store(loan.Place, loans, depth + 1);
        }
    }

    /// <summary>A borrow of something local is being stored where the caller can see it.</summary>
    private void Escapes(Loan loan)
    {
        if (loan.Place is { } p && !ThroughBorrow(p)) Report("BS1006", _stmt?.At, null, Name(p));
    }

    private Held Call(Rvalue v, List<Operand> ops, Held[] held)
    {
        var args = ops.Select(o => o.Ty).ToImmutableArray();
        Summary s;
        if (v is RCall { Method.Def: var callee } && (callee.HasAttribute("StaticAttribute") || callee.AssociatedSymbol?.HasAttribute("StaticAttribute") == true)) return Held.None;
        switch (v)
        {
            case RCall { Kind: CallKind.Direct } c:
                args = args[..c.Args.Length];
                s = _summaries.Of(c.Method.Def, args, c.Ty);
                if (_owner != null) _summaries.Used(_owner, c.Method.Def);
                // `T x` receiving a `view U`: for the callee the whole value is content, for us it is a borrow.
                var formals = new List<Ty>();
                if (Signature.ThisTy(c.Method.Def) is { } self) formals.Add(self);
                formals.AddRange(c.Method.Def.Parameters.Select(Signature.ParamTy));
                for (int i = 0; i < formals.Count && i < held.Length; i++)
                    if (!Points(formals[i]) || formals[i].Bare.Kind == TyKind.Param) held[i].Inner = held[i].All;
                break;
            // What is read owns its parts, and a writer cannot keep what its interface shows as a plain parameter (BS1014).
            case RRaw { Name: "WriteShape" or "ReadShape" or "InvokeShape" }: return Held.None;
            case RRaw { Name: "ProxyShape" }: return held[0];
            case RRaw r:
                if (r.Name is "Put" or "Move")
                {
                    // What is written may be borrowed from: remember it in the place pointed at and, since raw memory
                    // belongs to the value whose method is running, in that value too.
                    var written = r.Name == "Put" ? held[1].All : held[1].Inner;
                    foreach (int id in held[0].Outer) if (_loans[id].Place is { } target) Store(target, written);
                    for (int i = 1; i <= _b.ParamCount; i++)
                        if (_b.Locals[i].Ty is { IsBorrow: true, Mut: true }) Store(new Place(i, [], _b.Locals[i].Ty), written);
                }
                s = ByTypes(args, v.Ty);
                // The value taken out no longer lives in the memory it came from.
                if (r.Name == "Take") s = s with { Returns = [.. s.Returns.Where(f => f.FromInner)] };
                break;
            case RInvoke:
                // A function never returns borrows of its own storage (checked where it is written), only of what it borrowed.
                s = ByTypes(args, v.Ty);
                s = s with { Returns = [.. s.Returns.Where(f => f.From != 0 || f.FromInner || v.Ty.Def?.Name == "Seq")] }; // an iterator reads its captures later
                break;
            case RCall { Method.Def: var def }:
                s = ByTypes(args, v.Ty);
                var allowed = Declared(def);
                s = new([.. s.Returns.Where(f => f.FromInner || allowed.Return(f.From))], [.. s.Stores.Where(f => f.FromInner || allowed.Store(f.From, f.To))]);
                break;
            case RNative { Name: "$clone" }:
                // A clone owns everything except the borrows the original already held.
                s = ByTypes(args, v.Ty);
                s = s with { Returns = [.. s.Returns.Where(f => f.FromInner)] };
                break;
            default: s = ByTypes(args, v.Ty); break;
        }
        if (v is RCall called) Escaping(called, held);
        foreach (var (from, inner, to) in s.Stores)
            if (from < held.Length && to < held.Length && ops[to].Place is { } p && (ops[to].Use == Use.RefMut ? p.Ty : ops[to].Ty.Bare).HoldsViews)
            {
                var loans = inner ? held[from].Inner : held[from].Outer;
                if (loans.Count > 0) { BorrowsItself(p, loans); Store(p, loans); }
            }
        var r2 = Held.None;
        if (!v.Ty.HoldsViews) return r2;
        foreach (var f in s.Returns)
        {
            if (f.From >= held.Length) continue;
            var x = f.FromInner ? held[f.From].Inner : held[f.From].Outer;
            // A value passed by move has no outer borrow; what it holds is all there is.
            if (f.ToInner || !Points(v.Ty)) r2.Inner = r2.Inner.Union(x); else r2.Outer = r2.Outer.Union(x);
        }
        // An iterator keeps its services until the last item.
        if (v is RCall lazy && lazy.Method.Def.IsIterator()) for (int i = lazy.Args.Length; i < held.Length; i++) r2.Inner = r2.Inner.Union(held[i].All);
        return r2;
    }

    /// <summary>`[Owned]` parameter: native code may keep the argument after everything around the call is gone.</summary>
    private void Escaping(RCall c, Held[] held)
    {
        int self = Signature.ThisTy(c.Method.Def) is null ? 0 : 1;
        for (int i = 0; i < c.Method.Def.Parameters.Length; i++)
        {
            if (i + self >= held.Length || !c.Method.Def.Parameters[i].HasAttribute("OwnedAttribute")) continue;
            foreach (int id in held[i + self].All)
            {
                var loan = _loans[id];
                if (loan.Param >= 0 && _b.Locals[loan.Param + 1].Symbol?.HasAttribute("OwnedAttribute") == true) continue;
                // Callbacks may keep the .NET runtime: they stop working when it ends.
                if ((loan.Param >= 0 ? _b.Locals[loan.Param + 1].Ty : loan.Place?.Ty)?.Bare.Def?.HasAttribute("OwnedAttribute") == true) continue;
                Report("BS1006", _stmt?.At, null, loan.Param >= 0 ? _b.Locals[loan.Param + 1].Name : loan.Place is { } p ? Name(p) : "a parameter");
                break;
            }
        }
    }

    private void Drop(SDrop d)
    {
        var path = Path(d.Place);
        if (_s.Moved.ContainsKey(path)) return;
        Ends(d.Place);
        if (RunsUserCode(d.Place.Ty)) Read(d.Place, dropping: true); // the parts that moved out are not dropped here
    }

    private void Dead(int l)
    {
        Ends(new Place(l, [], _b.Locals[l].Ty));
        KillLoans(l);
        _s.Held[l] = Held.None;
        _s.Moved = _s.Moved.RemoveRange(_s.Moved.Keys.Where(k => Overlap(k, l.ToString())));
    }

    private void TooShort(Loan loan, bool returned)
    {
        if (returned && _b.Method is { MethodKind: MethodKind.PropertyGet } g && Getters.DeclaredBy(g) is { } first) Report("BS1016", loan.At, null, first.ToDisplayString());
        else Report("BS1006", loan.At, null, Name(loan.Place!));
    }

    /// <summary>The storage goes away: nobody alive may still borrow it.</summary>
    private void Ends(Place p)
    {
        if (!_reporting) return;
        var path = Path(p);
        foreach (var (loan, holder) in Active(p.Local))
            if (IsPrefix(path, loan.Path) && !ThroughBorrow(loan.Place!))
            {
                TooShort(loan, holder == 0);
                return;
            }
    }

    private void KillLoans(int l)
    {
        bool Rooted(int id) => _loans[id].Place is { } p && p.Local == l && !ThroughBorrow(p);
        for (int i = 0; i < _s.Held.Length; i++)
        {
            var h = _s.Held[i];
            if (h.Outer.Any(Rooted) || h.Inner.Any(Rooted)) _s.Held[i] = new Held { Outer = [.. h.Outer.Where(x => !Rooted(x))], Inner = [.. h.Inner.Where(x => !Rooted(x))] };
        }
    }

    private void Return()
    {
        foreach (int id in _s.Held[0].Outer) Leaves(_loans[id], false);
        foreach (int id in _s.Held[0].Inner) Leaves(_loans[id], true);
        void Leaves(Loan l, bool toInner)
        {
            if (_b.IsClosure && l is { Param: 0, Inner: false }) Report("BS1006", _returnAt, null, "a captured value");
            else if (l.Param >= 0) _returns.Add(new(l.Param, l.Inner, toInner));
            else if (l.Place is { Static: null } p && !ThroughBorrow(p))
                TooShort(l, true);
        }
    }

    // ---- operands ----

    private Held Operand(Operand o, bool returnRef)
    {
        if (o.Place is not { } p) return Held.None;
        int index = _operand++;
        var root = p.Static is null ? _s.Held[p.Local] : Held.None;
        if (_reporting && p.Static is null && o.Use != Use.Move && p.Ty.Bare.Kind == TyKind.Delegate) NotInTask(p, root);
        switch (o.Use)
        {
            case Use.Copy:
                Read(p);
                return !p.Ty.HoldsViews ? Held.None : p.IsLocal ? root : Inside(p, root);
            case Use.Move:
                bool leaves = Movable(p);
                Read(p);
                foreach (var (loan, holder) in Active(p.Static is null ? p.Local : -1))
                    if (Overlap(loan.Path, Path(p)) && holder != 0) { Report("BS1004", _stmt?.At, loan, Name(p), HolderName(holder, loan)); break; }
                if (leaves && p.Static is null && p.Projs.All(x => x.Kind is ProjKind.Field or ProjKind.Case or ProjKind.Capture or ProjKind.Deref)) { _s.Moved = _s.Moved.SetItem(Path(p), _stmt?.At); _names[Path(p)] = Name(p); }
                if (p.IsLocal && p.Static is null) _s.Held[p.Local] = Held.None; // the borrows go with the value
                return !p.Ty.HoldsViews ? Held.None : p.IsLocal ? root : Inside(p, root);
            case Use.Share or Use.RefShare:
                Read(p);
                return Borrow(p, false, index, root, o.Use == Use.Share && p.Ty.Kind == TyKind.View);
            case Use.Mut or Use.RefMut:
                if (!returnRef) Mutable(p, o.Use == Use.Mut);
                Read(p, writing: true);
                if (o.Use == Use.Mut && p is { Static: null, Ty.Kind: TyKind.View })
                {
                    // Lent again: what comes out may borrow what the first borrow points at, and the object is changing meanwhile.
                    var at = p.With(new(ProjKind.Deref, "*", 0, p.Ty.Elem!));
                    return new Held { Outer = (p.IsLocal ? root.Outer : root.Inner).Add(LoanId(at, !returnRef, index)), Inner = root.Inner };
                }
                return Borrow(p, !returnRef, index, root, false);
        }
        return Held.None;
    }

    /// <summary>A function that changes its captures belongs to the task that is running it.</summary>
    private void NotInTask(Place p, Held held)
    {
        if (_b.Locals[p.Local].Symbol is IParameterSymbol q && q.HasAttribute("ConcurrentAttribute")) return;
        foreach (int l in _live)
        {
            if (l == p.Local || !RunsUserCode(_b.Locals[l].Ty)) continue;
            var loans = _s.Held[l].All;
            foreach (int id in held.All)
                if ((_loans[id].Mut || _loans[id].Param >= 0) && loans.Contains(id)) { Report("BS1004", _stmt?.At, _loans[id], Name(p), HolderName(l, _loans[id])); return; }
        }
    }

    /// <summary>Loans of a borrowing value copied out of a bigger one.</summary>
    private static Held Inside(Place p, Held root) => p.Ty.Kind == TyKind.Pointer ? root // memory of the owner: as good as a borrow of it
        : p.Ty.IsBorrow ? new Held { Outer = root.Inner, Inner = root.Inner } : new Held { Outer = [], Inner = root.Inner };

    private Held Borrow(Place p, bool mut, int index, Held root, bool copyOfView)
    {
        if (p.Static != null) return Held.None;
        if (copyOfView) return p.IsLocal ? root : Inside(p, root);
        int id = LoanId(p, mut, index);
        if (!ThroughBorrow(p)) return new Held { Outer = [id], Inner = root.Inner };
        // Reborrow: also bounded by whatever the reference we came through is bounded by.
        bool crossesField = false;
        var t = _b.Locals[p.Local].Ty;
        bool first = true;
        foreach (var x in p.Projs)
        {
            if (!first && t.IsBorrow) crossesField = true;
            if (!t.IsBorrow || x.Kind != ProjKind.Deref) first = false;
            t = x.Ty;
        }
        var through = crossesField ? root.Inner : root.Outer;
        // Behind a `mut` borrow the value can still change here, so this borrow counts too.
        return new Held { Outer = mut || Changes(p) ? through.Add(id) : through, Inner = root.Inner };
    }

    private bool Changes(Place p)
    {
        var t = _b.Locals[p.Local].Ty;
        bool any = false;
        foreach (var x in p.Projs)
        {
            if (t.IsBorrow && x.Kind != ProjKind.Capture) { if (!t.Mut) return false; any = true; }
            t = x.Ty;
        }
        return any;
    }

    private int LoanId(Place p, bool mut, int index)
    {
        if (_loanIds.TryGetValue((_stmt!, index), out int id)) return id;
        _loans.Add(new Loan(_loans.Count, Path(p), p, mut, _stmt!.At, -1, false));
        return _loanIds[(_stmt!, index)] = _loans.Count - 1;
    }

    /// <summary>The place lies behind a reference, a view or a raw pointer, so it is not this function's storage.</summary>
    private bool ThroughBorrow(Place p)
    {
        if (p.Static != null) return true;
        var t = _b.Locals[p.Local].Ty;
        foreach (var x in p.Projs)
        {
            if (t.IsBorrow || t.Kind == TyKind.Pointer) return true;
            t = x.Ty;
        }
        return false;
    }

    // ---- rules ----

    /// <summary>Live loans rooted at a local, with who holds them.</summary>
    private IEnumerable<(Loan Loan, int Holder)> Active(int local)
    {
        foreach (int l in _live)
        {
            var h = _s.Held[l];
            foreach (int id in h.Outer) if (_loans[id].Place?.Local == local && _loans[id].Place!.Static is null) yield return (_loans[id], l);
            foreach (int id in h.Inner) if (_loans[id].Place?.Local == local && _loans[id].Place!.Static is null) yield return (_loans[id], l);
        }
    }

    private readonly Dictionary<string, string> _names = [];

    private void Read(Place p, bool writing = false, bool dropping = false)
    {
        if (!_reporting || p.Static != null) return;
        var path = Path(p);
        if (!dropping)
            foreach (var (k, at) in _s.Moved)
                if (Overlap(k, path)) { ReportMoved(p, at); return; }
        foreach (var (loan, holder) in Active(p.Local))
        {
            if (holder == p.Local || !(writing || loan.Mut) || !Overlap(loan.Path, path)) continue;
            Report(writing ? "BS1004" : "BS1005", _stmt?.At, loan, Name(p), HolderName(holder, loan));
            return;
        }
    }

    private void Write(Place p)
    {
        if (!_reporting || p.Static != null) return;
        var path = Path(p);
        foreach (var (loan, holder) in Active(p.Local))
            if (holder != p.Local && Overlap(loan.Path, path)) { Report("BS1004", _stmt?.At, loan, Name(p), HolderName(holder, loan)); return; }
    }

    /// <summary>Two arguments of one call may not alias when one of them is `mut`.</summary>
    private void Exclusive(List<Operand> ops)
    {
        if (!_reporting) return;
        for (int i = 0; i < ops.Count; i++)
        {
            if (ops[i] is not { Use: Use.Mut or Use.RefMut, Place: { Static: null } p }) continue;
            for (int j = 0; j < ops.Count; j++)
            {
                if (i == j || ops[j].Place is not { Static: null } q || ops[j].Use is Use.Const or Use.Copy) continue;
                if (j < i && ops[j].Use is Use.Mut or Use.RefMut) continue;
                if (Overlap(Path(p), Path(q))) { Report("BS1008", _stmt?.At, null, Name(p)); return; }
            }
        }
    }

    private void Mutable(Place p, bool asObject)
    {
        if (!_reporting || p.Static != null) return;
        var t = _b.Locals[p.Local].Ty;
        bool ok = true;
        foreach (var x in p.Projs)
        {
            if (t.Kind == TyKind.Pointer) ok = true;
            else if (t.IsBorrow && x.Kind != ProjKind.Capture) ok &= t.Mut;
            t = x.Ty;
        }
        if (asObject && t.Kind == TyKind.View) ok &= t.Mut;
        if (!ok) Report("BS1002", _stmt?.At, null, Name(p));
    }

    /// <returns>Whether the value may leave this place.</returns>
    private bool Movable(Place p)
    {
        if (p.Static != null) { Report("BS1003", _stmt?.At, null, Written(p)); return false; }
        var t = _b.Locals[p.Local].Ty;
        foreach (var x in p.Projs)
        {
            if (x.Kind == ProjKind.Capture && _b.Once && !x.Ty.IsBorrow) { t = x.Ty; continue; }
            // A parameter lent as `mut` may be empty for a while: `Refilled` checks that it has a value again at the end.
            if (t.IsBorrow && !(t.Mut && p.Local > 0 && p.Local <= _b.ParamCount && !p.Projs.Any(y => y.Kind == ProjKind.Capture))) { Report("BS1003", _stmt?.At, null, Written(p)); return false; }
            if (t.Kind == TyKind.Pointer) return true;
            if (x.Kind == ProjKind.Index) { Report("BS1010", _stmt?.At, null, Name(new Place(p.Local, p.Projs[..p.Projs.IndexOf(x)], t))); return false; }
            t = x.Ty;
        }
        return true;
    }

    /// <summary>What was moved out of something lent as `mut` has to be there again when the function gives it back.</summary>
    private void Refilled()
    {
        if (!_reporting) return;
        foreach (var (k, at) in _s.Moved)
        {
            int l = int.Parse(k.Split('.')[0]);
            if (l > 0 && l <= _b.ParamCount && _b.Locals[l].Ty.IsBorrow && !k.Contains(".^")) Report("BS1019", at, null, at is null ? "this" : _names.GetValueOrDefault(k, "this"));
        }
    }

    // ---- names and messages ----

    private static string Path(Place p)
    {
        var sb = new System.Text.StringBuilder(p.Static is null ? p.Local.ToString() : "s");
        foreach (var x in p.Projs)
            sb.Append(x.Kind switch { ProjKind.Field => "." + x.Name, ProjKind.Deref => ".*", ProjKind.Index => ".[]", ProjKind.Case => ".#" + x.Index, _ => ".^" + x.Index });
        return sb.ToString();
    }

    private static bool IsPrefix(string a, string b) => b.StartsWith(a, StringComparison.Ordinal) && (b.Length == a.Length || b[a.Length] == '.');
    private static bool Overlap(string a, string b) => IsPrefix(a, b) || IsPrefix(b, a);

    private string Name(Place p)
    {
        if (p.Static != null) return p.Static.Name;
        var l = _b.Locals[p.Local];
        if (l.Name == "$frame") return "the function written here";
        var s = l.Kind == LocalKind.Temp ? "" : l.Name;
        foreach (var x in p.Projs)
            switch (x.Kind)
            {
                case ProjKind.Field: var f = x.Name[2..]; if (x.Name.StartsWith("p_")) { f = f[..f.LastIndexOf('_')]; if (s == "this") s = ""; } s += (s == "" ? "" : ".") + f; break;
                case ProjKind.Index: s += "[...]"; break;
                case ProjKind.Capture: s = _b.Captures[x.Index].Symbol is INamedTypeSymbol ? "this" : _b.Captures[x.Index].Symbol.Name; break;
            }
        return s == "" ? "this temporary value" : s;
    }

    private string HolderName(int l, Loan loan) => _b.Locals[l] is { Kind: LocalKind.Var or LocalKind.Param } x ? $"`{x.Name}`" : l == 0 ? "the return value"
        : loan.At?.Where() is { SourceTree: { } tree } at && tree.GetText().ToString(at.SourceSpan).StartsWith("fork") ? $"the task forked on line {at.GetLineSpan().StartLinePosition.Line + 1}" : "a later use";

    /// <summary>The name of a place that is being moved, or what the program wrote after `move` when it has none.</summary>
    private string Written(Place p)
        => _stmt?.At is CheckedExpressionSyntax { Keyword.Text: "move" } m && p.Local > _b.ParamCount && _b.Locals[p.Local].Kind == LocalKind.Temp && m.Expression.ToString() is { Length: < 40 } text ? text : Name(p);

    private void ReportMoved(Place p, SyntaxNode? at)
        => Report("BS1001", _stmt?.At, null, Name(p), at is null ? null : (at.Where(), "moved here"));

    private void Report(string id, SyntaxNode? at, Loan? loan, params object?[] args)
    {
        if (!_reporting || at is null) return;
        var notes = new List<(Location, string)>();
        if (loan?.At != null) notes.Add((loan.At.Where(), "borrowed here"));
        if (args is [_, (Location where, string text)]) { notes.Add((where, text)); args = args[..1]; }
        if (_reported.Add((id, at.SpanStart, args.FirstOrDefault()?.ToString() ?? ""))) _diags!.Add(Diag.Create(id, at.Where(), args) with { Notes = notes });
    }
}
