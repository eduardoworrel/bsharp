using System.Text.Json.Nodes;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace BSharp.Tools;

// Hover, go to, references, rename and hierarchies.
public sealed partial class LanguageServer
{
    private static JsonObject Markdown(string code, string text)
        => new() { ["kind"] = "markdown", ["value"] = (code.Length > 0 ? $"```bsharp\n{code}\n```" : "") + (text.Length > 0 ? (code.Length > 0 ? "\n\n" : "") + text : "") };

    private JsonNode? Hover(RequestContext c)
    {
        if (c.Token.Span.IsEmpty || !c.Token.Span.IntersectsWith(c.Position)) return null;
        var range = Positions.Json(c.Doc.Text, c.Token.Span);
        if (Words.Help(c.Token) is { } help) return new JsonObject { ["contents"] = Markdown("", help), ["range"] = range };
        if (c.Symbol is not { } s) return null;
        var code = Display.Signature(s);
        if (s is ILocalSymbol { RefKind: RefKind.None, IsConst: false } l && l.DeclaringSyntaxReferences.FirstOrDefault() is { } d) code = $"{Display.Type(Symbols.Inferred(c.Program.Model(d.SyntaxTree), d.GetSyntax(), l.Type))} {l.Name}";
        if (s is ILocalSymbol && _diagnostics.ResultFor(c.Doc.Path) is { } r
            && s.Locations is [{ IsInSource: true } at, ..] && r.Borrowed.Contains((at.SourceTree!.FilePath, at.SourceSpan.Start)) && !code.StartsWith("view ")) code = "view " + code;
        var prefix = s switch { ILocalSymbol => "(local) ", IParameterSymbol => "(parameter) ", ITypeParameterSymbol => "(type parameter) ", INamedTypeSymbol t when t.IsSumCase() => "(case) ", _ => "" };
        return new JsonObject { ["contents"] = Markdown(prefix + code, Symbols.Documentation(s)), ["range"] = range };
    }

    private static JsonNode? Locations(IEnumerable<Location> all)
    {
        var l = all.Where(x => x.IsInSource && File.Exists(x.SourceTree!.FilePath) || x.IsInSource && x.SourceTree!.FilePath.Length > 0 && x.SourceTree.FilePath[0] != '<')
            .DistinctBy(x => (x.SourceTree!.FilePath, x.SourceSpan)).Select(x => (JsonNode)Positions.LocationJson(x)).ToJson();
        return l.Count == 0 ? null : l;
    }

    private JsonNode? Definition(RequestContext c) => c.Symbol is { } s ? Locations(Symbols.Declarations(s)) : null;

    private JsonNode? TypeDefinition(RequestContext c)
    {
        var t = c.Symbol switch
        {
            ILocalSymbol l => l.Type, IParameterSymbol p => p.Type, IFieldSymbol f => f.Type, IPropertySymbol p => p.Type, IMethodSymbol m => m.MethodKind == MethodKind.Constructor ? m.ContainingType : m.ReturnType,
            ITypeSymbol x => x, _ => null,
        };
        while (Symbols.Bare(t) is { } bare)
        {
            if (bare is IArrayTypeSymbol a) t = a.ElementType;
            else if (bare is INamedTypeSymbol n && (n.IsSystem("Nullable", 1) || n.IsSystem("Result", 2) || n.IsSystem("Option", 1))) t = n.TypeArguments[0];
            else { t = bare; break; }
        }
        return t is null ? null : Locations(Symbols.Declarations(t));
    }

