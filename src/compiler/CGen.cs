using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using Microsoft.CodeAnalysis;

namespace BSharp;

public sealed partial class CGen
{
    public readonly List<string> Errors = [];
    private readonly Func<IMethodSymbol, MirBody?> _bodies;
    private readonly List<Diag> _diags;
    private readonly bool _lines;
    private readonly Dictionary<MethodRef, string> _functions = [];
    private readonly List<StaticInit> _statics = [];
    private readonly HashSet<ISymbol> _staticTypes = new(SymbolEqualityComparer.Default);
    private readonly Dictionary<ISymbol, Ty> _staticFields = new(SymbolEqualityComparer.Default);

    /// <summary>C name and B# name of every generated function.</summary>
    public IEnumerable<(string C, string Name)> FunctionNames => _functions.Select(f => (f.Value, f.Key.Def.ToDisplayString(SymbolDisplayFormat.CSharpShortErrorMessageFormat)));

    public CGen(Func<IMethodSymbol, MirBody?> bodies, List<Diag> diags, bool lines) { _bodies = bodies; _diags = diags; _lines = lines; }

    // ---- program ----

    public string Program(IMethodSymbol main)
    {
        var f = Function(new MethodRef(main, []));
        Drain();
        bool args = main.Parameters.Length == 1;
        var sb = new StringBuilder("int main(int argc, char** argv) {\n  bs_start(argc, argv);\n  bs_statics_init();\n");
        if (args) sb.Append($"  {C(Ty.ArrayOf(Ty.String))} a = {{ (bs_str*)bs_args(), bs_arg_count() }};\n");
        var ret = Signature.ReturnTy(main);
        var call = $"{f}({(args ? "a" : "")})";
        sb.Append(ret == Ty.I32 ? $"  int r = {call};\n" : $"  {call};\n  int r = 0;\n");
        if (args) sb.Append($"  {Drop(Ty.ArrayOf(Ty.String), "&a")};\n");
        sb.Append("  bs_statics_drop();\n  return bs_finish(r);\n}\n");
        return Finish(sb.ToString());
    }

    private void Drain()
    {
        do while (_work.TryDequeue(out var a)) a();
        while (FindOverrides() | FillDynamic() || _work.Count > 0);
    }

    // ---- generic methods that types override ----

    private sealed record Choice(MethodRef Method, string Name, Dictionary<Ty, string> Cases);
    private readonly Dictionary<string, Choice> _choices = [];
    private readonly List<Ty> _described = [];

    /// <summary>
    /// A virtual or interface method with type parameters has no place in a table: there would be one for each set of types.
    /// Each set in use gets a function that chooses by the type of the object among all the types of the program.
    /// </summary>
    private string Chosen(MethodRef m)
    {
        var name = "any_" + Names.Safe(m.Def.ContainingType.Name + "_" + m.Def.Name) + "_" + Stamps.Of($"{Stamps.Key(m.Def)}<{string.Join(",", m.Args.Select(a => a.Stamp))}>", !Stamps.InLibrary(m.Def) || m.Args.Any(a => a.IsOwn));
        if (!_choices.ContainsKey(name))
        {
            _choices[name] = new(m, name, []);
            var (ret, ps) = Shape(m);
            _protos.Append($"static {C(ret)} {name}({string.Join(", ", ps.Skip(1).Select((p, i) => $"{C(p)} a{i}").Prepend("bs_obj* o"))});\n");
        }
        return name;
    }

    private bool FindOverrides()
    {
        foreach (var c in _choices.Values.ToList())
            foreach (var t in _described.ToList())
            {
                if (c.Cases.ContainsKey(t)) continue;
                var own = c.Method.Args.TakeLast(c.Method.Def.TypeParameters.Length);
                MethodRef? impl = null;
                if (c.Method.Def.ContainingType.TypeKind == TypeKind.Interface)
                {
                    if (Implementation(t, Ty.Of(c.Method.Def.ContainingType).Subst(c.Method.Map), c.Method.Def) is { } i) impl = new(i.Def, [.. i.Args.SkipLast(i.Def.TypeParameters.Length), .. own]);
                }
                else if (t.IsObject)
                    for (var b = t; b != null && impl is null; b = b.BaseClass)
                        if (b.Def!.GetMembers(c.Method.Def.Name).OfType<IMethodSymbol>().FirstOrDefault(x => !x.IsAbstract && SymbolEqualityComparer.Default.Equals(RootOf(x), RootOf(c.Method.Def))) is { } x) impl = new(x, [.. b.Args, .. own]);
                c.Cases[t] = impl is null ? "" : Adapted(t.IsObject ? Function(impl) : BoxThunk(t, impl), impl, c.Method.Def, "bs_obj*");
            }
        return _work.Count > 0;
    }

    private static IMethodSymbol RootOf(IMethodSymbol m)
    {
        while (m.OverriddenMethod is { } o) m = o;
        return m.OriginalDefinition;
    }

    private void WriteChoices()
    {
        foreach (var c in _choices.Values)
        {
            var (ret, ps) = Shape(c.Method);
            var args = string.Join(", ", ps.Skip(1).Select((_, i) => "a" + i).Prepend("o"));
            // Types of the same class in the end call the same function: one test is enough only for one type, so all are listed.
            _code.Append($"static {C(ret)} {c.Name}({string.Join(", ", ps.Skip(1).Select((p, i) => $"{C(p)} a{i}").Prepend("bs_obj* o"))}) {{\n");
            foreach (var (t, f) in c.Cases.Where(x => x.Value != "").OrderBy(x => x.Key.Stamp))
                _code.Append($"  if (o->type == {TypeInfo(t)}) {(ret.Kind == TyKind.Void ? $"{{ {f}({args}); return; }}" : $"return {f}({args});")}\n");
            _code.Append("  __builtin_unreachable();\n}\n");
        }
    }


    private string Finish(string main)
    {
        var drops = _staticFields.Where(f => f.Value.NeedsDrop).Select(f => $"  {Drop(f.Value, "&s" + Stamps.Of(Stamps.Key(f.Key)))};\n").ToList();
        Drain();
        WriteChoices();
        foreach (var write in _late) write();
        var fields = string.Concat(_staticFields.Select(f => $"static {C(f.Value)} s{Stamps.Of(Stamps.Key(f.Key))}; // {f.Key.ToDisplayString()}\n"));
        var layouts = Layouts();
        var text = "#include \"bsrt.h\"\n" + layouts + _protos + fields + _data + _code;
        return text + $"static void bs_statics_init(void) {{\n{string.Concat(StaticOrder(text).Select(s => $"  {s}();\n"))}}}\nstatic void bs_statics_drop(void) {{\n{string.Concat(drops)}}}\n" + main;
    }

    /// <summary>`new T()` for one type.</summary>
    private string Make(Ty t) => Fn("make", t, C(t) + " $(void)", () =>
    {
        var ctor = t.Def?.InstanceConstructors.FirstOrDefault(c => c.Parameters.IsEmpty);
        bool calls = t.Kind is TyKind.Class or TyKind.Struct && ctor != null && !(ctor.IsImplicitlyDeclared && (!t.IsObject || _bodies(ctor.OriginalDefinition) is null));
        if (calls && Signature.Needs(ctor!.OriginalDefinition) is [var service, ..]) Errors.Add($"`new T()` cannot make `{t}`: its constructor needs service `{service}`");
        return $"  {C(t)} r = {(t.Kind == TyKind.Class ? $"bs_new({TypeInfo(t)})" : Body.Zero(t))};\n" + (calls ? $"  {Function(new MethodRef(ctor!.OriginalDefinition, t.Args))}({(t.IsObject ? "r" : "&r")});\n" : "") + "  return r;\n";
    });

