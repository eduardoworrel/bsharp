using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace BSharp.Tools;

/// <summary>
/// Normalises indentation and spacing. It never adds, removes or joins lines of code, and never changes a token:
/// where to break a line stays the author's choice.
/// </summary>
public static class Formatter
{
    private const int Unit = 4;

    public static string Format(string text, string path = "")
    {
        var source = SourceText.From(text);
        return source.WithChanges(Changes(CSharpSyntaxTree.ParseText(source, Frontend.ParseOptions, path))).ToString();
    }

    /// <summary>The whitespace edits that format a file, or none if they would change its tokens.</summary>
    public static List<TextChange> Changes(SyntaxTree tree)
    {
        var text = tree.GetText();
        var changes = new Pass(tree.GetRoot(), text).Run();
        if (changes.Count == 0) return changes;
        var after = CSharpSyntaxTree.ParseText(text.WithChanges(changes), (CSharpParseOptions)tree.Options, tree.FilePath);
        return Structure.WrittenTokens(tree.GetRoot()).Select(t => t.Text).SequenceEqual(Structure.WrittenTokens(after.GetRoot()).Select(t => t.Text)) ? changes : [];
    }

    private sealed class Pass(SyntaxNode root, SourceText text)
    {
        private sealed record Open(SyntaxToken Token, int Line, int Item);

        private readonly List<TextChange> _changes = [];
        private readonly Dictionary<int, int> _indent = []; // new indentation of each line that starts with code
        private readonly Stack<Open> _open = new();

        private int LineOf(int position) => text.Lines.GetLineFromPosition(position).LineNumber;
        private int OldIndent(int line)
        {
            var l = text.Lines[line];
            int n = 0;
            for (int i = l.Start; i < l.End; i++) { if (text[i] == ' ') n++; else if (text[i] == '\t') n += Unit - n % Unit; else break; }
            return n;
        }
        private int IndentOf(int line) => _indent.TryGetValue(line, out int n) ? n : OldIndent(line);

        private void Replace(int from, int to, string with)
        {
            if (to - from == with.Length && text.ToString(TextSpan.FromBounds(from, to)) == with) return;
            _changes.Add(new TextChange(TextSpan.FromBounds(from, to), with));
        }

        private void SetIndent(int line, int indent)
        {
            _indent[line] = indent;
            var l = text.Lines[line];
            int e = l.Start;
            while (e < l.End && text[e] is ' ' or '\t') e++;
            Replace(l.Start, e, new string(' ', indent));
        }

        public List<TextChange> Run()
        {
            var previous = default(SyntaxToken);
            bool fresh = true;      // the next token starts an item (statement, declaration, arm...)
            int item = 0;           // line where the current item started
            int end = 0;
            foreach (var t in Structure.WrittenTokens(root))
            {
                bool text = t.IsKind(SyntaxKind.InterpolatedStringTextToken); // may be exactly a bracket
                bool newLine = previous.Span.Length == 0 || LineOf(end) != LineOf(t.SpanStart);
                bool closes = !text && t.Text is ("}" or "]" or ")") && _open.Count > 0 && Matches(_open.Peek().Token.Text, t.Text);
                bool starts = fresh && !closes;
                int line = LineOf(t.SpanStart);
                if (newLine)
                {
                    int indent = closes ? IndentOf(_open.Peek().Line) : Indent(t, starts, item);
                    Between(end, t.SpanStart, closes ? IndentOf(_open.Peek().Line) + Unit : indent, starts || closes);
                    if (FirstOnLine(t)) SetIndent(line, indent);
                }
                else if (Gap(previous, t) is { } gap && OnlySpaces(end, t.SpanStart)) Replace(end, t.SpanStart, gap);
                else if (!OnlySpaces(end, t.SpanStart)) Between(end, t.SpanStart, 0, false);
                if (starts) item = line;
                if (closes) item = _open.Pop().Item; // back in the item that the bracket is part of
                if (!text && t.Text is "{" or "(" or "[") _open.Push(new(t, line, item));
                fresh = Ends(t);
                previous = t;
                end = t.Span.End;
            }
            Between(end, text.Length, 0, true);
            FileEnd();
            return [.. _changes.OrderBy(c => c.Span.Start)];
        }