    private JsonNode? Implementations(RequestContext c)
    {
        if (c.Symbol is not { } s) return null;
        s = SymbolKey.Definition(s);
        if (s is INamedTypeSymbol type)
        {
            var key = SymbolKey.Of(type);
            return Locations(Symbols.AllTypes(c.Program).Where(t => t.AllInterfaces.Any(i => SymbolKey.Of(i) == key) || Bases(t).Any(b => SymbolKey.Of(b) == key)).SelectMany(Symbols.Declarations));
        }
        var family = Symbols.Family(c.Program, s);
        var own = SymbolKey.Of(s);
        return Locations(Symbols.AllTypes(c.Program).SelectMany(t => t.GetMembers(s.Name)).Where(m => !m.IsAbstract && SymbolKey.Of(m) is { } k && family.Contains(k) && (k != own || family.Count == 1)).SelectMany(Symbols.Declarations));
    }

    private static IEnumerable<INamedTypeSymbol> Bases(INamedTypeSymbol t) { for (var b = t.BaseType; b != null; b = b.BaseType) yield return b; }

    /// <summary>Programs of the workspace that can mention a symbol declared in the given files.</summary>
    private IEnumerable<CodeProgram> ProgramsMentioning(CodeProgram start, HashSet<SymbolKey> keys, string name)
    {
        var seen = new HashSet<CodeProgram> { start };
        yield return start;
        bool library = keys.Any(k => Workspace.IsLibraryFile(k.Path));
        foreach (var d in _workspace.AllDocuments().ToList())
        {
            if (!d.Text.ToString().Contains(name, StringComparison.Ordinal)) continue;
            if (_workspace.ProgramOf(d.Path) is { } p && (library || keys.Any(k => p.Contains(k.Path))) && seen.Add(p)) yield return p;
        }
    }

    private List<SyntaxToken> AllReferences(RequestContext c, ISymbol s, out HashSet<SymbolKey> keys)
    {
        var family = keys = Symbols.Family(c.Program, s);
        var name = NameOf(s);
        // Names local to a function stay in this file.
        if (s is ILocalSymbol or ILabelSymbol or ITypeParameterSymbol or IMethodSymbol { MethodKind: MethodKind.LocalFunction }) return [.. Symbols.References(c.Program, family, name, [c.Tree])];
        return [.. ProgramsMentioning(c.Program, family, name).SelectMany(p => Symbols.References(p, family, name, p.AllTrees)).DistinctBy(t => (t.SyntaxTree!.FilePath, t.SpanStart))];
    }

    private static string NameOf(ISymbol s) { s = SymbolKey.Definition(s); return s is IMethodSymbol { MethodKind: MethodKind.Constructor or MethodKind.Destructor } ? s.ContainingType.Name : s.Name; }

    private JsonNode? FindReferences(RequestContext c, bool declaration)
        => c.Symbol is not { } s ? null : AllReferences(c, s, out _).Where(t => declaration || !Symbols.IsDeclaration(t)).Select(t => (JsonNode)Positions.LocationJson(t.GetLocation())).ToJson();

    private JsonNode? Highlights(RequestContext c)
    {
        if (c.Symbol is not { } s) return null;
        return Symbols.References(c.Program, Symbols.Family(c.Program, s), NameOf(s), [c.Tree])
            .Select(t => (JsonNode)new JsonObject { ["range"] = Positions.Json(c.Doc.Text, t.Span), ["kind"] = IsWrite(t) ? 3 : 2 }).ToJson();
    }

    private static bool IsWrite(SyntaxToken t)
    {
        if (Symbols.IsDeclaration(t)) return true;
        SyntaxNode? n = t.Parent;
        while (n?.Parent is MemberAccessExpressionSyntax m && m.Name == n) n = m;
        return n?.Parent switch
        {
            AssignmentExpressionSyntax a => a.Left == n,
            PostfixUnaryExpressionSyntax u => u.OperatorToken.Text is "++" or "--",
            PrefixUnaryExpressionSyntax u => u.OperatorToken.Text is "++" or "--",
            ArgumentSyntax a => a.RefKindKeyword.Text is "mut" or "out",
            CheckedExpressionSyntax c => c.Keyword.Text == "move",
            _ => false,
        };
    }

