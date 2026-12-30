using System.Text.Json.Nodes;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace BSharp.Tools;

// Quick fixes for B#'s diagnostics, and formatting.
public sealed partial class LanguageServer
{
    private static JsonNode Format(Document doc, LinePositionSpan? range)
    {
        IEnumerable<TextChange> changes = Formatter.Changes(doc.Tree);
        if (range is { } r) changes = changes.Where(c => doc.Text.Lines.GetLinePosition(c.Span.Start).Line is var l && l >= r.Start.Line && l <= r.End.Line);
        return changes.Select(c => (JsonNode)Edit(doc.Text, c.Span, c.NewText!)).ToJson();
    }

    private sealed record Fix(string Title, List<(SyntaxTree Tree, TextChange Change)> Changes, bool Preferred = false);

    private static JsonNode CodeActions(RequestContext c, JsonNode? p)
    {
        var r = new JsonArray();
        var only = p.At("context", "only").Items().Select(x => x.GetValue<string>()).ToList();
        bool Wants(string kind) => only.Count == 0 || only.Any(o => kind == o || kind.StartsWith(o + "."));
        void Add(Fix f, string kind, JsonNode? diagnostic)
        {
            var changes = new JsonObject();
            foreach (var g in f.Changes.GroupBy(x => x.Tree))
            {
                if (Workspace.IsLibraryFile(g.Key.FilePath) && !c.Program.IsLibrary) return;
                changes[Positions.Uri(g.Key.FilePath)] = g.Select(x => (JsonNode)Edit(g.Key.GetText(), x.Change.Span, x.Change.NewText!)).ToJson();
            }
            var o = new JsonObject { ["title"] = f.Title, ["kind"] = kind, ["edit"] = new JsonObject { ["changes"] = changes } };
            if (diagnostic != null) o["diagnostics"] = new JsonArray(diagnostic.DeepClone());
            if (f.Preferred) o["isPreferred"] = true;
            r.Add((JsonNode)o);
        }
        if (Wants("quickfix"))
            foreach (var d in p.At("context", "diagnostics").Items())
                foreach (var f in Fixes(c, d.Str("code") ?? "", Positions.Span(c.Doc.Text, Positions.ReadRange(d["range"])), d.Str("message") ?? "")) Add(f, "quickfix", d);
        if (Wants("refactor.rewrite"))
        {
            var span = Positions.Span(c.Doc.Text, Positions.ReadRange(p.At("range")));
            if (ImplementMembers(c, span.Start) is { } i) Add(i, "refactor.rewrite", null);
        }
        return r;
    }

    private static SyntaxNode NodeAt(RequestContext c, TextSpan span)
    {
        var first = Structure.TokenAt(c.Root, span.Start);
        for (var n = first.Parent; n != null; n = n.Parent) if (n.Span.Contains(span)) return n;
        return c.Root;
    }

    private static Fix One(RequestContext c, string title, int at, string insert, bool preferred = false) => new(title, [(c.Tree, new TextChange(new TextSpan(at, 0), insert))], preferred);
    private static Fix Swap(RequestContext c, string title, TextSpan span, string with, bool preferred = false) => new(title, [(c.Tree, new TextChange(span, with))], preferred);

