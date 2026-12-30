using System.Text.Json.Nodes;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace BSharp.Tools;

// The shape of a file: symbols, folding, selection, tests, tokens and hints.
public sealed partial class LanguageServer
{
    // ---- symbols ----

    private static (string Name, int Kind, IEnumerable<SyntaxNode> Children)? Outline(SyntaxNode n)
    {
        if (Structure.IsTest(n, out var test)) return ($"test \"{test}\"", 12, []);
        return n switch
        {
            RecordDeclarationSyntax { Keyword.Text: "" } r => (r.Identifier.Text + r.ParameterList, 22, []),
            UnionDeclarationSyntax u => (u.Identifier.Text + u.TypeParameterList, 10, u.Members),
            ExtensionBlockDeclarationSyntax e => ("extension" + e.ParameterList, 3, e.Members),
            StructDeclarationSyntax { Keyword.Text: "type" } r => (r.Identifier.Text, 23, []),
            TypeDeclarationSyntax t => (t.Identifier.Text + t.TypeParameterList, t switch { InterfaceDeclarationSyntax => 11, StructDeclarationSyntax => 23, RecordDeclarationSyntax { ClassOrStructKeyword.Text: "struct" } => 23, _ => 5 }, t.Members),
            EnumDeclarationSyntax e => (e.Identifier.Text, 10, e.Members),
            EnumMemberDeclarationSyntax m => (m.Identifier.Text, 22, []),
            DelegateDeclarationSyntax d => (d.Identifier.Text, 5, []),
            MethodDeclarationSyntax m => (m.Identifier.Text + m.TypeParameterList + Parameters(m.ParameterList), m.Parent is TypeDeclarationSyntax p && !Structure.IsWrapper(p) ? 6 : 12, []),
            LocalFunctionStatementSyntax m => (m.Identifier.Text + m.TypeParameterList + Parameters(m.ParameterList), 12, []),
            ConstructorDeclarationSyntax c => (c.Identifier.Text + Parameters(c.ParameterList), 9, []),
            DestructorDeclarationSyntax d => ("~" + d.Identifier.Text + "()", 6, []),
            OperatorDeclarationSyntax o => ("operator " + o.OperatorToken.Text, 25, []),
            ConversionOperatorDeclarationSyntax o => ("operator " + o.Type, 25, []),
            PropertyDeclarationSyntax p => (p.Identifier.Text, 7, []),
            IndexerDeclarationSyntax => ("this[]", 7, []),
            VariableDeclaratorSyntax v => (v.Identifier.Text, v.Parent?.Parent is FieldDeclarationSyntax f && f.Modifiers.Any(SyntaxKind.ConstKeyword) ? 14 : 8, []),
            _ => null,
        };
    }

    private static string Parameters(ParameterListSyntax p) => "(" + string.Join(", ", p.Parameters.Select(x => (x.Modifiers.ToString() + " " + x.Type).Trim())) + ")";

    private static IEnumerable<SyntaxNode> Expand(SyntaxNode n) => n switch
    {
        ClassDeclarationSyntax c when Structure.IsWrapper(c) => c.Members,
        FieldDeclarationSyntax f => f.Declaration.Variables,
        GlobalStatementSyntax { Statement: LocalFunctionStatementSyntax f } => [f],
        FileScopedNamespaceDeclarationSyntax f => f.Members.SelectMany(Expand),
        GlobalStatementSyntax or IncompleteMemberSyntax => [],
        _ => [n],
    };

    private static JsonNode DocumentSymbols(Document doc)
    {
        JsonNode? One(SyntaxNode n)
        {
            if (n is NamespaceDeclarationSyntax ns) return Item(ns.Name.ToString(), 3, ns, ns.Members);
            return Outline(n) is { } o && o.Name.Length > 0 ? Item(o.Name, o.Kind, n, o.Children) : null;
        }
        JsonNode Item(string name, int kind, SyntaxNode n, IEnumerable<SyntaxNode> children) => new JsonObject
        {
            ["name"] = name, ["kind"] = kind, ["range"] = Positions.Json(doc.Text, Structure.Declaration(n).Span), ["selectionRange"] = Positions.Json(doc.Text, Structure.NameSpan(n)),
            ["children"] = children.SelectMany(Expand).Select(One).Where(x => x != null).ToJson(),
        };
        return doc.Root.Members.SelectMany(Expand).Select(One).Where(x => x != null).ToJson();
    }