    private void CheckRenamable(RequestContext c)
    {
        if (c.Symbol is not { } s) throw new RequestError("there is no symbol to rename here");
        if (s is INamespaceSymbol) throw new RequestError("namespaces cannot be renamed");
        if (Symbols.Declarations(s).FirstOrDefault() is not { } at) throw new RequestError($"`{s.Name}` has no declaration in the source");
        if (Workspace.IsLibraryFile(at.SourceTree!.FilePath) && !c.Program.IsLibrary) throw new RequestError($"`{s.Name}` belongs to the base library");
        if (at.SourceTree.FilePath.StartsWith(PackageCache.Root + Path.DirectorySeparatorChar, StringComparison.Ordinal)) throw new RequestError($"`{s.Name}` belongs to a package that is not part of this workspace");
        if (NameOf(s) != c.Token.ValueText) throw new RequestError("place the cursor on a name");
    }

    private JsonNode? PrepareRename(RequestContext c)
    {
        CheckRenamable(c);
        return new JsonObject { ["range"] = Positions.Json(c.Doc.Text, c.Token.Span), ["placeholder"] = c.Token.ValueText };
    }

    private JsonNode? Rename(RequestContext c, string to)
    {
        CheckRenamable(c);
        if (!SyntaxFacts.IsValidIdentifier(to)) throw new RequestError($"`{to}` is not a valid name");
        if (SyntaxFacts.GetKeywordKind(to) != SyntaxKind.None || Words.Contains(to)) throw new RequestError($"`{to}` is a keyword");
        var refs = AllReferences(c, c.Symbol!, out var keys);
        if (keys.Any(k => Workspace.IsLibraryFile(k.Path)) && !c.Program.IsLibrary) throw new RequestError($"`{c.Symbol!.Name}` implements a member of the base library and must keep its name");
        var changes = new JsonObject();
        foreach (var f in refs.GroupBy(t => t.SyntaxTree!.FilePath))
            changes[Positions.Uri(f.Key)] = f.Select(t => (JsonNode)Edit(t.SyntaxTree!.GetText(), t.Span, to)).ToJson();
        return new JsonObject { ["changes"] = changes };
    }

    private static JsonObject Edit(SourceText text, TextSpan span, string newText) => new() { ["range"] = Positions.Json(text, span), ["newText"] = newText };

    // ---- hierarchies ----

    private static JsonObject HierarchyItem(ISymbol s, int kind, Location at)
    {
        var node = SymbolKey.Definition(s).DeclaringSyntaxReferences[0].GetSyntax();
        var text = at.SourceTree!.GetText();
        return new JsonObject { ["name"] = NameOf(s), ["kind"] = kind, ["detail"] = Display.Signature(s), ["uri"] = Positions.Uri(at.SourceTree.FilePath), ["range"] = Positions.Json(text, node.Span), ["selectionRange"] = Positions.Json(text, at.SourceSpan) };
    }

    private RequestContext? ItemContext(JsonNode? item) => Positions.Path(item.Str("uri")) is { } path ? Context(path, item.At("selectionRange", "start")) : null;

    private JsonNode? PrepareCallHierarchy(RequestContext c) => c.Symbol is IMethodSymbol m && Symbols.Declarations(m).FirstOrDefault() is { } at ? new JsonArray(HierarchyItem(m, 12, at)) : null;

    private JsonNode? IncomingCalls(JsonNode? item)
    {
        if (ItemContext(item) is not { Symbol: IMethodSymbol m } c) return null;
        var callers = new Dictionary<SymbolKey, (ISymbol Symbol, Location At, List<SyntaxToken> Calls)>();
        foreach (var t in AllReferences(c, m, out _))
        {
            if (Symbols.IsDeclaration(t) || Caller(c, t.Parent!) is not { } s || SymbolKey.Of(s) is not { } key || Symbols.Declarations(s).FirstOrDefault() is not { } at) continue;
            if (!callers.TryGetValue(key, out var x)) callers[key] = x = (s, at, []);
            x.Calls.Add(t);
        }
        return callers.Values.Select(x => (JsonNode)new JsonObject { ["from"] = HierarchyItem(x.Symbol, 12, x.At), ["fromRanges"] = x.Calls.Select(t => (JsonNode)Positions.Json(t.SyntaxTree!.GetText(), t.Span)).ToJson() }).ToJson();
    }