        private static bool Matches(string open, string close) => (open, close) is ("{", "}") or ("(", ")") or ("[", "]");
        private bool FirstOnLine(SyntaxToken t) => OnlySpaces(text.Lines.GetLineFromPosition(t.SpanStart).Start, t.SpanStart);
        private bool OnlySpaces(int from, int to) { for (; from < to; from++) if (text[from] is not (' ' or '\t')) return false; return true; }

        private int Indent(SyntaxToken t, bool starts, int item)
        {
            int line = LineOf(t.SpanStart);
            // The brace that opens a body lines up with the line where its owner starts, which may be nested in the current item.
            if (t.Text == "{" && !starts && IsBody(t)) return IndentOf(Math.Max(item, LineOf((t.Parent is BlockSyntax or InitializerExpressionSyntax ? t.Parent.Parent! : t.Parent!).SpanStart)));
            int outer = _open.Count == 0 ? 0 : IndentOf(_open.Peek().Line) + Unit;
            if (starts && (_open.Count == 0 || _open.Peek().Token.Text == "{"))
            {
                bool section = _open.Count > 0 && _open.Peek().Token.Parent is SwitchStatementSyntax && t.Parent?.AncestorsAndSelf().Any(a => a is SwitchLabelSyntax && a.GetFirstToken() == t) != true;
                // The block of a whole section lines up with its label.
                return section && !(t.Text == "{" && t.Parent is BlockSyntax { Parent: SwitchSectionSyntax { Statements.Count: 1 } }) ? outer + Unit : outer;
            }
            if (t.Text is "else" or "catch" or "finally") return IndentOf(item);
            // Continuation: keep the author's alignment when it is at least one step deeper than where it hangs from.
            int anchor = _open.Count > 0 && _open.Peek().Line > item ? _open.Peek().Line : item;
            if (_open.Count > 0 && _open.Peek().Token.Text != "{") anchor = _open.Peek().Line;
            int old = OldIndent(line) - OldIndent(anchor);
            return IndentOf(anchor) + (old >= Unit ? old : Unit);
        }

        private static bool IsBody(SyntaxToken t) => t.Parent is BlockSyntax { Parent: not LambdaExpressionSyntax } or TypeDeclarationSyntax or EnumDeclarationSyntax or NamespaceDeclarationSyntax or SwitchStatementSyntax or AccessorListSyntax
            or SwitchExpressionSyntax or InitializerExpressionSyntax or BlockSyntax;

        /// <summary>The next token starts a new item.</summary>
        private static bool Ends(SyntaxToken t) => t.Text switch
        {
            ";" => t.Parent is not ForStatementSyntax,
            "{" => t.Parent is not InterpolationSyntax,
            "}" => t.Parent is BlockSyntax { Parent: not AnonymousFunctionExpressionSyntax } or TypeDeclarationSyntax or EnumDeclarationSyntax or NamespaceDeclarationSyntax or SwitchStatementSyntax || t.Parent is AccessorListSyntax && !t.GetNextToken().IsKind(SyntaxKind.EqualsToken),
            "," => t.Parent is EnumDeclarationSyntax or InitializerExpressionSyntax or SwitchExpressionSyntax or RecordDeclarationSyntax or PropertyPatternClauseSyntax or AnonymousObjectCreationExpressionSyntax,
            ":" => t.Parent is SwitchLabelSyntax or LabeledStatementSyntax,
            "]" => t.Parent is AttributeListSyntax,
            ")" => t.Parent is AttributeArgumentListSyntax { Parent: AttributeSyntax { Name: IdentifierNameSyntax { Identifier.Text: "@derive" } } },
            _ => false,
        };