    private JsonNode WorkspaceSymbols(string query)
    {
        var r = new JsonArray();
        void Walk(Document d, SyntaxNode n, string? container)
        {
            foreach (var x in Expand(n))
            {
                if (x is NamespaceDeclarationSyntax ns) { foreach (var m in ns.Members) Walk(d, m, ns.Name.ToString()); continue; }
                if (Outline(x) is not { } o) continue;
                if (Matches(o.Name, query) && r.Count < 500)
                    r.Add((JsonNode)new JsonObject { ["name"] = o.Name, ["kind"] = o.Kind, ["containerName"] = container, ["location"] = new JsonObject { ["uri"] = Positions.Uri(d.Path), ["range"] = Positions.Json(d.Text, Structure.NameSpan(x)) } });
                foreach (var m in o.Children) Walk(d, m, o.Name);
            }
        }
        foreach (var d in _workspace.AllDocuments().ToList()) foreach (var m in d.Root.Members) Walk(d, m, null);
        return r;
    }

    /// <summary>The letters of the query appear in order.</summary>
    private static bool Matches(string name, string query)
    {
        int i = 0;
        foreach (char c in name) if (i < query.Length && char.ToLowerInvariant(c) == char.ToLowerInvariant(query[i])) i++;
        return i == query.Length;
    }

    // ---- folding and selection ----

    private static JsonNode Folding(Document doc)
    {
        var r = new JsonArray();
        var lines = doc.Text.Lines;
        void Add(int from, int to, string? kind)
        {
            int a = lines.GetLineFromPosition(from).LineNumber, b = lines.GetLineFromPosition(to).LineNumber;
            if (kind is null) b--; // keep the closing brace visible
            if (b <= a) return;
            var o = new JsonObject { ["startLine"] = a, ["endLine"] = b };
            if (kind != null) o["kind"] = kind;
            r.Add((JsonNode)o);
        }
        var open = new Stack<SyntaxToken>();
        foreach (var t in Structure.WrittenTokens(doc.Root))
        {
            if (t.Text is "{" or "[" or "(") open.Push(t);
            else if (t.Text is "}" or "]" or ")" && open.TryPop(out var o)) Add(o.SpanStart, t.SpanStart, null);
        }
        if (doc.Root.Usings is { Count: > 1 } u) Add(u[0].SpanStart, u[^1].Span.End, "imports");
        int first = -1;
        for (int i = 0; i <= lines.Count; i++)
        {
            bool comment = i < lines.Count && lines[i].ToString().TrimStart().StartsWith("//");
            if (comment && first < 0) first = i;
            if (!comment && first >= 0) { Add(lines[first].Start, lines[i - 1].Start, "comment"); first = -1; }
        }
        foreach (var t in doc.Root.DescendantTrivia()) if (t.IsKind(SyntaxKind.MultiLineCommentTrivia)) Add(t.SpanStart, t.Span.End, "comment");
        return r;
    }

    private static JsonNode SelectionRanges(Document doc, JsonNode? positions) => positions.Items().Select(p =>
    {
        var token = Structure.TokenAt(doc.Root, Positions.Offset(doc.Text, p));
        var spans = new List<TextSpan> { token.Span };
        for (var n = token.Parent; n != null; n = n.Parent)
            if (n.Span != spans[^1] && n.Span.Contains(spans[^1])) spans.Add(n.Span);
        JsonObject? outer = null;
        foreach (var s in Enumerable.Reverse(spans))
        {
            var o = new JsonObject { ["range"] = Positions.Json(doc.Text, s) };
            if (outer != null) o["parent"] = outer;
            outer = o;
        }
        return (JsonNode?)outer;
    }).ToJson();

    // ---- tests ----

    private static JsonNode DocumentTests(Document doc) => Structure.Tests(doc.Root)
        .Select(t => (JsonNode)new JsonObject { ["name"] = t.Name, ["range"] = Positions.Json(doc.Text, t.Node.Span) }).ToJson();

    private JsonNode WorkspaceTests() => _workspace.AllDocuments().ToList().Select(d => (d, DocumentTests(d))).Where(x => ((JsonArray)x.Item2).Count > 0)
        .Select(x => (JsonNode)new JsonObject { ["uri"] = Positions.Uri(x.d.Path), ["tests"] = x.Item2 }).ToJson();

