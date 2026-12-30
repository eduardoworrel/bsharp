using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace BSharp.Tools;

/// <summary>The tree as the author wrote it: without the declarations and tokens that the rewriter inserts.</summary>
internal static class Structure
{
    public static bool IsInserted(this SyntaxToken t) => t.Span.IsEmpty;

    /// <summary>Wrapper created for a file-level function (`Globals`) or a file-level test.</summary>
    public static bool IsWrapper(SyntaxNode n) => n is ClassDeclarationSyntax c && c.Identifier.IsInserted();

    /// <summary>File-level declarations, looking through namespaces and inserted wrappers.</summary>
    public static IEnumerable<MemberDeclarationSyntax> Members(CompilationUnitSyntax root) => root.Members.SelectMany(Flatten);

    private static IEnumerable<MemberDeclarationSyntax> Flatten(MemberDeclarationSyntax m) => m switch
    {
        BaseNamespaceDeclarationSyntax n => n.Members.SelectMany(Flatten),
        ClassDeclarationSyntax c when IsWrapper(c) => c.Members,
        _ => [m],
    };

    public static bool IsTest(SyntaxNode n, out string name)
    {
        name = "";
        if (n is not MethodDeclarationSyntax m || !m.Identifier.IsInserted()) return false;
        var a = m.AttributeLists.SelectMany(l => l.Attributes).FirstOrDefault(a => a.Name is IdentifierNameSyntax { Identifier.Text: "test" });
        if (a?.ArgumentList?.Arguments is not [{ Expression: LiteralExpressionSyntax lit }, ..]) return false;
        name = lit.Token.ValueText;
        return true;
    }

    public static IEnumerable<(MethodDeclarationSyntax Node, string Name)> Tests(SyntaxNode root)
        => root.DescendantNodes(n => n is not BlockSyntax).OfType<MethodDeclarationSyntax>().Select(m => (m, IsTest(m, out var name) ? name : null)).Where(t => t.Item2 != null)!;

    /// <summary>The token the author wrote at a position. At the end of a word, that word.</summary>
    public static SyntaxToken TokenAt(SyntaxNode root, int position)
    {
        position = Math.Clamp(position, 0, root.FullSpan.End);
        var t = Written(root, position);
        if (IsWord(t) && t.Span.IntersectsWith(position)) return t;
        if (position > 0 && Written(root, position - 1) is var before && IsWord(before) && before.Span.End == position) return before;
        return t;
    }

    private static bool IsWord(SyntaxToken t) => t.Span.Length > 0 && (char.IsLetter(t.Text[0]) || t.Text[0] is '_' or '@' or '?');

    private static SyntaxToken Written(SyntaxNode root, int position)
    {
        if (position >= root.FullSpan.End) return root.GetLastToken(includeZeroWidth: true);
        var t = root.FindToken(position);
        while (t.IsInserted() && !t.IsKind(SyntaxKind.EndOfFileToken) && !t.FullSpan.Contains(position))
        {
            var next = t.GetNextToken(includeZeroWidth: true);
            if (next.IsKind(SyntaxKind.None) || next.FullSpan.Start > position) break;
            t = next;
        }
        return t;
    }

    /// <summary>Last token the author wrote that ends at or before a position.</summary>
    public static SyntaxToken TokenBefore(SyntaxNode root, int position)
    {
        var t = position >= root.FullSpan.End ? root.GetLastToken(includeZeroWidth: true) : root.FindToken(position);
        while (!t.IsKind(SyntaxKind.None) && (t.IsInserted() || t.Span.End > position)) t = t.GetPreviousToken(includeZeroWidth: true);
        return t;
    }

    /// <summary>Tokens with text, in source order.</summary>
    public static IEnumerable<SyntaxToken> WrittenTokens(SyntaxNode root) => root.DescendantTokens(descendIntoTrivia: false).Where(t => t.Span.Length > 0);

    /// <summary>The whole declaration a name belongs to: a field's statement rather than its declarator.</summary>
    public static SyntaxNode Declaration(SyntaxNode n) => n is VariableDeclaratorSyntax { Parent.Parent: FieldDeclarationSyntax or EventFieldDeclarationSyntax } v ? v.Parent!.Parent! : n;

    /// <summary>The span of a declaration's name.</summary>
    public static TextSpan NameSpan(SyntaxNode n)
    {
        if (IsTest(n, out _)) return ((MethodDeclarationSyntax)n).AttributeLists[0].Attributes[0].ArgumentList!.Arguments[0].Span;
        var id = n switch
        {
            BaseTypeDeclarationSyntax t => t.Identifier,
            DelegateDeclarationSyntax d => d.Identifier,
            MethodDeclarationSyntax m => m.Identifier,
            ConstructorDeclarationSyntax c => c.Identifier,
            DestructorDeclarationSyntax d => d.Identifier,
            PropertyDeclarationSyntax p => p.Identifier,
            EventDeclarationSyntax e => e.Identifier,
            IndexerDeclarationSyntax i => i.ThisKeyword,
            OperatorDeclarationSyntax o => o.OperatorToken,
            ConversionOperatorDeclarationSyntax c => c.OperatorKeyword,
            VariableDeclaratorSyntax v => v.Identifier,
            ParameterSyntax p => p.Identifier,
            TypeParameterSyntax p => p.Identifier,
            EnumMemberDeclarationSyntax e => e.Identifier,
            LocalFunctionStatementSyntax f => f.Identifier,
            SingleVariableDesignationSyntax d => d.Identifier,
            ForEachStatementSyntax f => f.Identifier,
            CatchDeclarationSyntax c => c.Identifier,
            LabeledStatementSyntax l => l.Identifier,
            NamespaceDeclarationSyntax { Name: var x } => x.GetLastToken(),
            FileScopedNamespaceDeclarationSyntax { Name: var x } => x.GetLastToken(),
            UsingDirectiveSyntax { Alias: { } a } => a.Name.Identifier,
            _ => n.GetFirstToken(),
        };
        return id.IsInserted() ? n.Span : id.Span;
    }

    /// <summary>Text of the `///` or `//` lines right above a declaration.</summary>
    public static string Documentation(SyntaxNode declaration)
    {
        declaration = Declaration(declaration);
        if (declaration is ParameterSyntax or TypeParameterSyntax or SingleVariableDesignationSyntax || declaration.Parent is null) return "";
        var text = declaration.SyntaxTree.GetText();
        int start = Structure.WrittenTokens(declaration).FirstOrDefault().SpanStart;
        int line = text.Lines.GetLineFromPosition(start).LineNumber - 1;
        var lines = new List<string>();
        for (; line >= 0; line--)
        {
            var s = text.Lines[line].ToString().Trim();
            if (!s.StartsWith("//")) break;
            lines.Insert(0, s.TrimStart('/').Trim());
        }
        return string.Join("\n", lines);
    }

    /// <summary>The function whose signature the author would edit to cover code at this node.</summary>
    public static SyntaxNode? EnclosingFunction(SyntaxNode n) => n.AncestorsAndSelf().FirstOrDefault(a => a is MethodDeclarationSyntax or LocalFunctionStatementSyntax);
}