    // ---- functions ----

    private static (Ty Ret, List<Ty> Params) Shape(MethodRef m)
    {
        var map = m.Map;
        var ps = new List<Ty>();
        if (Signature.ThisTy(m.Def) is { } t) ps.Add(t.Subst(map));
        ps.AddRange(m.Def.Parameters.Select(p => Signature.ParamTy(p).Subst(map)));
        ps.AddRange(Signature.Needs(m.Def).Select(n => n.Subst(map)));
        return (Signature.ReturnTy(m.Def).Subst(map), ps);
    }

    /// <summary>
    /// A method that needs fewer services than the declaration it stands for: who calls through the declaration passes all of those.
    /// `target` is the function to call, `first` what it takes before the services.
    /// </summary>
    private string Adapted(string target, MethodRef impl, IMethodSymbol declared, string? self = null)
    {
        if (Picks(impl.Def, declared) is not { } picks) return target;
        var name = "ad_" + target;
        if (!_made.Add(name)) return name;
        var (ret, ps) = Shape(impl);
        var own = ps.Take(ps.Count - picks.Count).Select((p, i) => i == 0 && self != null ? self : C(p)).ToList();
        var all = own.Select((p, i) => $"{p} a{i}").Concat(Signature.Needs(declared).Select((n, i) => $"{C(n)} s{i}")).DefaultIfEmpty("void");
        var head = $"static {C(ret)} {name}({string.Join(", ", all)})";
        _protos.Append(head + ";\n");
        _code.Append($"{head} {{ {(ret.Kind == TyKind.Void ? "" : "return ")}{target}({string.Join(", ", own.Select((_, i) => "a" + i).Concat(picks.Select(i => "s" + i)))}); }}\n");
        return name;
    }

    /// <summary>Which of the services of the declaration the method takes; null when both take the same.</summary>
    private static List<int>? Picks(IMethodSymbol impl, IMethodSymbol declared)
    {
        var all = Signature.Needs(declared.OriginalDefinition);
        var some = Signature.Needs(impl.OriginalDefinition);
        if (all.Length == some.Length) return null;
        return [.. some.Select(n => all.IndexOf(n)).Where(i => i >= 0)];
    }

    public string Function(MethodRef m)
    {
        if (_functions.TryGetValue(m, out var name)) return name;
        name = Names.Safe((m.Def.ContainingType?.Name ?? "") + "_" + m.Def.Name) + "_" + Stamps.Of($"{Stamps.Key(m.Def)}<{string.Join(",", m.Args.Select(a => a.Stamp))}>", !Stamps.InLibrary(m.Def) || m.Args.Any(a => a.IsOwn));
        _functions[m] = name;
        var (ret, ps) = Shape(m);
        int needs = Signature.Needs(m.Def).Length;
        var head = $"{C(ret)} {name}({(ps.Count == 0 ? "void" : string.Join(", ", ps.Select((p, i) => i < ps.Count - needs ? $"{C(p)} l{i + 1}" : $"{C(p)} svc{i - (ps.Count - needs)}")))})";
        _protos.Append($"static {head};\n");
        _work.Enqueue(() =>
        {
            var body = _bodies(m.Def);
            if (body is null) { Errors.Add($"`{m.Def.ToDisplayString()}` has no body"); _code.Append($"static {head} {{ __builtin_trap(); }}\n"); return; }
            if (body.IsIterator) new Body(this, body, m.Map, name).WriteIterator(head, ret);
            else new Body(this, body, m.Map, name).Write(head);
        });
        return name;
    }

    private readonly Dictionary<MirBody, bool> _endless = [];

    /// <summary>Whether every way through the body ends the program, as in a function that only builds the message of a failure.</summary>
    private bool NeverReturns(MirBody body)
    {
        if (_endless.TryGetValue(body, out var known)) return known;
        _endless[body] = false; // for one that calls itself
        if (body.IsIterator || body.Blocks.Count == 0) return false;
        var seen = new HashSet<Block> { body.Blocks[0] };
        var todo = new Stack<Block>(seen);
        while (todo.TryPop(out var b))
        {
            if (b.Stmts.Any(Ends)) continue;
            if (b.Term is TReturn or null) return false;
            foreach (var s in b.Successors) if (seen.Add(s)) todo.Push(s);
        }
        return _endless[body] = true;

        bool Ends(Stmt s) => s is SAssign { Value: var v } && (v is RNative { Name: "bs_panic" } || v is RCall { Kind: CallKind.Direct } c && _bodies(c.Method.Def) is { } callee && NeverReturns(callee));
    }

    private string Static(IFieldSymbol f)
    {
        if (_staticFields.TryAdd(f, Ty.Of(f.Type)))
        {
            C(Ty.Of(f.Type));
            UseStatics(f.ContainingType);
            if (f.ContainingAssembly.Name != "bsharp.core" && Ty.Of(f.Type).WhyNotShareable() is { } why) _diags.Add(Diag.Create("BS6002", f.Locations[0], f.Name, why));
        }
        return "s" + Stamps.Of(Stamps.Key(f), !Stamps.InLibrary(f));
    }

    private void UseStatics(INamedTypeSymbol type)
    {
        type = type.OriginalDefinition;
        if (!_staticTypes.Add(type)) return;
        foreach (var (field, body) in Lowering.LowerStatics(type, _diags))
        {
            var name = "statics_" + Stamps.Of(field is null ? Stamps.Key(type) : Stamps.Key(field), !Stamps.InLibrary(type));
            _statics.Add(new(type, field, name, field != null && body.Blocks.SelectMany(b => b.Stmts).OfType<SAssign>().SelectMany(a => Checker.Operands(a.Value).Select(o => o.Place).Concat(Checker.Reads(a.Value)))
                .Any(p => SymbolEqualityComparer.Default.Equals(p?.Static, field))));
            _protos.Append($"static void {name}(void);\n");
            _work.Enqueue(() => new Body(this, body, TyMap.Empty, name).Write($"void {name}(void)"));
        }
    }

    /// <summary>Gives a static its first value. Field is null for a static constructor.</summary>
    private sealed record StaticInit(INamedTypeSymbol Type, IFieldSymbol? Field, string Name, bool ReadsItself);