    private static JsonNode CodeLens(Document doc)
    {
        var r = new JsonArray();
        void Add(TextSpan at, string title, string command, params string[] args)
            => r.Add((JsonNode)new JsonObject { ["range"] = Positions.Json(doc.Text, at), ["command"] = new JsonObject { ["title"] = title, ["command"] = command, ["arguments"] = args.Select(a => (JsonNode)a).ToJson() } });
        var uri = Positions.Uri(doc.Path);
        SyntaxNode? main = doc.Root.Members.FirstOrDefault(m => m is GlobalStatementSyntax);
        main ??= Structure.Members(doc.Root).SelectMany(m => m is TypeDeclarationSyntax t ? t.Members : [m]).OfType<MethodDeclarationSyntax>().FirstOrDefault(m => m.Identifier.Text == "Main");
        if (main != null)
        {
            var at = main is MethodDeclarationSyntax m ? m.Identifier.Span : main.GetFirstToken().Span;
            Add(at, "Run", "bsharp.run", uri);
            Add(at, "Debug", "bsharp.debug", uri);
        }
        foreach (var (node, name) in Structure.Tests(doc.Root))
        {
            var at = Structure.NameSpan(node);
            Add(at, "Run test", "bsharp.runTest", uri, name);
            Add(at, "Debug test", "bsharp.debugTest", uri, name);
        }
        return r;
    }

    // ---- semantic tokens ----

    private static readonly string[] s_tokenTypes = ["keyword", "class", "struct", "interface", "enum", "enumMember", "typeParameter", "parameter", "variable", "property", "method", "function", "namespace", "operator", "decorator", "type"];
    private static readonly string[] s_tokenModifiers = ["declaration", "static", "readonly", "defaultLibrary", "mutable", "moved"];

    private static JsonNode SemanticTokens(RequestContext c, TextSpan? range)
    {
        var data = new List<int>();
        int line = 0, column = 0;
        foreach (var t in Structure.WrittenTokens(c.Root))
        {
            if (range is { } r && !r.IntersectsWith(t.Span)) continue;
            if (Classify(c, t) is not var (type, modifiers)) continue;
            var p = c.Doc.Text.Lines.GetLinePosition(t.SpanStart);
            data.Add(p.Line - line);
            data.Add(p.Line == line ? p.Character - column : p.Character);
            data.Add(t.Span.Length);
            data.Add(Array.IndexOf(s_tokenTypes, type));
            data.Add(modifiers.Sum(m => 1 << Array.IndexOf(s_tokenModifiers, m)));
            (line, column) = (p.Line, p.Character);
        }
        return new JsonObject { ["data"] = data.Select(n => (JsonNode)n).ToJson() };
    }

    private static (string Type, List<string> Modifiers)? Classify(RequestContext c, SyntaxToken t)
    {
        if (t.Text == "@derive") return ("decorator", []);
        if (Words.IsKeyword(t)) return ("keyword", []);
        if (t.Text == "?") return t.ValueText == "Propagate" ? ("operator", []) : null;
        if (!t.IsKind(SyntaxKind.IdentifierToken)) return null;
        if (Symbols.At(c.Program, t) is not { } s) return t.Text is "var" or "when" or "and" or "or" or "not" ? ("keyword", []) : null;
        if (t.Text == "var" && s.Name != "var") return ("keyword", []);
        var m = new List<string>();
        if (Symbols.IsDeclaration(t)) m.Add("declaration");
        if (s.IsStatic && s is not INamedTypeSymbol) m.Add("static");
        if (s is IFieldSymbol { IsReadOnly: true } or IFieldSymbol { IsConst: true } or IPropertySymbol { IsReadOnly: true } or ILocalSymbol { IsConst: true }) m.Add("readonly");
        if (s is IParameterSymbol { RefKind: RefKind.Ref } or ILocalSymbol { RefKind: RefKind.Ref } || s is IMethodSymbol f && Signature.Modifier(f.OriginalDefinition, "mut")) m.Add("mutable");
        if (t.Parent?.Parent is CheckedExpressionSyntax { Keyword.Text: "move" }) m.Add("moved");
        if (!c.Program.IsLibrary && SymbolKey.Of(s) is { } key && Workspace.IsLibraryFile(key.Path)) m.Add("defaultLibrary");
        return (s switch
        {
            INamedTypeSymbol n when n.IsSumCase() => "enumMember",
            IMethodSymbol { MethodKind: MethodKind.Constructor } k when k.ContainingType.IsSumCase() => "enumMember",
            INamedTypeSymbol n => Kind(n),
            IMethodSymbol { MethodKind: MethodKind.Constructor } k => Kind(k.ContainingType),
            IMethodSymbol { MethodKind: MethodKind.LocalFunction } => "function",
            IMethodSymbol x => Display.IsGlobals(x.ContainingType) ? "function" : "method",
            IPropertySymbol => "property",
            IFieldSymbol { ContainingType.TypeKind: TypeKind.Enum } => "enumMember",
            IFieldSymbol => "property",
            IParameterSymbol => "parameter",
            ITypeParameterSymbol => "typeParameter",
            INamespaceSymbol => "namespace",
            ILocalSymbol => "variable",
            _ => "variable",
        }, m);
        static string Kind(INamedTypeSymbol n) => n.IsUnion || n.TypeKind == TypeKind.Enum ? "enum" : n.TypeKind switch { TypeKind.Interface => "interface", TypeKind.Struct => "struct", TypeKind.Delegate => "type", _ => "class" };
    }

