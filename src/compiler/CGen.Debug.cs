using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace BSharp;

/// <summary>
/// The debug map: what the C names, types and memory layouts of a program mean in B#. The debugger reads it to show values.
/// Layouts follow the C ABI for 64-bit targets, and <see cref="LayoutChecks"/> makes the C compiler confirm them.
/// </summary>
public sealed partial class CGen
{
    /// <summary>Functions and closures written so far.</summary>
    private readonly List<(string Name, MirBody Body, TyMap Map)> _emitted = [];

    // ---- layout ----

    private static (long Size, long Align) Layout(Ty t)
    {
        switch (t.Kind)
        {
            case TyKind.Void: return (0, 1);
            case TyKind.Bool: return (1, 1);
            case TyKind.Char: return (4, 4);
            case TyKind.Int or TyKind.Float: return (t.Bits / 8, t.Bits / 8);
            case TyKind.Enum: return Layout(Underlying(t));
            case TyKind.String or TyKind.Array: return (16, 8);
            case TyKind.View: return Layout(t.Elem!);
            case TyKind.Struct or TyKind.Case: return t.OwnFields.IsEmpty ? (1, 1) : Sequence(t.OwnFields.Select(f => f.Type), 0).Total;
            case TyKind.Sum:
                if (t.IsRecursiveSum) return (16, 8);
                var (size, align) = Payload(t);
                return Sequence([], Up(4, align) + size, Math.Max(4, align)).Total;
            default: return (8, 8);
        }
    }

    private static long Up(long n, long align) => (n + align - 1) / align * align;
    private static (long Size, long Align) Payload(Ty sum)
    {
        long size = 0, align = 1;
        foreach (var c in sum.Cases) { var l = Layout(c); size = Math.Max(size, l.Size); align = Math.Max(align, l.Align); }
        return (Up(size, align), align);
    }

    private static (List<long> Offsets, (long Size, long Align) Total) Sequence(IEnumerable<Ty> fields, long start, long align = 1)
    {
        var offsets = new List<long>();
        foreach (var f in fields)
        {
            var l = Layout(f);
            start = Up(start, l.Align);
            offsets.Add(start);
            start += l.Size;
            align = Math.Max(align, l.Align);
        }
        return (offsets, (Up(start, align), align));
    }

    /// <summary>Fields with their offsets. Those of an object come after its header.</summary>
    private static IEnumerable<(string Name, Ty Type, long Offset)> Offsets(Ty t)
    {
        var fields = t.IsObject ? Fields(t).ToList() : t.OwnFields.Select(f => (f.Name, f.Type)).ToList();
        var offsets = Sequence(fields.Select(f => f.Type), t.IsObject ? 8 : 0, t.IsObject ? 8 : 1).Offsets;
        return fields.Zip(offsets, (f, o) => (f.Name, f.Type, o));
    }

    /// <summary>C assertions that the map's sizes and offsets are the ones in use.</summary>
    public string LayoutChecks()
    {
        var sb = new StringBuilder("#line 1 \"<generated>\"\n");
        foreach (var t in _laidOut.OrderBy(t => t.Stamp))
        {
            var name = t.IsObject ? "struct o" + t.Stamp : "t" + t.Stamp;
            if (!t.IsObject) sb.Append($"_Static_assert(sizeof({name}) == {Layout(t).Size}, \"size of {name}\");\n");
            if (t.Kind is TyKind.Struct or TyKind.Case or TyKind.Class)
                foreach (var (f, _, offset) in Offsets(t)) sb.Append($"_Static_assert(offsetof({name}, {f}) == {offset}, \"offset of {name}.{f}\");\n");
            if (t.Kind == TyKind.Sum && !t.IsRecursiveSum) sb.Append($"_Static_assert(offsetof({name}, u) == {Up(4, Payload(t).Align)}, \"offset of {name}.u\");\n");
        }
        return sb.ToString();
    }

    // ---- map ----