    /// <summary>
    /// Statics get their values in the order they are written, except that one always comes after those that its initializer reads,
    /// itself or through the functions it calls.
    /// </summary>
    private List<string> StaticOrder(string text)
    {
        var left = _statics.OrderBy(s => s.Type.ContainingAssembly.Name == "bsharp.core" ? 0 : 1)
            .ThenBy(s => s.Type.DeclaringSyntaxReferences[0].SyntaxTree.FilePath, StringComparer.Ordinal).ThenBy(s => s.Type.DeclaringSyntaxReferences[0].Span.Start).ToList();
        if (left.All(s => s.Type.ContainingAssembly.Name == "bsharp.core")) return [.. left.Select(s => s.Name)];

        var uses = Shards.Uses(text);
        // The one that gives each static its value: its initializer or, without one, the static constructor of the type.
        var makers = new Dictionary<string, StaticInit>();
        foreach (var f in _staticFields.Keys)
            if (left.Find(s => SymbolEqualityComparer.Default.Equals(s.Field, f)) is { } own) makers["s" + Stamps.Of(Stamps.Key(f))] = own;
            else if (left.Find(s => s.Field is null && SymbolEqualityComparer.Default.Equals(s.Type, f.ContainingType.OriginalDefinition)) is { } all) makers["s" + Stamps.Of(Stamps.Key(f))] = all;
        // Through a table, the program may reach a method without ever calling it: that decides the order, but it is no error.
        var surely = left.ToDictionary(s => s, s => Reach(s, false));
        var maybe = left.ToDictionary(s => s, s => Reach(s, true));
        var order = new List<string>();
        while (left.Count > 0)
        {
            var next = left.Find(s => !s.ReadsItself && maybe[s].All(d => d == s && !surely[s].Contains(s) || !left.Contains(d) || maybe[d].Contains(s) && !surely[s].Contains(d)));
            if (next is null)
            {
                var stuck = left.Find(s => s.ReadsItself || surely[s].Contains(s)) ?? left[0];
                ISymbol shown = stuck.Field is { } f ? f.AssociatedSymbol ?? f : stuck.Type;
                _diags.Add(Diag.Create("BS4004", shown.Locations[0], shown.Name));
                return [];
            }
            left.Remove(next);
            order.Add(next.Name);
        }
        return order;

        HashSet<StaticInit> Reach(StaticInit from, bool tables)
        {
            var found = new HashSet<StaticInit>();
            var seen = new HashSet<string> { from.Name };
            var work = new Stack<string>([from.Name]);
            while (work.TryPop(out var n))
            {
                if (!uses.TryGetValue(n, out var u) || u.Table && !tables) continue;
                foreach (var x in u.Names)
                {
                    if (makers.TryGetValue(x, out var by))
                    {
                        // What gives the value names the static too, to write it.
                        if (by.Name != n && !(by == from && from.Field is null)) found.Add(by);
                        if (seen.Add(by.Name)) work.Push(by.Name);
                    }
                    else if (seen.Add(x)) work.Push(x);
                }
            }
            return found;
        }
    }

    // ---- bodies ----

    private sealed partial class Body(CGen g, MirBody body, TyMap map, string name)
    {
        private readonly StringBuilder _sb = new();
        // Frames of borrowed closures: one per creation site, reused by every iteration of a loop.
        private readonly StringBuilder _decls = new();
        private int _tmp;
        private readonly Dictionary<MirBody, string> _closures = [];

        private Ty T(Ty t) => t.Subst(map);

        /// <summary>A body with type parameters cannot make the default of a type that has none. The library says it with `[NeedsDefault]`.</summary>
        private void Defaults()
        {
            if (body.Method?.ContainingAssembly.Name == "bsharp.core") return;
            foreach (var (t, at) in body.Defaults)
                if (DefaultValues.Broken(T(t)) is { } broken && !(at is Microsoft.CodeAnalysis.CSharp.Syntax.BaseObjectCreationExpressionSyntax && T(t).Def!.InstanceConstructors.Any(c => c.Parameters.IsEmpty && !c.IsImplicitlyDeclared))) g._diags.Add(Diag.Create("BS4003", at.GetLocation(), "this", broken));
        }
        private string C(Ty t) => g.C(T(t));

        public void Write(string head)
        {
            g._emitted.Add((name, body, map));
            Defaults();
            Position(BodySyntax());
            // Kept out of its callers, so that what they do when all is well stays small enough to be inlined.
            if (!g._lines && g.NeverReturns(body)) _sb.Append("__attribute__((cold, noinline)) ");
            _sb.Append("static ").Append(head).Append(" {\n");
            int declarations = _sb.Length;
            foreach (var l in body.Locals)
            {
                if (l.Kind == LocalKind.Param)
                {
                    if (l.Index > body.ParamCount)
                    {
                        int i = body.Needs.IndexOf(body.Needs.First(n => SymbolEqualityComparer.Default.Equals(n.Def, l.Symbol)));
                        _sb.Append($"  {C(l.Ty)} l{l.Index} = svc{i};\n");
                    }
                    continue;
                }
                if (l.Ty.Kind == TyKind.Void) continue;
                _sb.Append($"  {C(l.Ty)} l{l.Index} = {Zero(T(l.Ty))};{(l.Kind == LocalKind.Var ? $" /* {l.Name} */" : "")}\n");
            }
            Blocks();
            Position(BodySyntax(), true);
            _sb.Append("}\n").Insert(declarations, _decls);
            Finish();
        }

        /// <summary>
        /// Adds the function to the program. The C compiler adds one to the line at every line break,
        /// so what comes from one line of B# stays in one line of C.
        /// </summary>
        private void Finish()
        {
            if (!g._lines) { g._code.Append(_sb); return; }
            bool open = false;
            foreach (var l in _sb.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                bool directive = l[0] == '#';
                if (directive && open) g._code.Append('\n');
                g._code.Append(l).Append(directive ? '\n' : ' ');
                open = !directive;
            }
            g._code.Append("\n#line 1 \"<generated>\"\n");
        }

        private readonly List<TYield> _yields = [];

        /// <summary>
        /// An iterator becomes an object that keeps its variables, and a function that runs from one `yield` to the next. Called without a slot,
        /// that function leaves from where it stopped, freeing what is alive there.
        /// </summary>
        public void WriteIterator(string head, Ty seq)
        {
            g._emitted.Add((name + "_next", body, map));
            Defaults();
            var item = T(body.ReturnTy);
            var (frame, next) = ("struct fr_" + name, name + "_next");
            var locals = body.Locals.Where(l => l.Ty.Kind != TyKind.Void).ToList();
            foreach (var l in locals) C(l.Ty);
            g._protos.Append($"static bool {next}(bs_obj* self, {g.C(item)}* slot);\n");
            Blocks();
            Position(BodySyntax(), true);
            var entry = string.Concat(_yields.Select((y, i) => $"    case {i}: if (slot) goto B{y.Resume.Id}; else goto B{y.Abandon.Id};\n"));
            // Variables and closure frames live in the object, under the names the code already uses.
            var kept = _decls.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(d => d.Trim().TrimEnd(';')).Select(d => (Type: d[..d.LastIndexOf(' ')], Name: d[(d.LastIndexOf(' ') + 1)..]))
                .Concat(locals.Select(l => (Type: C(l.Ty), Name: "l" + l.Index))).ToList();
            g._data.Append($"{frame} {{ {g.ObjectStruct(seq)} base; int32_t state; {string.Concat(kept.Select(k => $"{k.Type} {k.Name}_; "))}}};\n");
            g._code.Append(string.Concat(kept.Select(k => $"#define {k.Name} (f->{k.Name}_)\n")))
                .Append($"static bool {next}(bs_obj* self, {g.C(item)}* slot) {{\n  {frame}* f = (void*)self;\n  switch (f->state) {{\n{entry}    default: return false;\n  }}\n");
            _sb.Append("}\n");
            Finish();
            g._code.Append(string.Concat(kept.Select(k => $"#undef {k.Name}\n")))
                .Append($"static void {name}_drop(bs_obj* o) {{ {next}(o, 0); {g.ObjectDrop(seq)}(o); }}\n");
            var slots = g.Slots(seq).Select(s => s.Impl is { } m ? "(void*)" + g.Function(m) : s.Root.Name == "Advance" ? "(void*)" + next : s.Root.Name == "ToString" ? "(void*)" + g.ObjectShow(seq) : "0");
            g._data.Append($"static void {name}_drop(bs_obj* o);\nconst bs_type it_{name} = {{ {CStr(seq.ToString())}, sizeof({frame}), {name}_drop, {g.TypeInfo(seq)}, 0, 0, {{ {string.Join(", ", slots)} }} }};\n");
            var init = locals.Where(l => l.Kind == LocalKind.Param).Select(l => l.Index <= body.ParamCount ? $" f->l{l.Index}_ = l{l.Index};"
                : $" f->l{l.Index}_ = svc{body.Needs.IndexOf(body.Needs.First(n => SymbolEqualityComparer.Default.Equals(n.Def, l.Symbol)))};");
            g._code.Append($"static {head} {{ {frame}* f = (void*)bs_new(&it_{name});{string.Concat(init)} return (bs_obj*)f; }}\n");
        }

