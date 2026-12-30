using System.Text;

namespace BSharp;

// Counted loops in optimised programs. Every index and every sum in `for (int j = a; j < n; j++) c[i * n + j] += ...` is checked, and a loop
// that may stop at any step cannot use vector instructions. These values move in a straight line with the counter, so when they are right for
// its first and for its last value, they are right for all between. The generator writes such a loop twice: a guard tries both ends, and
// chooses the copy without checks or, when an end fails, the usual one, which stops at the exact step where C# would.
public sealed partial class CGen
{
    private sealed partial class Body
    {
        private const int MaxLoopStatements = 80;

        private sealed class Loop
        {
            public required Block Header;
            /// <summary>Header first, then an order where a block comes after those that lead to it.</summary>
            public required List<Block> Blocks;
            public string Guard = "";
            /// <summary>Operations and casts that cannot fail.</summary>
            public readonly HashSet<Rvalue> Safe = new(ReferenceEqualityComparer.Instance);
            /// <summary>Indexes that cannot fail: statement, array, index variable.</summary>
            public readonly HashSet<(Stmt, string, int)> Indexes = [];
            /// <summary>Arrays and numbers of fields, read once before the loop.</summary>
            public readonly Dictionary<string, string> Hoisted = [];
        }

        private readonly Dictionary<Block, Loop> _loops = [];
        /// <summary>The copy without checks being written.</summary>
        private Loop? _fast;
        private Stmt? _statement;

        private string Label(Block from, Block to)
        {
            if (_fast != null && _fast.Blocks.Contains(to)) return $"F{to.Id}";
            return _loops.TryGetValue(to, out var l) && !l.Blocks.Contains(from) ? $"V{to.Id}" : $"B{to.Id}";
        }

        private void FindLoops(List<Block> reachable)
        {
            if (g._lines || body.IsIterator) return;
            HashSet<int>? escaped = null;
            foreach (var h in reachable)
                if (h.Term is TBranch { Cond.Place: { IsLocal: true } } && LoopAt(h, reachable) is { } l && Analyse(l, escaped ??= Escaped(reachable))) _loops[h] = l;
        }

        /// <summary>The blocks of an innermost loop that is entered only through its header.</summary>
        private static Loop? LoopAt(Block h, List<Block> reachable)
        {
            var into = new HashSet<Block>();
            var back = new Stack<Block>();
            var seen = new HashSet<Block>();
            var order = new List<Block>();
            var path = new HashSet<Block>();
            var body = ((TBranch)h.Term!).Then;
            bool cycle = false;
            // Blocks that reach the header, among those reached from the body.
            bool Visit(Block b)
            {
                if (b == h) return true;
                if (path.Contains(b)) { cycle = true; return false; }
                if (!seen.Add(b)) return into.Contains(b);
                path.Add(b);
                bool any = false;
                foreach (var s in b.Successors) any |= Visit(s);
                path.Remove(b);
                if (any) { into.Add(b); order.Add(b); }
                return any;
            }
            if (reachable.Count > 400 || !Visit(body) || cycle) return null;
            order.Add(h);
            order.Reverse();
            into.Add(h);
            if (into.Contains(((TBranch)h.Term!).Else) || order.Sum(b => b.Stmts.Count) > MaxLoopStatements) return null;
            if (reachable.Any(b => !into.Contains(b) && b.Successors.Any(s => s != h && into.Contains(s)))) return null;
            return new Loop { Header = h, Blocks = order };
        }

        /// <summary>The variable that a write to the place changes, or -1 when it changes something the variable points to.</summary>
        private int Written(Place p)
        {
            if (p.Static != null) return -1;
            var cur = T(body.Locals[p.Local].Ty);
            foreach (var x in p.Projs)
            {
                if (x.Kind is ProjKind.Deref or ProjKind.Index or ProjKind.Capture || cur.Bare.IsObject) return -1;
                cur = T(x.Ty);
            }
            return p.Local;
        }

        /// <summary>Variables that something may change through their address.</summary>
        private HashSet<int> Escaped(List<Block> blocks)
        {
            var r = new HashSet<int>();
            foreach (var b in blocks)
                foreach (var s in b.Stmts)
                    if (s is SAssign a)
                    {
                        foreach (var o in Checker.Operands(a.Value)) if (o.Use is Use.RefMut or Use.Mut && o.Place is { } p) r.Add(Written(p));
                        if (a.Value is RClosure { Frame: { } f }) r.Add(Written(f));
                    }
            return r;
        }