    private static IEnumerable<Fix> Fixes(RequestContext c, string code, TextSpan span, string message)
    {
        var node = NodeAt(c, span);
        var written = c.Doc.Text.ToString(span);
        var quoted = Quoted(message);
        switch (code)
        {
            case "BS1001": // use after move: duplicate where it was moved
                if (quoted.Count > 0)
                    foreach (var m in MovesBefore(node, quoted[0])) yield return Swap(c, $"Clone `{quoted[0]}` instead of moving it", m.Span, m.Expression + ".Clone()");
                break;
            case "BS1002": // change through a read-only borrow
                if (MakeMutable(c, node, span, quoted.FirstOrDefault()) is { } mut) yield return mut;
                break;
            case "BS1003" or "BS1010":
                if (node.AncestorsAndSelf().OfType<CheckedExpressionSyntax>().FirstOrDefault(m => m.Keyword.Text == "move") is { } moved)
                    yield return Swap(c, "Clone it instead of moving it", moved.Span, moved.Expression + ".Clone()", true);
                if (code == "BS1003" && node.DescendantNodesAndSelf().OfType<IdentifierNameSyntax>().Select(i => c.Model.GetSymbolInfo(i).Symbol).OfType<IParameterSymbol>().FirstOrDefault() is { RefKind: RefKind.None } p && p.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() is ParameterSyntax ps)
                    yield return new Fix($"Take `{p.Name}` by `move`", [(ps.SyntaxTree, new TextChange(new TextSpan(ps.Type!.SpanStart, 0), "move "))]);
                break;
            case "BS1004" or "BS1006":
                if (node is ExpressionSyntax value && code == "BS1006") yield return One(c, "Return a copy with `.Clone()`", span.End, ".Clone()");
                break;
            case "BS1007": // an owner is required
                yield return One(c, $"Transfer with `move {written}`", span.Start, "move ", true);
                yield return One(c, $"Duplicate with `{written}.Clone()`", span.End, ".Clone()");
                break;
            case "BS1009":
                if (!written.StartsWith("mut ")) yield return One(c, "Pass with `mut`", span.Start, "mut ", true);
                break;
            case "BS1011":
                if (node.AncestorsAndSelf().OfType<LambdaExpressionSyntax>().FirstOrDefault() is { } lambda) yield return One(c, "Move the captured values into the closure", lambda.SpanStart, "move ", true);
                break;
            case "BS2001" when quoted.Count > 1:
                if (AddClause(c, node, "needs", quoted[1]) is { } needs) yield return needs;
                break;
            case "BS3001" when quoted.Count > 0:
                if (AddClause(c, node, "fails", quoted[0]) is { } fails) yield return fails;
                break;
            case "BS3002":
                yield return One(c, "Propagate the error with `?`", span.End, "?", true);
                break;
            case "BS5001":
                if (AddCases(c, node) is { } cases) yield return cases;
                break;
            case "CS1620" or "CS1615" or "CS1503" when node.AncestorsAndSelf().OfType<ArgumentSyntax>().FirstOrDefault() is { } arg:
                if (code == "CS1620") yield return One(c, "Pass with `mut`", arg.SpanStart, "mut ", true);
                if (code == "CS1615" && arg.RefKindKeyword.Text == "mut") yield return Swap(c, "Remove `mut`", TextSpan.FromBounds(arg.RefKindKeyword.SpanStart, arg.Expression.SpanStart), "", true);
                break;
            case "CS0246" or "CS0103":
                foreach (var ns in NamespacesWith(c, written.Split('<')[0])) yield return AddUsing(c, ns);
                break;
            case "CS0535":
                if (ImplementMembers(c, span.Start) is { } i) yield return i with { Preferred = true };
                break;
        }
    }

    private static List<string> Quoted(string message)
    {
        var parts = message.Split('`');
        return [.. parts.Where((_, i) => i % 2 == 1)];
    }

    private static IEnumerable<CheckedExpressionSyntax> MovesBefore(SyntaxNode use, string name)
    {
        var body = use.AncestorsAndSelf().FirstOrDefault(a => a is MethodDeclarationSyntax or LocalFunctionStatementSyntax or CompilationUnitSyntax or ConstructorDeclarationSyntax or AccessorDeclarationSyntax);
        return body?.DescendantNodes().OfType<CheckedExpressionSyntax>().Where(m => m.Keyword.Text == "move" && m.Expression.ToString() == name).Reverse() ?? [];
    }