        private void Blocks()
        {
            var blocks = Reachable();
            FindLoops(blocks);
            foreach (var b in blocks)
            {
                if (_loops.TryGetValue(b, out var l))
                {
                    _sb.Append(l.Guard);
                    _fast = l;
                    foreach (var x in l.Blocks) Write(x);
                    _fast = null;
                }
                Write(b);
            }
        }

        private void Write(Block b)
        {
            _sb.Append($"{(_fast is null ? 'B' : 'F')}{b.Id}:;\n");
            foreach (var s in b.Stmts) { Position(s.At, s is SDrop or SDead); _statement = s; Statement(s); }
            _statement = null;
            Position(b.Term?.At, b.Term is TReturn);
            _sb.Append("  ").Append(b.Term switch
            {
                TGoto t => $"goto {Label(b, t.To)};",
                TBranch t => $"if ({Op(t.Cond)}) goto {Label(b, t.Then)}; else goto {Label(b, t.Else)};",
                TReturn when body.IsIterator => "f->state = -1; return false;",
                TYield y => Yield(y),
                TReturn => body.ReturnTy.Kind == TyKind.Void ? "return;" : "return l0;",
                _ => "__builtin_unreachable();",
            }).Append('\n');
        }

        private string Yield(TYield y)
        {
            _yields.Add(y);
            return y.First ? "__builtin_unreachable();" : $"*slot = {g.Take(T(body.ReturnTy), "l0")}; f->state = {_yields.Count - 1}; return true;";
        }

        private List<Block> Reachable()
        {
            var seen = new HashSet<Block>();
            var order = new List<Block>();
            var stack = new Stack<Block>([body.Blocks[0]]);
            while (stack.TryPop(out var b))
            {
                if (!seen.Add(b)) continue;
                order.Add(b);
                foreach (var s in b.Successors.Reverse()) stack.Push(s);
            }
            return order;
        }

        private SyntaxNode? _last;
        private string? _file;
        private SyntaxNode? BodySyntax() => body.Method is null ? null : SymbolFacts.Syntax(body.Method);

        /// <summary>Gives the C written from here on the position of the code it comes from. Cleanups belong to the closing brace of their block.</summary>
        private void Position(SyntaxNode? at, bool end = false)
        {
            if (!g._lines) return;
            // A constructor nobody wrote has no syntax: what is not in an initializer belongs to the one before, or to the type.
            if (at is null) (at, end) = (_last ?? (body.Method?.ContainingType is { } t ? SymbolFacts.Syntax(t) : null), false);
            if (at is null) return;
            _last = at;
            var p = at.SyntaxTree.GetLineSpan(at.Span);
            int line = (end ? p.EndLinePosition.Line : p.StartLinePosition.Line) + 1;
            // A full path, because objects are kept and used from other folders.
            _sb.Append(p.Path == _file ? $"#line {line}\n" : $"#line {line} {CStr(Path.GetFullPath(p.Path))}\n");
            _file = p.Path;
        }

        public static string Zero(Ty t) => t.Kind switch
        {
            TyKind.View => Zero(t.Elem!),
            TyKind.String or TyKind.Array or TyKind.Struct or TyKind.Case or TyKind.Sum => "{0}",
            _ => "0",
        };

        private string ZeroValue(Ty t) => Zero(t) == "0" ? "0" : $"(({g.C(t)}){{0}})";

        // ---- places and operands ----

        private string At(Place p)
        {
            string e;
            Ty cur;
            if (p.Static is { } s) { e = g.Static(s); cur = Ty.Of(s.Type); }
            else { e = "l" + p.Local; cur = T(body.Locals[p.Local].Ty); }
            foreach (var x in p.Projs)
            {
                switch (x.Kind)
                {
                    case ProjKind.Field: e = cur.Bare.IsObject ? $"(({g.ObjectStruct(cur.Bare)}*){e})->{x.Name}" : $"{e}.{x.Name}"; break;
                    case ProjKind.Deref: e = $"(*{e})"; break;
                    case ProjKind.Index:
                        e = _fast != null && _statement != null && _fast.Indexes.Contains((_statement, e, x.Index)) ? $"{_fast.Hoisted.GetValueOrDefault(e, e)}.p[l{x.Index}]" : $"{e}.p[bs_index(l{x.Index}, {e}.len)]";
                        break;
                    case ProjKind.Case: g.C(cur.Bare); e = g.CaseAt(cur.Bare, e, x.Index); break;
                    case ProjKind.Capture: e = $"(({EnvOf(body)}*)l1)->c{x.Index}"; break;
                }
                cur = T(x.Ty);
            }
            if (_fast != null && _fast.Hoisted.TryGetValue(e, out var early)) return early;
            return e;
        }

        private string EnvOf(MirBody b) => "struct env_" + (ReferenceEquals(b, body) ? name : _closures[b]);

        private string Op(Operand o)
        {
            switch (o.Use)
            {
                case Use.Const: return Literal(o.Value, T(o.Ty));
                case Use.Move: return g.Take(T(o.Place!.Ty), At(o.Place!));
                case Use.RefShare or Use.RefMut: return "&" + At(o.Place!);
                default: return At(o.Place!);
            }
        }

        private string Literal(object? v, Ty t) => g.Constant(v, t);

        // An operand as an lvalue, for functions that take addresses.
        private string Lvalue(Operand o)
        {
            if (o.Place != null && o.Use is not (Use.Move or Use.RefShare or Use.RefMut)) return At(o.Place);
            if (o.Use is Use.RefShare or Use.RefMut) return At(o.Place!);
            var t = "k" + _tmp++;
            _sb.Append($"  {C(o.Ty)} {t} = {Op(o)};\n");
            return t;
        }

        // ---- statements ----

        private void Statement(Stmt s)
        {
            switch (s)
            {
                case SDrop d:
                    if (T(d.Place.Ty).NeedsDrop) _sb.Append($"  {g.Drop(T(d.Place.Ty), "&" + At(d.Place))};\n");
                    break;
                case SAssign { To: null } a:
                    if (Value(a.Value) is { Length: > 0 } v) _sb.Append($"  {v};\n");
                    break;
                case SAssign a:
                {
                    var ty = T(a.To!.Ty);
                    var e = Value(a.Value);
                    if (ty.Kind == TyKind.Void || T(a.Value.Ty).Kind == TyKind.Void) { if (e.Length > 0) _sb.Append($"  {e};\n"); break; }
                    if (!a.Init && ty.NeedsDrop)
                    {
                        var t = "k" + _tmp++;
                        _sb.Append($"  {{ {g.C(ty)} {t} = {e}; {g.Drop(ty, "&" + At(a.To))}; {At(a.To)} = {t}; }}\n");
                    }
                    else _sb.Append($"  {At(a.To)} = {e};\n");
                    break;
                }
            }
        }

        // ---- rvalues ----