    // ---- hints ----

    private JsonNode InlayHints(RequestContext c, TextSpan range)
    {
        var r = new JsonArray();
        var borrowed = _diagnostics.ResultFor(c.Doc.Path)?.Borrowed;
        void Hint(int position, string label, int kind, bool left, bool right)
            => r.Add((JsonNode)new JsonObject { ["position"] = Positions.Json(c.Doc.Text.Lines.GetLinePosition(position)), ["label"] = label, ["kind"] = kind, ["paddingLeft"] = left, ["paddingRight"] = right });
        void Local(SyntaxToken id, ITypeSymbol? type)
        {
            if (id.Span.IsEmpty || type is null or IErrorTypeSymbol) return;
            var t = Display.Type(Symbols.Inferred(c.Model, id.Parent!, type));
            if (borrowed?.Contains((c.Doc.Path, id.SpanStart)) == true && !t.StartsWith("view ")) t = "view " + t;
            Hint(id.Span.End, ": " + t, 1, false, false);
        }
        foreach (var n in c.Root.DescendantNodes(n => n.FullSpan.IntersectsWith(range)))
        {
            if (!n.Span.IntersectsWith(range)) continue;
            switch (n)
            {
                case VariableDeclarationSyntax { Type: IdentifierNameSyntax { Identifier.Text: "var" } } d:
                    foreach (var v in d.Variables)
                        if (!IsObvious(v.Initializer?.Value) || borrowed?.Contains((c.Doc.Path, v.Identifier.SpanStart)) == true) Local(v.Identifier, (c.Model.GetDeclaredSymbol(v) as ILocalSymbol)?.Type);
                    break;
                case ForEachStatementSyntax { Type: IdentifierNameSyntax { Identifier.Text: "var" } } f:
                    Local(f.Identifier, c.Model.GetDeclaredSymbol(f)?.Type);
                    break;
                case SingleVariableDesignationSyntax { Parent: VarPatternSyntax or DeclarationExpressionSyntax { Type: IdentifierNameSyntax { Identifier.Text: "var" } } or ParenthesizedVariableDesignationSyntax } v:
                    Local(v.Identifier, (c.Model.GetDeclaredSymbol(v) as ILocalSymbol)?.Type);
                    break;
                case LambdaExpressionSyntax l:
                    foreach (var p in l is SimpleLambdaExpressionSyntax s ? [s.Parameter] : ((ParenthesizedLambdaExpressionSyntax)l).ParameterList.Parameters.AsEnumerable())
                        if (p.Type is null) Local(p.Identifier, c.Model.GetDeclaredSymbol(p)?.Type);
                    break;
                case ArgumentSyntax { NameColon: null, Parent: ArgumentListSyntax { Parent: { } call } list } a when a.Expression is LiteralExpressionSyntax && !a.Span.IsEmpty:
                    if (c.Model.GetSymbolInfo(call).Symbol is IMethodSymbol { Parameters.Length: > 1 } m && list.Arguments.IndexOf(a) is var i && i < m.Parameters.Length && !m.Parameters[i].IsParams && m.Parameters[i].Name.Length > 1)
                        Hint(a.SpanStart, m.Parameters[i].Name + ":", 2, false, true);
                    break;
            }
        }
        return r;
    }

    /// <summary>The initialiser already shows the type.</summary>
    private static bool IsObvious(ExpressionSyntax? e) => e is ObjectCreationExpressionSyntax or LiteralExpressionSyntax or CastExpressionSyntax or DefaultExpressionSyntax or InterpolatedStringExpressionSyntax or ArrayCreationExpressionSyntax;
}