    private static Fix? MakeMutable(RequestContext c, SyntaxNode node, TextSpan span, string? name)
    {
        if (name is "this" || name?.StartsWith("this.") == true || Structure.TokenAt(c.Root, span.Start) is var t && Symbols.At(c.Program, t) is IFieldSymbol or IPropertySymbol && node.AncestorsAndSelf().OfType<MemberAccessExpressionSyntax>().All(m => m.Expression is ThisExpressionSyntax))
            return node.FirstAncestorOrSelf<MethodDeclarationSyntax>() is { } m ? One(c, $"Mark `{m.Identifier.Text}` as `mut`", m.ReturnType.SpanStart is var at && m.ReturnType.Span.IsEmpty ? m.Identifier.SpanStart : ReturnStart(m), "mut ", true) : null;
        var root = name?.Split('.', '[', '(')[0] ?? c.Doc.Text.ToString(span).Split('.', '[', '(')[0];
        var method = Structure.EnclosingFunction(node) ?? node.FirstAncestorOrSelf<ConstructorDeclarationSyntax>();
        var ps = method switch { MethodDeclarationSyntax m => m.ParameterList, LocalFunctionStatementSyntax l => l.ParameterList, ConstructorDeclarationSyntax k => k.ParameterList, _ => null };
        if (ps?.Parameters.FirstOrDefault(p => p.Identifier.ValueText == root) is not { Type: { } type } parameter || c.Model.GetDeclaredSymbol(parameter) is not { ContainingSymbol: IMethodSymbol owner } symbol) return null;
        // The word is repeated at every call.
        var changes = new List<(SyntaxTree, TextChange)> { (c.Tree, new TextChange(new TextSpan(Structure.WrittenTokens(type).First().SpanStart, 0), "mut ")) };
        foreach (var r in Symbols.References(c.Program, Symbols.Family(c.Program, owner), owner.Name, c.Program.Documents.Select(d => d.Tree)))
        {
            var call = r.Parent!.AncestorsAndSelf().OfType<InvocationExpressionSyntax>().FirstOrDefault(i => i.Expression.Span.End == r.Span.End);
            if (call?.ArgumentList.Arguments.ElementAtOrDefault(symbol.Ordinal) is { NameColon: null } a && a.RefKindKeyword.IsKind(SyntaxKind.None)) changes.Add((a.SyntaxTree, new TextChange(new TextSpan(a.SpanStart, 0), "mut ")));
        }
        return new Fix($"Borrow `{root}` with `mut`", changes, true);
    }

    private static int ReturnStart(MethodDeclarationSyntax m) => Structure.WrittenTokens(m.ReturnType).First().SpanStart;

    /// <summary>Adds a type to the `needs` or `fails` clause of the enclosing function.</summary>
    private static Fix? AddClause(RequestContext c, SyntaxNode node, string word, string type)
    {
        var f = Structure.EnclosingFunction(node);
        var (ps, clauses, name) = f switch
        {
            MethodDeclarationSyntax m => (m.ParameterList, m.ConstraintClauses, m.Identifier.Text),
            LocalFunctionStatementSyntax l => (l.ParameterList, l.ConstraintClauses, l.Identifier.Text),
            _ => (null, default, ""),
        };
        if (ps is null || name.Length == 0) return null; // tests and top-level statements have no signature
        var existing = clauses.FirstOrDefault(x => x.WhereKeyword.Text == word);
        if (existing != null) return One(c, $"Add `{type}` to `{word}` of `{name}`", existing.Span.End, ", " + type, true);
        // `needs` is written before `fails`.
        int at = word == "fails" && clauses.FirstOrDefault(x => x.WhereKeyword.Text == "needs") is { } n ? n.Span.End : ps.Span.End;
        return One(c, $"Declare `{word} {type}` in `{name}`", at, $" {word} {type}", true);
    }