        private string Value(Rvalue v)
        {
            var ty = T(v.Ty);
            switch (v)
            {
                case RUse u: return Op(u.Value);
                case RDefault: return ty.Kind == TyKind.Void ? "" : ZeroValue(ty);
                case RBin b: return Binary(b);
                case RUn u:
                {
                    var a = Op(u.A);
                    if (u.Op == "-" && u.Checked && Underlying(ty).Kind == TyKind.Int) return $"BS_CHECKED(sub, {g.C(ty)}, 0, {a})";
                    if (u.Op == "-" && ty.Kind == TyKind.Int) return $"(({g.C(ty)})(0 - (uint{ty.Bits}_t){a}))";
                    return u.Op == "!" ? $"(!{a})" : $"(({g.C(ty)})({u.Op}{a}))";
                }
                case RCast c: return Cast(c);
                case RCall c: return Call(T, c);
                case RInvoke i:
                {
                    var ps = i.Args.Select(a => C(a.Ty)).Prepend("bs_fn*");
                    var fn = Lvalue(i.Fn);
                    return $"(({g.C(ty)}(*)({string.Join(", ", ps)})){fn}->code)({string.Join(", ", i.Args.Select(Op).Prepend(fn))})";
                }
                case RNative n: return Native(n);
                case RRaw r: return Raw(r);
                case RNew: return $"bs_new({g.TypeInfo(ty)})";
                case RSum s:
                    if (!ty.IsRecursiveSum) return $"(({g.C(ty)}){{ .tag = {s.Case}, .u.c{s.Case} = {Op(s.Payload)} }})";
                    var cty = ty.Cases[s.Case];
                    var box = "k" + _tmp++;
                    _sb.Append($"  {g.C(cty)}* {box} = bs_alloc(sizeof({g.C(cty)})); *{box} = {Op(s.Payload)};\n");
                    return $"(({g.C(ty)}){{ {s.Case}, {box} }})";
                case RTag t: g.C(T(t.Place.Ty)); return $"({At(t.Place)}.tag == {t.Case})";
                case RArray a: return $"(({g.C(ty)}){{ bs_array({Op(a.Length)}, sizeof({g.C(ty.Elem!)})), {Op(a.Length)} }})";
                case RArrayLength a: return $"((int32_t){At(a.Array)}.len)";
                case RClosure c: return Closure(c);
                case RMethodGroup m: return MethodGroup(m);
                case RBox b:
                {
                    var from = T(b.A.Ty).Bare;
                    var t = "k" + _tmp++;
                    string value = Op(b.A), present = "";
                    // Nothing in a box is `null`, not a box with nothing.
                    if (from is { Kind: TyKind.Struct } && from.Def!.IsSystem("Nullable", 1))
                    {
                        _sb.Append($"  {g.C(from)} {t}n = {value};\n");
                        (present, value, from) = ($"{t}n.f_hasValue", $"{t}n.f_value", T(from.Args[0]).Bare);
                    }
                    else if (from.Kind is TyKind.String or TyKind.Array && b.A.Use != Use.Const)
                    {
                        _sb.Append($"  {g.C(from)} {t}n = {value};\n");
                        (present, value) = ($"{t}n.p", $"{t}n");
                    }
                    var make = $"bs_new({(b.A.Use == Use.Share && from.NeedsDrop ? g.BorrowedBox(from) : g.TypeInfo(from))})";
                    var fill = $"(({g.Box(from)}*){t})->v = {value};";
                    _sb.Append(present == "" ? $"  bs_obj* {t} = {make}; {fill}\n" : $"  bs_obj* {t} = 0; if ({present}) {{ {t} = {make}; {fill} }}\n");
                    return t;
                }
                case RIsType i: return $"bs_is({Op(i.A)}, {g.TypeInfo(T(i.Target))})";
            }
            throw new InvalidOperationException(v.GetType().Name);
        }

        private string Binary(RBin b)
        {
            var t = Underlying(T(b.OperandTy).Bare);
            string x = Op(b.A), y = Op(b.B);
            if (b.Op is "==" or "!=" or "<" or "<=" or ">" or ">=")
                return t.IsObject ? $"((void*){x} {b.Op} (void*){y})" : $"({x} {b.Op} {y})";
            var c = g.C(T(b.Ty));
            if (t.Kind == TyKind.Bool) return $"(({x}) {b.Op} ({y}))";
            if (t.Kind == TyKind.Pointer) return $"({x} {b.Op} {y})";
            if (t.Kind == TyKind.Float) return b.Op == "%" ? (t.Bits == 32 ? "fmodf" : "fmod") + $"({x}, {y})" : $"({x} {b.Op} {y})";
            string u = $"uint{t.Bits}_t", s = g.C(t);
            switch (b.Op)
            {
                case "+" or "-" or "*":
                    if (_fast != null && _fast.Safe.Contains(b)) return $"(({c})({x} {b.Op} {y}))";
                    if (b.Checked) return $"BS_CHECKED({b.Op switch { "+" => "add", "-" => "sub", _ => "mul" }}, {s}, {x}, {y})";
                    return t.Bits < 32 ? $"(({c})({x} {b.Op} {y}))" : $"(({c})(({u}){x} {b.Op} ({u}){y}))";
                case "/": return t.Signed ? $"BS_DIV({s}, {x}, {y})" : $"BS_UDIV({s}, {x}, {y})";
                case "%": return t.Signed ? $"BS_REM({s}, {x}, {y})" : $"BS_UREM({s}, {x}, {y})";
                case "<<": return $"(({c})(({u}){x} << (({y}) & {t.Bits - 1})))";
                case ">>": return $"(({c})({x} >> (({y}) & {t.Bits - 1})))";
                case ">>>": return $"(({c})(({u}){x} >> (({y}) & {t.Bits - 1})))";
                default: return $"(({c})({x} {b.Op} {y}))";
            }
        }

        private string Cast(RCast c)
        {
            Ty from = T(c.A.Ty).Bare, to = T(c.Ty).Bare;
            var a = Op(c.A);
            if (from == to) return a;
            if (from.IsObject)
            {
                bool owns = c.A.Use == Use.Move;
                // `as` of something else gives null, and what was given is freed.
                string Try(Ty target)
                {
                    if (c.Checked) return $"bs_cast({a}, {g.TypeInfo(target)})";
                    if (!owns) return $"bs_as({a}, {g.TypeInfo(target)})";
                    var all = "k" + _tmp++;
                    _sb.Append($"  bs_obj* {all} = {a}; bs_obj* {all}r = bs_as({all}, {g.TypeInfo(target)}); if (!{all}r) bs_obj_drop(&{all});\n");
                    return all + "r";
                }
                if (to.IsObject)
                {
                    bool up = to.Kind == TyKind.Class && Bases(from).Contains(to) || to.Kind == TyKind.Interface && (from.Kind == TyKind.Interface ? from.Def!.AllInterfaces.Any(i => Ty.Of(i).Subst(from.Map) == to) : InterfacesOf(from).Contains(to));
                    return up ? a : Try(to);
                }
                var o = "k" + _tmp++;
                bool maybe = to.Kind == TyKind.Struct && to.Def!.IsSystem("Nullable", 1);
                var inside = maybe ? T(to.Args[0]).Bare : to;
                var got = Try(inside);
                _sb.Append($"  bs_obj* {o} = {got}; {g.C(to)} {o}v = {{0}}; ");
                if (maybe) _sb.Append($"if ({o}) {{ {o}v.f_hasValue = true; {o}v.f_value = (({g.Box(inside)}*){o})->v; }}\n");
                else if (c.Checked && inside.Kind is not (TyKind.String or TyKind.Array)) _sb.Append($"if (!{o}) bs_fail(\"cannot cast `null` to `{to}`\"); {o}v = (({g.Box(inside)}*){o})->v;\n");
                else _sb.Append($"if ({o}) {o}v = (({g.Box(inside)}*){o})->v;\n");
                if (owns) _sb.Append($"  bs_free({o});\n");
                return o + "v";
            }
            if (from.Kind == TyKind.Sum && to.Kind == TyKind.Sum)
            {
                var f = Lvalue(c.A);
                var r = "k" + _tmp++;
                _sb.Append($"  {g.C(to)} {r} = {{0}}; switch ({f}.tag) {{\n");
                for (int i = 0; i < from.Cases.Length; i++)
                {
                    int j = to.Cases.IndexOf(from.Cases[i]);
                    if (j < 0) continue;
                    var ct = from.Cases[i];
                    _sb.Append(to.IsRecursiveSum ? $"    case {i}: {r}.tag = {j}; {r}.box = bs_alloc(sizeof({g.C(ct)})); *({g.C(ct)}*){r}.box = {g.CaseAt(from, f, i)}; break;\n" : $"    case {i}: {r}.tag = {j}; {r}.u.c{j} = {g.CaseAt(from, f, i)}; break;\n");
                }
                _sb.Append("  }\n");
                return r;
            }
            Ty uf = Underlying(from), ut = Underlying(to);
            var tc = g.C(to);
            if (from.Kind == TyKind.Pointer || to.Kind == TyKind.Pointer) return $"(({tc})(uintptr_t){a})";
            if (ut.Kind == TyKind.Float || ut.Kind == TyKind.Bool) return $"(({tc}){a})";
            if (uf.Kind == TyKind.Float) return $"BS_FROM_REAL({tc}, {a}, {(ut.Signed ? -Math.Pow(2, ut.Bits - 1) : 0).ToString("R", CultureInfo.InvariantCulture)}, {Math.Pow(2, ut.Signed ? ut.Bits - 1 : ut.Bits).ToString("R", CultureInfo.InvariantCulture)}, {(c.Checked ? 1 : 0)})";
            if (!c.Checked || _fast != null && _fast.Safe.Contains(c)) return $"(({tc}){a})";
            if (ut.Kind == TyKind.Char) return $"bs_to_char({a})";
            return $"BS_NARROW({tc}, {g.C(uf)}, {a})";
        }