        /// <summary>Lines between two tokens: comments, blank lines and trailing spaces.</summary>
        private void Between(int from, int to, int indent, bool item)
        {
            int first = LineOf(from), last = LineOf(to);
            // A comment after code on the same line keeps its alignment, but not glued to the code.
            if (from > 0 && from < to && text[from] == '/' ) Replace(from, from, " ");
            int blank = 0;
            for (int n = first; n <= last; n++)
            {
                var l = text.Lines[n];
                int e = l.End;
                int stop = Math.Max(l.Start, from);
                if (n < last || to == text.Length)
                {
                    while (e > stop && text[e - 1] is ' ' or '\t') e--;
                    if (InsideBlockComment(l.Start) && n > first) { blank = 0; if (e < l.End) Replace(e, l.End, ""); continue; }
                    if (e < l.End && l.End <= to) Replace(e, l.End, "");
                }
                if (n == first && from > l.Start) continue;
                bool empty = OnlySpaces(l.Start, l.End);
                if (empty && n < last) { if (++blank > 1) Replace(l.Start, l.EndIncludingLineBreak, ""); continue; }
                blank = 0;
                if (empty || n == last && to < text.Length) continue;
                int s = l.Start;
                while (s < l.End && text[s] is ' ' or '\t') s++;
                if (text[s] == '/' && s + 1 < l.End && text[s + 1] is '/' or '*' && !InsideBlockComment(l.Start) && item) SetIndent(n, indent);
            }
        }

        private bool InsideBlockComment(int position)
        {
            var t = root.FindTrivia(position);
            return t.IsKind(SyntaxKind.MultiLineCommentTrivia) && t.SpanStart < position && position < t.Span.End;
        }

        private void FileEnd()
        {
            int e = text.Length;
            while (e > 0 && text[e - 1] is ' ' or '\t' or '\r' or '\n') e--;
            _changes.RemoveAll(c => c.Span.Start >= e);
            if (e > 0) Replace(e, text.Length, "\n");
        }

        /// <summary>The space between two tokens on one line, or null to leave it alone.</summary>
        private static string? Gap(SyntaxToken a, SyntaxToken b)
        {
            if (InString(a) || InString(b)) return null;
            if (b.Text is "," or ";") return a.Text == ";" ? null : "";
            if (a.Text == ",") return b.Text is "]" or ">" or ")" ? null : " ";
            if (a.Text == ";") return b.Text is ")" ? null : " ";
            if (a.Text is "(" or "[" || b.Text is ")" or "]") return "";
            if (a.Text == "{") return b.Text == "}" ? null : " ";
            if (b.Text is "}" or "{") return " ";
            if (a.Text == "." || b.Text == ".") return "";
            if (IsInfix(a) || IsInfix(b)) return " ";
            if (b.Text == "(")
            {
                if (a.Text is "scope" && Words.IsKeyword(a) || a.Text is "if" or "for" or "foreach" or "while" or "switch" or "catch" or "provide" or "using" or "is" or "in" or "return" or "fail" or "and" or "or" or "not" or "when") return " ";
                if (b.Parent is ArgumentListSyntax || b.Parent is AttributeArgumentListSyntax || b.Parent is ParameterListSyntax { Parent: MemberDeclarationSyntax or LocalFunctionStatementSyntax }) return a.IsKind(SyntaxKind.StringLiteralToken) ? null : "";
            }
            if (b.Text == "[" && b.Parent is BracketedArgumentListSyntax) return "";
            return null;
        }

        private static bool InString(SyntaxToken t) => t.Parent is InterpolationSyntax or InterpolatedStringExpressionSyntax or InterpolationFormatClauseSyntax or InterpolationAlignmentClauseSyntax or InterpolatedStringTextSyntax;

        private static bool IsInfix(SyntaxToken t) => t.Parent switch
        {
            BinaryExpressionSyntax b => b.OperatorToken == t,
            AssignmentExpressionSyntax a => a.OperatorToken == t,
            EqualsValueClauseSyntax e => e.EqualsToken == t,
            ArrowExpressionClauseSyntax a => a.ArrowToken == t,
            LambdaExpressionSyntax l => l.ArrowToken == t,
            SwitchExpressionArmSyntax s => s.EqualsGreaterThanToken == t,
            ConditionalExpressionSyntax c => c.QuestionToken == t || c.ColonToken == t,
            BinaryPatternSyntax p => p.OperatorToken == t,
            BaseListSyntax b => b.ColonToken == t,
            StructDeclarationSyntax { Keyword.Text: "type" } => t.Text == "=",
            _ => false,
        };
    }
}