        private bool Analyse(Loop l, HashSet<int> escaped)
        {
            var writes = new Dictionary<int, int>();
            bool quiet = true; // nothing in the loop writes to fields, except numbers inside arrays
            foreach (var b in l.Blocks)
                foreach (var s in b.Stmts)
                {
                    int w = s switch { SAssign { To: { } p } => Written(p), SDrop d when T(d.Place.Ty).NeedsDrop => Written(d.Place), _ => -1 };
                    if (w >= 0) writes[w] = writes.GetValueOrDefault(w) + 1;
                    if (s is SDrop x && T(x.Place.Ty).NeedsDrop) quiet = false;
                    if (s is not SAssign a) continue;
                    if (a.Value is RClosure) return false;
                    if (a.Value is RCall or RInvoke or RNative or RRaw or RNew or RMethodGroup or RBox) quiet = false;
                    if (w < 0 && a.To is { } to && !(to.Projs is [.., { Kind: ProjKind.Index }] && T(to.Ty).Kind is TyKind.Int or TyKind.Float or TyKind.Bool or TyKind.Char)) quiet = false;
                    foreach (var o in Checker.Operands(a.Value))
                        if (o.Use == Use.Move && Written(o.Place!) is >= 0 and var m) writes[m] = writes.GetValueOrDefault(m) + 1;
                }
            bool Invariant(int v) => v >= 0 && !writes.ContainsKey(v) && !escaped.Contains(v);

            // The counter: `i < n` in the header, and `i = i + step` as the last thing before going back there.
            if (l.Header.Stmts.OfType<SAssign>().LastOrDefault(s => s.To is { IsLocal: true } p && p.Local == ((TBranch)l.Header.Term!).Cond.Place!.Local) is not { Value: RBin { Op: "<" or "<=" or ">" or ">=" } test }
                || test.A is not { Use: not Use.Const, Place: { IsLocal: true, Local: var i } } || T(test.OperandTy) is not { Kind: TyKind.Int, Bits: >= 32 } ty
                || escaped.Contains(i) || writes.GetValueOrDefault(i) != 1 || T(body.Locals[i].Ty) != ty) return false;
            Block? last = null;
            foreach (var b in l.Blocks) if (b.Successors.Contains(l.Header)) { if (last != null) return false; last = b; }
            if (last is not { Term: TGoto } || last.Stmts.OfType<SAssign>().LastOrDefault() is not { To: { IsLocal: true } step, Value: RUse { Value: { Use: Use.Copy, Place: { IsLocal: true, Local: var next } } } } || step.Local != i) return false;
            bool up = test.Op[0] == '<';
            if (writes.GetValueOrDefault(next) != 1 || last.Stmts.OfType<SAssign>().FirstOrDefault(s => s.To is { IsLocal: true } p && p.Local == next) is not { Value: RBin { Op: "+" or "-" } move }
                || move.A.Place is not { IsLocal: true } from || from.Local != i || move.B is not { Use: Use.Const, Value: { } by } || !long.TryParse(by.ToString(), out var stepBy) || stepBy <= 0 || move.Op == "+" != up) return false;

            var once = new StringBuilder();
            var ends = new[] { new StringBuilder(), new StringBuilder() };
            var known = new Dictionary<int, (string Name, bool Moves, Block At)> { [i] = ("i", true, l.Header) };
            int names = 0;

            bool Reaches(Block def, Block use)
            {
                if (def == use || def == l.Header) return true;
                var seen = new HashSet<Block> { l.Header, def };
                var todo = new Stack<Block>([((TBranch)l.Header.Term!).Then]);
                while (todo.TryPop(out var b))
                {
                    if (!l.Blocks.Contains(b) || !seen.Add(b)) continue;
                    if (b == use) return false;
                    foreach (var s in b.Successors) todo.Push(s);
                }
                return true;
            }
            // A field of `this`, or inside a variable, that stays the same while the loop runs.
            string? Hoist(Place p)
            {
                if (!quiet || p.Static != null || !Invariant(p.Local) || p.IsLocal) return null;
                var cur = T(body.Locals[p.Local].Ty);
                foreach (var x in p.Projs)
                {
                    if (x.Kind == ProjKind.Field ? cur.Bare.IsObject && (p.Local != 1 || body.IsClosure || body.Method is null or { IsStatic: true }) : x.Kind != ProjKind.Deref || cur.Kind != TyKind.Ref) return null;
                    cur = T(x.Ty);
                }
                var at = At(p);
                if (l.Hoisted.TryGetValue(at, out var name)) return name;
                l.Hoisted[at] = name = "h" + _tmp++;
                _decls.Append($"  {C(p.Ty)} {name};\n");
                once.Append($"  {name} = {at};\n");
                return name;
            }
            (string Name, bool Moves)? Number(Operand o, Block at)
            {
                if (T(o.Ty).Bare.Kind != TyKind.Int) return null;
                if (o.Use == Use.Const) return (Literal(o.Value, T(o.Ty)), false);
                if (o.Use is not (Use.Copy or Use.Share)) return null;
                if (!o.Place!.IsLocal) return Hoist(o.Place) is { } h ? (h, false) : null;
                if (known.TryGetValue(o.Place.Local, out var k)) return Reaches(k.At, at) ? (k.Name, k.Moves) : null;
                return Invariant(o.Place.Local) ? ("l" + o.Place.Local, false) : null;
            }
            string? Array(Place p)
            {
                if (T(p.Ty).Bare.Kind != TyKind.Array) return null;
                return p.IsLocal ? Invariant(p.Local) ? "l" + p.Local : null : Hoist(p);
            }
            void Emit(bool moves, Func<string, string> code)
            {
                if (!moves) once.Append(code(""));
                else for (int e = 0; e < 2; e++) ends[e].Append(code(""));
            }
            void Define(SAssign s, Block at, bool moves, Func<string, string> code)
            {
                if (s.To is not { IsLocal: true } to || writes.GetValueOrDefault(to.Local) != 1 || escaped.Contains(to.Local)) return;
                var n = "n" + names++;
                Emit(moves, _ => $"  {C(to.Ty)} {n}; {code(n)}\n");
                known[to.Local] = (n, moves, at);
            }

            foreach (var b in l.Blocks)
                foreach (var s in b.Stmts)
                {
                    if (s is not SAssign a) continue;
                    foreach (var p in Checker.Operands(a.Value).Select(o => o.Place).Append(a.To).OfType<Place>())
                        for (int x = 0; x < p.Projs.Length; x++)
                            if (p.Projs[x] is { Kind: ProjKind.Index } ix && p.Static is null)
                            {
                                var array = new Place(p.Local, p.Projs[..x], x == 0 ? body.Locals[p.Local].Ty : p.Projs[x - 1].Ty);
                                var ity = body.Locals[ix.Index].Ty;
                                if (Number(Operand.Of(Use.Copy, new Place(ix.Index, [], ity)), b) is not { } n || Array(array) is not { } arr) continue;
                                if (l.Indexes.Add((s, At(array), ix.Index))) Emit(n.Moves, _ => $"  bad |= (uint64_t)(int64_t){n.Name} >= (uint64_t){arr}.len;\n");
                            }
                    if (s == last.Stmts.OfType<SAssign>().Last()) continue;
                    switch (a.Value)
                    {
                        case RUse u when Number(u.Value, b) is { } v: Define(a, b, v.Moves, n => $"{n} = {v.Name};"); break;
                        case RArrayLength len when Array(len.Array) is { } arr: Define(a, b, false, n => $"{n} = (int32_t){arr}.len;"); break;
                        case RCast { A: var from1 } c when T(c.Ty) is { Kind: TyKind.Int } && T(from1.Ty).Kind == TyKind.Int && Number(from1, b) is { } v:
                            Define(a, b, v.Moves, n => $"bad |= __builtin_add_overflow({v.Name}, 0, &{n});");
                            l.Safe.Add(c);
                            break;
                        case RBin { Op: "+" or "-" or "*" } r when T(r.OperandTy) is { Kind: TyKind.Int, Bits: >= 32 } t && T(r.Ty) == t && Number(r.A, b) is { } x && Number(r.B, b) is { } y && !(r.Op == "*" && x.Moves && y.Moves):
                            if (a.To is not { IsLocal: true } to || writes.GetValueOrDefault(to.Local) != 1) break;
                            Define(a, b, x.Moves || y.Moves, n => $"bad |= __builtin_{(r.Op == "+" ? "add" : r.Op == "-" ? "sub" : "mul")}_overflow({x.Name}, {y.Name}, &{n});");
                            l.Safe.Add(r);
                            break;
                    }
                }
            if (l.Indexes.Count == 0) return false;
            // The limit is the same at every step, and is read before the loop.
            if (Number(test.B, l.Header) is not { Moves: false } limit) return false;
            var c0 = g.C(ty);
            var end = test.Op.Length == 2 ? $"end = {limit.Name};" : $"bad |= __builtin_{(up ? "sub" : "add")}_overflow({limit.Name}, 1, &end);";
            l.Guard = $"V{l.Header.Id}:;\n{{ bool bad = false;\n{once}  {c0} end; {end}\n  bad |= !(l{i} {test.Op} {limit.Name});\n"
                + $"  {{ {c0} i = l{i};\n{ends[0]}  }}\n  {{ {c0} i = end;\n{ends[1]}  }}\n  if (!bad) goto F{l.Header.Id};\n}}\ngoto B{l.Header.Id};\n";
            return true;
        }
    }
}