        private static IEnumerable<Ty> Bases(Ty t) { for (Ty? b = t; b != null; b = b.BaseClass) yield return b; }

        private string Call(Func<Ty, Ty> sub, RCall c)
        {
            var m = c.Method.Subst(map);
            var args = c.Args.Concat(c.Services).ToList();
            var ret = T(c.Ty);
            string Join(IEnumerable<string> a) => string.Join(", ", a);
            var recv = c.Recv is null ? null : T(c.Recv).Bare;
            var kind = c.Kind;
            if (kind == CallKind.Constrained)
            {
                var self = Lvalue(c.Args[0]);
                if (T(c.Args[0].Place!.Ty) is { Kind: TyKind.Ref }) self = $"(*{self})";
                if (!recv!.IsObject)
                {
                    var iface = m.Def.ContainingType.TypeKind == TypeKind.Interface ? Ty.Of(m.Def.ContainingType).Subst(m.Map) : null;
                    var impl = iface is null ? OverrideOf(recv, m.Def.Name, m.Def.Parameters.Length) : Implementation(recv, iface, m.Def);
                    if (impl is null || impl.Def.IsExtern) return Intrinsic(m.Def.Name, recv, [self, .. c.Args.Skip(1).Select(Lvalue)], ret);
                    if (m.Def.TypeParameters.Length > 0) impl = new MethodRef(impl.Def.OriginalDefinition, [.. impl.Args.Take(impl.Args.Length - impl.Def.TypeParameters.Length), .. m.Args.Skip(m.Args.Length - m.Def.TypeParameters.Length)]);
                    if (Picks(impl.Def, m.Def) is { } picks) args = [.. c.Args, .. picks.Select(i => c.Services[i])];
                    if (impl.Def.ContainingType.TypeKind == TypeKind.Interface)
                    {
                        var k = "k" + _tmp++;
                        _decls.Append($"  {g.Box(recv)} {k};\n");
                        _sb.Append($"  {k}.h.type = {g.BorrowedBox(recv)}; {k}.v = {self};\n");
                        return $"{g.Function(impl)}({Join(args.Skip(1).Select(Op).Prepend($"&{k}.h"))})";
                    }
                    return $"{g.Function(impl)}({Join(args.Skip(1).Select(Op).Prepend(g.Self(impl, self)))})";
                }
                kind = m.Def.ContainingType.TypeKind == TypeKind.Interface ? CallKind.Interface : CallKind.Virtual;
                if (kind == CallKind.Virtual && m.Def.Name == "ToString") return $"bs_obj_show({self})";
                return Dispatch(m, kind, recv, ret, self, args.Skip(1).Select(a => (C(a.Ty), Op(a))).ToList());
            }
            if (kind == CallKind.Static)
            {
                var iface = Ty.Of(m.Def.ContainingType).Subst(m.Map);
                if (Implementation(recv!, iface, m.Def) is not { } impl) { g.Errors.Add($"`{recv}` does not implement `{m.Def.ToDisplayString()}`"); return ZeroValue(ret); }
                if (m.Def.TypeParameters.Length > 0) impl = new MethodRef(impl.Def.OriginalDefinition, [.. impl.Args.Take(impl.Args.Length - impl.Def.TypeParameters.Length), .. m.Args.Skip(m.Args.Length - m.Def.TypeParameters.Length)]);
                if (Picks(impl.Def, m.Def) is { } picks) args = [.. c.Args, .. picks.Select(i => c.Services[i])];
                return $"{g.Function(impl)}({Join(args.Select(Op))})";
            }
            if (kind == CallKind.Direct) return $"{g.Function(m)}({Join(args.Select(Op))})";
            return Dispatch(m, kind, recv!, ret, Lvalue(c.Args[0]), args.Skip(1).Select(a => (C(a.Ty), Op(a))).ToList());
        }

        private string Dispatch(MethodRef m, CallKind kind, Ty recv, Ty ret, string self, List<(string Type, string Value)> args)
        {
            if (m.Def.TypeParameters.Length > 0)
            {
                return $"{g.Chosen(m)}({string.Join(", ", args.Select(a => a.Value).Prepend(self))})";
            }
            string slot;
            if (kind == CallKind.Interface)
            {
                var iface = Ty.Of(m.Def.ContainingType).Subst(m.Map);
                slot = $"bs_itab({self}, {g.TypeInfo(iface)})[{InterfaceSlots(iface).FindIndex(x => SymbolEqualityComparer.Default.Equals(x, m.Def))}]";
            }
            else
            {
                var root = m.Def;
                while (root.OverriddenMethod is { } o) root = o;
                root = root.OriginalDefinition;
                if (g.IsExact(recv) && g.Slots(recv).FirstOrDefault(s => SymbolEqualityComparer.Default.Equals(s.Root, root)) is { Impl: { } known } && !(root.ContainingType.SpecialType == SpecialType.System_Object && (root.Name == "ToString" || known.Def.ContainingType.SpecialType == SpecialType.System_Object)))
                    return $"{g.Function(known)}({string.Join(", ", args.Select(a => a.Value).Prepend(self))})";
                if (root.ContainingType.SpecialType == SpecialType.System_Object && root.Name != "ToString") g._dynamicEquality = true;
                slot = $"{self}->type->vt[{g.Slots(Ty.Of(m.Def.ContainingType).Subst(m.Map)).FindIndex(s => SymbolEqualityComparer.Default.Equals(s.Root, root))}]";
            }
            return $"(({g.C(ret)}(*)({string.Join(", ", args.Select(a => a.Type).Prepend("bs_obj*"))})){slot})({string.Join(", ", args.Select(a => a.Value).Prepend(self))})";
        }