    private ISymbol? Caller(RequestContext c, SyntaxNode n)
    {
        var program = c.Program.AllTrees.Contains(n.SyntaxTree) ? c.Program : _workspace.ProgramOf(n.SyntaxTree.FilePath)!;
        var f = n.Ancestors().FirstOrDefault(a => a is MemberDeclarationSyntax and not (BaseTypeDeclarationSyntax or GlobalStatementSyntax or BaseNamespaceDeclarationSyntax) or LocalFunctionStatementSyntax);
        return f is null ? null : Symbols.Declared(program.Model(n.SyntaxTree), f);
    }

    private JsonNode? OutgoingCalls(JsonNode? item)
    {
        if (ItemContext(item) is not { Symbol: IMethodSymbol m } c || SymbolKey.Definition(m).DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() is not { } node) return null;
        var calls = new Dictionary<SymbolKey, (ISymbol Symbol, Location At, List<SyntaxToken> Calls)>();
        foreach (var t in Structure.WrittenTokens(node))
        {
            if (!t.IsKind(SyntaxKind.IdentifierToken) || Symbols.IsDeclaration(t) || Symbols.At(c.Program, t) is not IMethodSymbol s || SymbolKey.Of(s) is not { } key || Symbols.Declarations(s).FirstOrDefault() is not { } at) continue;
            if (!calls.TryGetValue(key, out var x)) calls[key] = x = (s, at, []);
            x.Calls.Add(t);
        }
        return calls.Values.Select(x => (JsonNode)new JsonObject { ["to"] = HierarchyItem(x.Symbol, 12, x.At), ["fromRanges"] = x.Calls.Select(t => (JsonNode)Positions.Json(t.SyntaxTree!.GetText(), t.Span)).ToJson() }).ToJson();
    }

    private static int TypeKindOf(INamedTypeSymbol t) => t.TypeKind switch { TypeKind.Interface => 11, TypeKind.Enum => 10, TypeKind.Struct => t.IsUnion ? 10 : 23, _ => 5 };

    private JsonNode? PrepareTypeHierarchy(RequestContext c)
    {
        var t = c.Symbol as INamedTypeSymbol ?? (c.Symbol as IMethodSymbol is { MethodKind: MethodKind.Constructor } k ? k.ContainingType : null);
        return t != null && Symbols.Declarations(t).FirstOrDefault() is { } at ? new JsonArray(HierarchyItem(t, TypeKindOf(t), at)) : null;
    }

    private static JsonNode TypeItems(IEnumerable<INamedTypeSymbol> ts) => ts.Where(t => t.SpecialType == SpecialType.None).Select(t => (t, Symbols.Declarations(t).FirstOrDefault())).Where(x => x.Item2 != null)
        .Select(x => (JsonNode)HierarchyItem(x.t, TypeKindOf(x.t), x.Item2!)).ToJson();

    private JsonNode? SuperTypes(JsonNode? item) => ItemContext(item)?.Symbol is INamedTypeSymbol t ? TypeItems([.. t.BaseType is { } b ? new[] { b } : [], .. t.Interfaces]) : null;

    private JsonNode? SubTypes(JsonNode? item)
    {
        if (ItemContext(item) is not { Symbol: INamedTypeSymbol t } c) return null;
        var key = SymbolKey.Of(t);
        return TypeItems(Symbols.AllTypes(c.Program).Where(x => x.Interfaces.Any(i => SymbolKey.Of(i) == key) || x.BaseType is { } b && SymbolKey.Of(b) == key));
    }
}