    public string DebugMap()
    {
        using var buffer = new MemoryStream();
        var types = new Dictionary<Ty, bool>();
        var pending = new Queue<Ty>();
        long Ref(Ty t) { if (types.TryAdd(t, true)) pending.Enqueue(t); return t.Stamp; }
        using (var w = new Utf8JsonWriter(buffer, new JsonWriterOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            w.WriteStartObject();
            w.WriteNumber("version", 1);
            w.WriteStartObject("functions");
            foreach (var (name, body, map) in _emitted) Function(w, name, body, map, Ref);
            w.WriteEndObject();
            w.WriteStartObject("statics");
            foreach (var (f, t) in _staticFields)
            {
                w.WriteStartObject("s" + Stamps.Of(Stamps.Key(f)));
                w.WriteString("name", f.ContainingType.Name + "." + ((f as IFieldSymbol)?.AssociatedSymbol?.Name ?? f.Name));
                w.WriteNumber("type", Ref(t));
                w.WriteEndObject();
            }
            w.WriteEndObject();
            foreach (var t in _laidOut) Ref(t);
            foreach (var t in _boxes) Ref(t);
            w.WriteStartObject("types");
            while (pending.TryDequeue(out var t)) Type(w, t, Ref);
            w.WriteEndObject();
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
    }

    private static void Function(Utf8JsonWriter w, string name, MirBody body, TyMap map, Func<Ty, long> type)
    {
        var syntax = body.Method is { } m ? SymbolFacts.Syntax(m) : null;
        w.WriteStartObject(name);
        w.WriteString("name", FunctionName(name, body, map));
        if (syntax != null)
        {
            var span = syntax.SyntaxTree.GetLineSpan(syntax.Span);
            w.WriteString("file", Path.GetFullPath(span.Path));
            w.WriteNumber("line", span.StartLinePosition.Line + 1);
            w.WriteNumber("end", span.EndLinePosition.Line + 1);
            if (body.Method!.ContainingAssembly?.Name == "bsharp.core") w.WriteBoolean("library", true);
        }
        w.WriteStartArray("locals");
        foreach (var l in body.Locals)
        {
            if (l.Kind is LocalKind.Return or LocalKind.Temp || l.Ty.Kind == TyKind.Void || body.IsClosure && l.Index == 1 && l.Symbol is null || !Written(l.Name)) continue;
            bool service = l.Index > body.ParamCount && l.Kind == LocalKind.Param;
            w.WriteStartObject();
            w.WriteString("c", body.IsIterator ? $"f->l{l.Index}_" : "l" + l.Index); // an iterator keeps its variables in an object
            w.WriteString("name", service ? l.Symbol!.Name : l.Name);
            w.WriteNumber("type", type(l.Ty.Subst(map)));
            w.WriteString("kind", service ? "service" : l.Name == "this" ? "this" : l.Kind == LocalKind.Param ? "parameter" : "local");
            if (Nullable(l.Symbol)) w.WriteBoolean("nullable", true);
            if (l.Kind == LocalKind.Var && l.Symbol?.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() is { } at)
            {
                var (from, to) = Scope(at);
                w.WriteNumber("from", from);
                w.WriteNumber("to", to);
            }
            w.WriteEndObject();
        }
        w.WriteEndArray();
        if (body.Captures.Count > 0)
        {
            var offsets = Sequence(body.Captures.Select(c => c.Ty.Subst(map)), 16, 8).Offsets;
            w.WriteStartArray("captures");
            foreach (var ((symbol, ty), offset) in body.Captures.Zip(offsets))
            {
                w.WriteStartObject();
                bool service = symbol is ITypeSymbol s && s.IsService();
                w.WriteString("name", symbol is ITypeSymbol && !service ? "this" : symbol.Name);
                w.WriteNumber("type", type(ty.Subst(map)));
                w.WriteNumber("offset", offset);
                w.WriteString("kind", service ? "service" : symbol is ITypeSymbol ? "this" : "capture");
                if (Nullable(symbol)) w.WriteBoolean("nullable", true);
                w.WriteEndObject();
            }
            w.WriteEndArray();
        }
        w.WriteEndObject();
    }

    private static bool Written(string name) => name.Length > 0 && (char.IsLetter(name[0]) || name[0] is '_' or '@') || name.StartsWith("$svc_");
    private static bool Nullable(ISymbol? s) => (s switch { ILocalSymbol l => l.Type, IParameterSymbol p => p.Type, IFieldSymbol f => f.Type, _ => null }) is { IsReferenceType: true, NullableAnnotation: NullableAnnotation.Annotated }
        && !(s is ILocalSymbol && SymbolFacts.Syntax(s) is not VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax { Type: not IdentifierNameSyntax { Identifier.Text: "var" } } });

    /// <summary>Lines on which a variable can be seen.</summary>
    private static (int From, int To) Scope(SyntaxNode declaration)
    {
        var tree = declaration.SyntaxTree;
        int Line(int p) => tree.GetLineSpan(new(p, 0)).StartLinePosition.Line + 1;
        var owner = declaration.Ancestors().FirstOrDefault(a => a is BlockSyntax or SwitchSectionSyntax or SwitchExpressionArmSyntax or ForStatementSyntax or CommonForEachStatementSyntax or CatchClauseSyntax or AnonymousFunctionExpressionSyntax or MemberDeclarationSyntax and not GlobalStatementSyntax or CompilationUnitSyntax);
        if (declaration is CommonForEachStatementSyntax) owner = declaration;
        return (Line(declaration.SpanStart), Line((owner ?? tree.GetRoot()).Span.End));
    }

    private static string FunctionName(string name, MirBody body, TyMap map)
    {
        if (body.Method is not { } m) return name;
        if (body.IsClosure && m.MethodKind == MethodKind.AnonymousFunction) return $"closure in {Owner(m)}";
        var type = m.ContainingType;
        if (SymbolFacts.Syntax(m) is MethodDeclarationSyntax d && d.AttributeLists.SelectMany(l => l.Attributes).FirstOrDefault(a => a.Name is IdentifierNameSyntax { Identifier.Text: "test" }) is { ArgumentList.Arguments: [var arg, ..] }) return "test " + arg;
        if (m.Name == "<Main>$") return "program";
        var args = Ty.FlatParams(type).Select(p => map.Get(p)?.ToString() ?? p.Name).ToList();
        var own = m.TypeParameters.Select(p => map.Get(p)?.ToString() ?? p.Name).ToList();
        var container = type.Name == "Globals" || m.MethodKind == MethodKind.LocalFunction ? "" : type.Name + (args.Count > 0 ? "<" + string.Join(", ", args) + ">" : "") + ".";
        var member = m switch { { MethodKind: MethodKind.Constructor } => "new", { MethodKind: MethodKind.Destructor } => "~" + type.Name, { AssociatedSymbol: IPropertySymbol { IsIndexer: true } } => "this[]", { AssociatedSymbol: { } p } => p.Name, _ => m.Name };
        return container + member + (own.Count > 0 ? "<" + string.Join(", ", own) + ">" : "");
    }

    private static string Owner(ISymbol m)
    {
        for (var s = m.ContainingSymbol; s != null; s = s.ContainingSymbol)
            if (s is IMethodSymbol { MethodKind: not MethodKind.AnonymousFunction } o) return o.Name == "<Main>$" ? "program" : o.ContainingType.Name == "Globals" || o.MethodKind == MethodKind.LocalFunction ? o.Name : o.ContainingType.Name + "." + o.Name;
        return "?";
    }

    private void Type(Utf8JsonWriter w, Ty t, Func<Ty, long> type)
    {
        w.WriteStartObject(t.Stamp.ToString(CultureInfo.InvariantCulture));
        w.WriteString("name", t.ToString());
        w.WriteString("kind", t.Kind.ToString().ToLowerInvariant());
        w.WriteNumber("size", Layout(t).Size);
        w.WriteNumber("align", Layout(t).Align);
        if (t.Def is { } def) w.WriteString("def", def.ContainingNamespace is { IsGlobalNamespace: false } ns ? ns.ToDisplayString() + "." + def.Name : def.Name);
        if (t.NeedsDrop) w.WriteBoolean("owns", true);
        if (t.Elem != null && t.Elem.Kind != TyKind.Void) w.WriteNumber("elem", type(t.Elem));
        if (t.Kind == TyKind.Int) w.WriteBoolean("signed", t.Signed);
        if (t.Def?.IsRecord == true) w.WriteBoolean("record", true);
        if (t.Def.IsRefinement()) w.WriteBoolean("refinement", true);
        if (t.Kind is TyKind.Class or TyKind.Struct or TyKind.Case)
        {
            w.WriteStartArray("fields");
            foreach (var (name, ty, offset) in Offsets(t))
            {
                var symbol = FieldSymbol(t, name);
                if (symbol?.Name.StartsWith('<') == true && symbol.AssociatedSymbol is null) continue; // Roslyn's copy of a captured parameter
                w.WriteStartObject();
                w.WriteString("name", symbol != null ? symbol.AssociatedSymbol?.Name ?? symbol.Name : name.StartsWith("p_") ? name[2..name.LastIndexOf('_')] : name[2..]);
                w.WriteNumber("type", type(ty));
                w.WriteNumber("offset", offset);
                if (Nullable(symbol)) w.WriteBoolean("nullable", true);
                w.WriteEndObject();
            }
            w.WriteEndArray();
            Getters(w, t);
        }
        if (t.Kind == TyKind.Sum)
        {
            if (t.IsRecursiveSum) w.WriteBoolean("boxed", true);
            w.WriteNumber("payload", t.IsRecursiveSum ? 8 : Up(4, Payload(t).Align));
            w.WriteStartArray("cases");
            foreach (var c in t.Cases) w.WriteNumberValue(type(c));
            w.WriteEndArray();
        }
        if (t.Kind == TyKind.Enum)
        {
            w.WriteNumber("underlying", type(Underlying(t)));
            w.WriteStartObject("values");
            foreach (var f in t.Def!.GetMembers().OfType<IFieldSymbol>().Where(f => f.HasConstantValue).DistinctBy(f => f.ConstantValue)) w.WriteString(Convert.ToString(f.ConstantValue, CultureInfo.InvariantCulture)!, f.Name);
            w.WriteEndObject();
        }
        w.WriteEndObject();
    }

    private static IFieldSymbol? FieldSymbol(Ty t, string field)
    {
        for (var c = t; c != null; c = c.BaseClass)
            foreach (var f in c.OwnFields) if (f.Name == field && f.Symbol is { } s) return s.CorrespondingTupleField ?? s;
        return null;
    }

    /// <summary>Properties that are one expression, which the debugger evaluates by reading it: `Count => _count`.</summary>
    private static void Getters(Utf8JsonWriter w, Ty t)
    {
        w.WriteStartObject("getters");
        var seen = new HashSet<string>();
        for (var c = t; c != null; c = c.BaseClass)
            foreach (var p in c.Def!.GetMembers().OfType<IPropertySymbol>())
            {
                if (p.IsStatic || p.IsIndexer || SymbolFacts.Syntax(p) is not PropertyDeclarationSyntax d) continue;
                var getter = d.AccessorList?.Accessors.FirstOrDefault(a => a.Keyword.Text == "get");
                var e = d.ExpressionBody?.Expression ?? getter?.ExpressionBody?.Expression ?? (getter?.Body?.Statements is [ReturnStatementSyntax { Expression: { } r }] ? r : null);
                if (e != null && seen.Add(p.Name)) w.WriteString(p.Name, e.ToString());
            }
        w.WriteEndObject();
    }
}