        private string Intrinsic(string method, Ty t, List<string> a, Ty ret)
        {
            switch (method)
            {
                case "ToString": return g.Show(t, a[0]);
                case "Equals": return g.Equal(t, a[0], a[1]);
                case "Hash": return g.Hash(t, a[0]);
                case "GetHashCode": return $"((int32_t){g.Hash(t, a[0])})";
                case "Clone": return g.Clone(t, a[0]);
                case "CompareTo": return g.Compare(t, a[0], a[1]);
            }
            g.Errors.Add($"`{t}` does not implement `{method}`");
            return ZeroValue(ret);
        }

        private string Native(RNative n)
        {
            var ty = T(n.Ty);
            Ty A(int i) => T(n.Args[i].Ty).Bare;
            switch (n.Name)
            {
                case "$isnull" or "$notnull":
                {
                    var t = A(0);
                    var a = Lvalue(n.Args[0]);
                    var isNull = t.Kind switch
                    {
                        TyKind.String or TyKind.Array => $"({a}.p == 0)",
                        TyKind.Class or TyKind.Interface or TyKind.Delegate or TyKind.Pointer => $"({a} == 0)",
                        TyKind.Struct when t.Def!.IsSystem("Nullable", 1) => $"(!{a}.f_hasValue)",
                        _ => "false",
                    };
                    return n.Name == "$isnull" ? isNull : $"(!{isNull})";
                }
                case "$concat": return $"bs_concat({n.Args.Length}, (bs_str[]){{ {string.Join(", ", n.Args.Select(Op))} }})";
                case "$strlen": return $"({Op(n.Args[0])}.len)";
                case "$strat": var s = Lvalue(n.Args[0]); return $"((uint8_t){s}.p[bs_index({Op(n.Args[1])}, {s}.len)])";
                case "$eq" or "$same": return g.Equal(A(0), Lvalue(n.Args[0]), Lvalue(n.Args[1]));
                case "$hash": return ty == Ty.I32 ? $"((int32_t){g.Hash(A(0), Lvalue(n.Args[0]))})" : g.Hash(A(0), Lvalue(n.Args[0]));
                case "$getHashCode": return $"((int32_t){g.Hash(A(0), Lvalue(n.Args[0]))})";
                case "$show": return g.Show(A(0), Lvalue(n.Args[0]));
                case "$clone": return ty.Kind == TyKind.View ? Op(n.Args[0]) : g.Clone(A(0), Lvalue(n.Args[0]));
                case "$arbitrary": return g.Arbitrary(ty);
                case "$compareTo": return g.Compare(A(0), Lvalue(n.Args[0]), Lvalue(n.Args[1]));
            }
            if (n.Name[0] == '$') { g.Errors.Add($"extern method without an implementation: {n.Name[1..]}"); return ZeroValue(ty); }
            if ((!n.Name.StartsWith("bs_") || n.Name.StartsWith("bs_perf_")) && g._made.Add("native " + n.Name))
                g._protos.Append($"extern {g.C(ty)} {n.Name}({string.Join(", ", n.Args.Select(a => C(a.Ty)).DefaultIfEmpty("void"))});\n");
            return $"{n.Name}({string.Join(", ", n.Args.Select(a => T(a.Ty) is { Kind: TyKind.Ref } ? Op(a) : Op(a)))})";
        }

        private string Raw(RRaw r)
        {
            var e = T(r.Elem);
            switch (r.Name)
            {
                case "ShapeOf": return $"((void*)&{g.Shape(e)})";
                case "WriteShape": return $"{g.ShapeWriter(e, T(r.Args[1].Ty).Bare)}(&{Lvalue(r.Args[0])}, {Op(r.Args[1])})";
                case "ReadShape": return $"{g.ShapeReader(e, T(r.Args[0].Ty).Bare, T(r.Ty).Args[1])}({Op(r.Args[0])})";
            }
            if (r.Name == "InvokeShape") return $"{g.Invoker(e, T(r.Args[2].Ty).Bare, T(r.Args[3].Ty).Bare, T(r.Ty).Args[1])}({string.Join(", ", r.Args.Select(Op))})";
            if (r.Name == "ProxyShape") return $"{g.Proxy(e, T(r.Args[0].Ty).Bare)}({Op(r.Args[0])})";
            var c = g.C(e);
            string A(int i) => Op(r.Args[i]);
            switch (r.Name)
            {
                case "Alloc": return $"(({c}*)bs_alloc_raw((int64_t){A(0)} * (int64_t)sizeof({c})))";
                case "Realloc": return $"(({c}*)bs_realloc({A(0)}, (int64_t){A(1)} * (int64_t)sizeof({c})))";
                case "Free": return $"bs_free({A(0)})";
                case "Take": return $"(*{A(0)})";
                case "Put": return $"(*{A(0)} = {A(1)})";
                case "Drop": return e.NeedsDrop ? g.Drop(e, A(0)) : $"((void){A(0)})";
                case "Move": return $"({{ size_t n_ = (size_t)({A(2)}); if (n_) memmove({A(0)}, {A(1)}, n_ * sizeof({c})); }})";
                case "NeedsDrop": return e.NeedsDrop ? "true" : "false";
                case "IsCopy": return e.IsCopy ? "true" : "false";
                case "EqualIsSame": return e.Kind is TyKind.Int or TyKind.Char or TyKind.Bool ? "true" : "false";
                case "AddressOf": return A(0);
                case "AtomicLoad": return $"({{ {c} v_; __atomic_load({A(0)}, &v_, __ATOMIC_SEQ_CST); v_; }})";
                case "AtomicStore": return $"({{ {c} v_ = {A(1)}; __atomic_store({A(0)}, &v_, __ATOMIC_SEQ_CST); }})";
                case "AtomicExchange": return $"({{ {c} v_ = {A(1)}, o_; __atomic_exchange({A(0)}, &v_, &o_, __ATOMIC_SEQ_CST); o_; }})";
                case "AtomicCompareExchange": return $"({{ {c} e_ = {A(1)}, v_ = {A(2)}; __atomic_compare_exchange({A(0)}, &e_, &v_, 0, __ATOMIC_SEQ_CST, __ATOMIC_SEQ_CST); }})";
                case "AtomicAdd":
                    if (e.Kind != TyKind.Int) g.Errors.Add($"`Atomic<{e}>` cannot add: `{e}` is not an integer");
                    return $"__atomic_fetch_add({A(0)}, {A(1)}, __ATOMIC_SEQ_CST)";
                case "New": return g.Make(e) + "()";
                case "TypeOf": return $"((void*){g.TypeInfo(e)})";
                case "EnumTo": return $"((int64_t)*{A(0)})";
                case "EnumFrom": return $"(({c}){A(0)})";
                case "SizeOf": return $"((int64_t)sizeof({c}))";
            }
            g.Errors.Add("unknown Raw operation: " + r.Name);
            return "0";
        }

        // ---- closures ----