    private static Fix? AddCases(RequestContext c, SyntaxNode node)
    {
        var text = c.Doc.Text;
        string IndentAt(int position) { var l = text.Lines.GetLineFromPosition(position).ToString(); return l[..(l.Length - l.TrimStart().Length)]; }
        static string Pattern(INamedTypeSymbol t) => t.Name + ((SymbolFacts.Syntax(t) as RecordDeclarationSyntax)?.ParameterList is { } p ? "(" + string.Join(", ", p.Parameters.Select(x => "var " + Lower(x.Identifier.ValueText))) + ")" : "");
        List<string> Missing(ExpressionSyntax governed)
        {
            var type = Symbols.Bare(c.Model.GetTypeInfo(governed).Type);
            var used = CoveredCases(governed);
            if (type is INamedTypeSymbol { TypeKind: TypeKind.Enum } e)
            {
                var written = governed.Parent!.DescendantNodes().OfType<ConstantPatternSyntax>().Select(x => x.Expression.GetLastToken().ValueText).Concat(governed.Parent.DescendantNodes().OfType<CaseSwitchLabelSyntax>().Select(x => x.Value.GetLastToken().ValueText)).ToHashSet();
                return [.. e.GetMembers().OfType<IFieldSymbol>().Where(f => f.IsConst && !written.Contains(f.Name)).Select(f => e.Name + "." + f.Name)];
            }
            return [.. Symbols.Cases(type).Where(t => !used.Contains(t.Name)).Select(Pattern)];
        }
        if (node.FirstAncestorOrSelf<SwitchExpressionSyntax>() is { } x)
        {
            var missing = Missing(x.GoverningExpression);
            if (missing.Count == 0) return null;
            bool wide = text.Lines.GetLineFromPosition(x.OpenBraceToken.SpanStart) != text.Lines.GetLineFromPosition(x.CloseBraceToken.SpanStart);
            var indent = IndentAt(x.CloseBraceToken.SpanStart);
            var arms = missing.Select(m => m + " => default!").ToList();
            bool comma = x.Arms.Count == 0 || x.Arms.SeparatorCount == x.Arms.Count;
            int at = x.Arms.Count == 0 ? x.OpenBraceToken.Span.End : comma ? x.Arms.GetSeparator(x.Arms.Count - 1).Span.End : x.Arms[^1].Span.End;
            return One(c, "Add the missing cases", at, (comma ? "" : ",") + string.Concat(arms.Select((a, i) => (wide ? "\n" + indent + "    " : " ") + a + (wide || i < arms.Count - 1 ? "," : ""))), true);
        }
        if (node.FirstAncestorOrSelf<SwitchStatementSyntax>() is { } s)
        {
            var missing = Missing(s.Expression);
            if (missing.Count == 0) return null;
            bool wide = text.Lines.GetLineFromPosition(s.OpenBraceToken.SpanStart) != text.Lines.GetLineFromPosition(s.CloseBraceToken.SpanStart);
            var indent = IndentAt(s.CloseBraceToken.SpanStart);
            if (!wide) return One(c, "Add the missing cases", s.CloseBraceToken.SpanStart, string.Concat(missing.Select(m => $"case {m}: break; ")), true);
            int at = s.Sections.Count == 0 ? s.OpenBraceToken.Span.End : s.Sections[^1].Span.End;
            return One(c, "Add the missing cases", at, string.Concat(missing.Select(m => $"\n{indent}    case {m}:\n{indent}        break;")), true);
        }
        return null;
    }

    private static IEnumerable<string> NamespacesWith(RequestContext c, string name)
    {
        var used = c.Doc.Root.Usings.Select(u => u.Name?.ToString()).ToHashSet();
        return Symbols.AllTypes(c.Program).Where(t => t.Name == name && t.ContainingType is null && t.DeclaredAccessibility == Accessibility.Public && !t.ContainingNamespace.IsGlobalNamespace)
            .Select(t => t.ContainingNamespace.ToDisplayString()).Where(n => !used.Contains(n)).Distinct().Order(StringComparer.Ordinal);
    }