        private string Closure(RClosure c)
        {
            if (c.Mode is ClosureMode.Task or ClosureMode.Concurrent) Shared(c);
            if (!_closures.TryGetValue(c.Body, out var fn))
            {
                _closures[c.Body] = fn = $"closure_{name}_{_closures.Count}";
                var inner = c.Instance is { } inst ? map.With(inst.Def.TypeParameters, [.. inst.Args.TakeLast(inst.Def.TypeParameters.Length).Select(T)]) : map;
                string C(Ty t) => g.C(t.Subst(inner));
                var ps = c.Body.Locals.Skip(1).Take(c.Body.ParamCount).Select((l, i) => $"{C(l.Ty)} l{i + 1}");
                var head = $"{C(c.Body.Sequence ?? c.Body.ReturnTy)} {fn}({string.Join(", ", ps)})";
                foreach (var cap in c.Body.Captures) C(cap.Ty);
                g._protos.Append($"static {head};\n");
                // Emitted before the function that creates the closure, so the layout is known to both.
                g._data.Append($"struct env_{fn} {{ bs_fn h; {string.Concat(c.Body.Captures.Select((x, i) => $"{C(x.Ty)} c{i}; "))}}};\n");
                if (c.Body.IsIterator) new Body(g, c.Body, inner, fn).WriteIterator(head, c.Body.Sequence!.Subst(inner));
                else new Body(g, c.Body, inner, fn).Write(head);
                if (c.OnHeap && c.Body.Captures.Count > 0)
                    g._code.Append($"static void drop_{fn}(bs_fn* f) {{ struct env_{fn}* e = (void*)f; (void)e; {string.Concat(c.Body.Captures.Select((x, i) => T(x.Ty).NeedsDrop ? g.Drop(T(x.Ty), "&e->c" + i) + "; " : ""))}}}\n");
            }
            if (c.Captures.IsEmpty)
            {
                if (g._made.Add("static " + fn)) g._data.Append($"static struct env_{fn} {fn}_v = {{ {{ (void*){fn}, 0 }} }};\n");
                return $"(&{fn}_v.h)";
            }
            var t = "k" + _tmp++;
            var init = string.Concat(c.Captures.Select((o, i) => $" {t}->c{i} = {Op(o)};"));
            if (c.OnHeap) _sb.Append($"  struct env_{fn}* {t} = bs_alloc(sizeof *{t}); {t}->h = (bs_fn){{ (void*){fn}, drop_{fn} }};{init}\n");
            else
            {
                _decls.Append($"  struct env_{fn} {t}f;\n");
                _sb.Append($"  struct env_{fn}* {t} = &{t}f; {t}->h = (bs_fn){{ (void*){fn}, 0 }};{init}\n");
            }
            return $"(&{t}->h)";
        }

        /// <summary>What a task borrows while others may use it too must be safe to share.</summary>
        private void Shared(RClosure c)
        {
            foreach (var (o, (symbol, _)) in c.Captures.Zip(c.Body.Captures))
            {
                if (o.Use is Use.Move or Use.Mut or Use.RefMut || o.Place is null) continue;
                var ty = T(o.Place.Ty).Bare;
                if (ty.Kind == TyKind.Pointer && body.Method?.ContainingAssembly.Name == "bsharp.core") continue;
                if (symbol is IParameterSymbol p && p.HasAttribute("ConcurrentAttribute")) continue;
                if (ty.WhyNotShareable() is { } why) g._diags.Add(Diag.Create("BS6002", (c.Body.Method is { } m ? SymbolFacts.Syntax(m) : null)?.GetLocation() ?? Location.None, symbol is INamedTypeSymbol t ? t.IsService() ? t.Name : "this" : symbol.Name, why));
            }
        }

        private string MethodGroup(RMethodGroup m)
        {
            var target = m.Method.Subst(map);
            var fn = g.Function(target);
            var (ret, ps) = Shape(target);
            bool self = m.Receiver.Length > 0;
            var thunk = (self ? "bound_" : "plain_") + fn;
            if (g._made.Add(thunk))
            {
                var rest = ps.Skip(self ? 1 : 0).ToList();
                g._data.Append($"struct env_{thunk} {{ bs_fn h; {(self ? g.C(ps[0]) + " self; " : "")}}};\n");
                g._code.Append($"static {g.C(ret)} {thunk}({string.Join(", ", rest.Select((p, i) => $"{g.C(p)} a{i}").Prepend("bs_fn* f"))}) {{ {(ret.Kind == TyKind.Void ? "" : "return ")}{fn}({string.Join(", ", (self ? [$"((struct env_{thunk}*)f)->self"] : Array.Empty<string>()).Concat(rest.Select((_, i) => "a" + i)))}); }}\n");
                g._protos.Append($"static {g.C(ret)} {thunk}({string.Join(", ", rest.Select(p => g.C(p)).Prepend("bs_fn*"))});\n");
                if (!self) g._data.Append($"static struct env_{thunk} {thunk}_v = {{ {{ (void*){thunk}, 0 }} }};\n");
            }
            if (!self) return $"(&{thunk}_v.h)";
            var t = "k" + _tmp++;
            bool owned = T(m.Ty).Kind != TyKind.View;
            if (!owned) _decls.Append($"  struct env_{thunk} {t}f;\n");
            _sb.Append($"  struct env_{thunk}* {t} = {(owned ? $"bs_alloc(sizeof *{t})" : $"&{t}f")}; {t}->h = (bs_fn){{ (void*){thunk}, {(owned ? "bs_fn_plain" : "0")} }}; {t}->self = {Op(m.Receiver[0])};\n");
            return $"(&{t}->h)";
        }
    }

    private string ZeroOf(Ty t) => t.Kind is TyKind.String or TyKind.Array or TyKind.Struct or TyKind.Case or TyKind.Sum ? $"(({C(t)}){{0}})" : "0";

    private string Constant(object? v, Ty t)
    {
        t = t.Bare;
        switch (v)
        {
            case null: return ZeroOf(t);
            case string s: return StrLit(s);
            case byte[] b: return $"(({C(t)}){{ .p = (uint8_t*)\"{string.Concat(b.Select(x => x is >= 32 and < 127 and not (byte)'"' and not (byte)'\\' and not (byte)'?' ? ((char)x).ToString() : "\\" + Convert.ToString(x, 8).PadLeft(3, '0')))}\", .len = {b.Length} }})";
            case bool b: return b ? "true" : "false";
            case char c: return "((uint32_t)" + (int)c + "u)";
            case double d: return Real(d);
            case float f: return "(float)" + Real(f);
        }
        if (t.IsDecimal)
        {
            // The fields of Decimal in lib/System/Decimal.bs.
            var p = decimal.GetBits(Convert.ToDecimal(v, CultureInfo.InvariantCulture));
            return $"(({C(t)}){{ {unchecked((uint)p[3])}u, {unchecked((uint)p[2])}u, {(ulong)unchecked((uint)p[1]) << 32 | unchecked((uint)p[0])}ull }})";
        }
        var u = Underlying(t);
        if (u.Kind == TyKind.Float) return Real(Convert.ToDouble(v, CultureInfo.InvariantCulture));
        if (v is ulong or uint) return $"(({C(t)}){Convert.ToUInt64(v)}ull)";
        long n = Convert.ToInt64(v, CultureInfo.InvariantCulture);
        return n == long.MinValue ? "INT64_MIN" : $"(({C(t)}){n}ll)";
    }

    private static string Real(double d) => double.IsNaN(d) ? "NAN" : double.IsPositiveInfinity(d) ? "INFINITY" : double.IsNegativeInfinity(d) ? "(-INFINITY)"
        : d.ToString("R", CultureInfo.InvariantCulture) is var s && s.AsSpan().IndexOfAny('.', 'E', 'e') < 0 ? s + ".0" : d.ToString("R", CultureInfo.InvariantCulture);

    /// <summary>Descriptor of a box whose content belongs to someone else.</summary>
    private string BorrowedBox(Ty t)
    {
        var name = "tv" + t.Stamp;
        if (_made.Add(name))
        {
            TypeInfo(t);
            Box(t);
            _protos.Append($"extern const bs_type {name};\n");
            var show = BoxShow(t);
            _late.Add(() => _data.Append($"const bs_type {name} = {{ {CStr(t.ToString())}, sizeof(struct b{t.Stamp}), 0, &tb{t.Stamp}, 0, 0, {{ (void*){show}, {Dynamic(t, "Equals")}, {Dynamic(t, "GetHashCode")} }} }};\n"));
        }
        return "&" + name;
    }
}