    private static Fix AddUsing(RequestContext c, string ns)
    {
        var usings = c.Doc.Root.Usings;
        if (usings.Count > 0) return One(c, $"Add `using {ns};`", usings[^1].Span.End, $"\nusing {ns};", true);
        var first = Structure.WrittenTokens(c.Root).FirstOrDefault();
        if (first.Text == "namespace" && c.Doc.Root.Members[0] is FileScopedNamespaceDeclarationSyntax f) return One(c, $"Add `using {ns};`", f.SemicolonToken.Span.End, $"\n\nusing {ns};", true);
        return One(c, $"Add `using {ns};`", 0, $"using {ns};\n\n", true);
    }

    /// <summary>Writes the members of a service or interface that a type still lacks.</summary>
    private static Fix? ImplementMembers(RequestContext c, int position)
    {
        var token = Structure.TokenAt(c.Root, position);
        var decl = token.Parent?.AncestorsAndSelf().OfType<TypeDeclarationSyntax>().FirstOrDefault(t => !Structure.IsWrapper(t));
        if (decl is null or InterfaceDeclarationSyntax || position > decl.OpenBraceToken.SpanStart && !decl.OpenBraceToken.IsKind(SyntaxKind.None) || c.Model.GetDeclaredSymbol(decl) is not INamedTypeSymbol type) return null;
        var missing = type.AllInterfaces.SelectMany(i => i.GetMembers()).Where(m => m.IsAbstract && m is IMethodSymbol { MethodKind: MethodKind.Ordinary } or IPropertySymbol && type.FindImplementationForInterfaceMember(m) is null)
            .Concat(Bases(type).SelectMany(b => b.GetMembers()).Where(m => m.IsAbstract && !type.IsAbstract && m is IMethodSymbol { MethodKind: MethodKind.Ordinary } && !type.GetMembers(m.Name).Any(x => x.IsOverride))).ToList();
        if (missing.Count == 0) return null;
        var line = c.Doc.Text.Lines.GetLineFromPosition(decl.SpanStart).ToString();
        var indent = line[..(line.Length - line.TrimStart().Length)];
        var body = string.Concat(missing.Select(m => "\n" + indent + "    public " + Stub(m)));
        var what = type.AllInterfaces.Any(i => i.IsService()) ? "Implement the service" : "Implement the missing members";
        if (decl.OpenBraceToken.Span.IsEmpty)
        {
            var span = decl.SemicolonToken.Span.IsEmpty ? new TextSpan(decl.Span.End, 0) : decl.SemicolonToken.Span;
            return Swap(c, what, span, $"\n{indent}{{{body}\n{indent}}}");
        }
        bool sameLine = c.Doc.Text.Lines.GetLineFromPosition(decl.OpenBraceToken.SpanStart).LineNumber == c.Doc.Text.Lines.GetLineFromPosition(decl.CloseBraceToken.SpanStart).LineNumber;
        int at = decl.Members.Count > 0 ? decl.Members[^1].Span.End : decl.OpenBraceToken.Span.End;
        if (!sameLine) return One(c, what, at, body);
        int close = decl.CloseBraceToken.SpanStart, from = close;
        while (from > at && c.Doc.Text[from - 1] == ' ') from--;
        return Swap(c, what, TextSpan.FromBounds(from, close), body + "\n" + indent);
    }

    private static string Stub(ISymbol m)
    {
        var over = m.ContainingType.TypeKind == TypeKind.Interface ? "" : "override ";
        if (m is IPropertySymbol p) return $"{Display.Type(p.Type)} {p.Name} {{ get;{(p.SetMethod != null ? " set;" : "")} }}";
        // Services are used through an exclusive borrow, so their methods may always change the layer.
        bool mut = Signature.IsMut((IMethodSymbol)m.OriginalDefinition);
        var signature = Display.Signature(m, container: false);
        if (mut && !signature.StartsWith("mut ")) signature = "mut " + signature;
        return over + signature + (((IMethodSymbol)m).ReturnsVoid ? " { }" : " => default!;");
    }
}
