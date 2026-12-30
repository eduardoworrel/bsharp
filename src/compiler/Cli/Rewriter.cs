using System.Text;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace BSharp;

/// <summary>Something the person has to look at.</summary>
public sealed record RewriteNote(string File, int Line, string Text);

/// <summary>The files being rewritten, bound again after each rule so that every rule sees the result of the ones before.</summary>
public sealed class RewriteSet(IReadOnlyDictionary<string, string> texts, Func<IReadOnlyList<SyntaxTree>, CSharpCompilation> bind)
{
    public SortedDictionary<string, string> Texts { get; } = new(texts.ToDictionary(), StringComparer.Ordinal);
    public List<RewriteNote> Notes { get; } = [];
    private CSharpCompilation? _bound;

    public CSharpCompilation Bound => _bound ??= bind([.. Texts.Select(t => Frontend.Parse(t.Value, t.Key))]);

    /// <summary>Gives each file to the rule, which returns its changes. Returns how many there were.</summary>
    public int Each(Func<CompilationUnitSyntax, SemanticModel, IEnumerable<TextChange>> rule)
    {
        int n = 0;
        var c = Bound;
        foreach (var t in c.SyntaxTrees.Where(t => Texts.ContainsKey(t.FilePath)).ToList())
        {
            // A change inside another is dropped; the outer one was made with it in mind.
            var changes = new List<TextChange>();
            foreach (var x in rule(t.GetCompilationUnitRoot(), c.GetSemanticModel(t)).OrderBy(x => x.Span.Start).ThenByDescending(x => x.Span.Length))
                if (changes.Count == 0 || x.Span.Start >= changes[^1].Span.End && x.Span != changes[^1].Span) changes.Add(x);
            if (changes.Count == 0) continue;
            n += changes.Count;
            Texts[t.FilePath] = t.GetText().WithChanges(changes).ToString();
            _bound = null;
        }
        return n;
    }

    public void Note(SyntaxNode at, string text)
    {
        var p = at.GetLocation().GetLineSpan();
        var n = new RewriteNote(p.Path, p.StartLinePosition.Line + 1, text);
        if (!Notes.Contains(n)) Notes.Add(n);
    }
}

public abstract class RewriteRule { public abstract int Run(RewriteSet set); }

internal static class SymbolNames
{
    private static readonly SymbolDisplayFormat s_plain = new(typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameAndContainingTypesAndNamespaces);
    /// <summary>Name with its namespace and without type arguments.</summary>
    public static string Full(ISymbol s) => s.OriginalDefinition.ToDisplayString(s_plain);
    public static (string Before, string Last) Split(string name) => name.LastIndexOf('.') is var i && i < 0 ? ("", name) : (name[..i], name[(i + 1)..]);
    public static bool Is(ITypeSymbol? t, string full)
    {
        if (t is IErrorTypeSymbol or null) return false;
        if (t.ToDisplayString() == full) return true;
        for (var b = t; b != null; b = b.BaseType) if (Full(b) == full) return true;
        return t.AllInterfaces.Any(i => Full(i) == full);
    }
    public static bool TypeExists(Compilation c, string full)
    {
        var (before, last) = Split(full);
        INamespaceOrTypeSymbol at = c.GlobalNamespace;
        foreach (var p in before.Split('.', StringSplitOptions.RemoveEmptyEntries))
        {
            if (at.GetMembers(p).OfType<INamespaceOrTypeSymbol>().FirstOrDefault() is not { } next) return false;
            at = next;
        }
        return at.GetTypeMembers(last).Length > 0;
    }
}

/// <summary>
/// Renames a type or a member by meaning, not by text. The code may be bound against a library where the old name no longer exists,
/// so a name that means nothing is judged by what it is asked of.
/// </summary>
public sealed class RenameRule(string from, string to, bool? member) : RewriteRule
{
    public override int Run(RewriteSet set)
    {
        var (owner, old) = SymbolNames.Split(from);
        bool isMember = member ?? (SymbolNames.TypeExists(set.Bound, owner) && !SymbolNames.TypeExists(set.Bound, from));
        return isMember ? set.Each((root, model) => Members(root, model, owner, old)) : set.Each((root, model) => Types(root, model, owner, old));
    }

    private IEnumerable<TextChange> Members(CompilationUnitSyntax root, SemanticModel model, string owner, string old)
    {
        if (to.Contains('.')) throw new CliError($"rename of `{from}`: a member's new name has no dots");
        foreach (var t in root.DescendantTokens().Where(t => t.IsKind(SyntaxKind.IdentifierToken) && t.ValueText == old))
        {
            bool hit;
            if (t.Parent is SimpleNameSyntax n)
            {
                var info = model.GetSymbolInfo(n);
                var s = info.Symbol ?? info.CandidateSymbols.FirstOrDefault();
                hit = s != null ? s.ContainingType is { } c && Belongs(s, c, owner) : Asked(n, model) is { } receiver && SymbolNames.Is(receiver, owner);
            }
            else hit = t.Parent != null && model.GetDeclaredSymbol(t.Parent) is { ContainingType: { } c } d && (SymbolNames.Full(c) == owner || Belongs(d, c, owner) || d is IMethodSymbol { IsOverride: true } && SymbolNames.Is(c, owner));
            if (hit) yield return new(t.Span, to);
        }
    }

    private static bool Belongs(ISymbol s, INamedTypeSymbol c, string owner)
    {
        if (SymbolNames.Full(c) == owner) return true;
        for (var o = (s as IMethodSymbol)?.OverriddenMethod ?? (s as IPropertySymbol)?.OverriddenProperty as ISymbol; o != null; o = (o as IMethodSymbol)?.OverriddenMethod ?? (o as IPropertySymbol)?.OverriddenProperty as ISymbol)
            if (SymbolNames.Full(o.ContainingType) == owner) return true;
        return c.AllInterfaces.Where(i => SymbolNames.Full(i) == owner).SelectMany(i => i.GetMembers(s.Name)).Any(m => SymbolEqualityComparer.Default.Equals(c.FindImplementationForInterfaceMember(m), s));
    }

    /// <summary>The type whose member a name asks for.</summary>
    private static ITypeSymbol? Asked(SimpleNameSyntax n, SemanticModel model)
    {
        ITypeSymbol? Of(ExpressionSyntax e) => model.GetSymbolInfo(e).Symbol as INamedTypeSymbol ?? model.GetTypeInfo(e).Type;
        switch (n.Parent)
        {
            case MemberAccessExpressionSyntax m when m.Name == n: return Of(m.Expression);
            case MemberBindingExpressionSyntax b: return b.Ancestors().OfType<ConditionalAccessExpressionSyntax>().FirstOrDefault(x => x.WhenNotNull.Span.Contains(b.Span)) is { } ca
                ? Of(ca.Expression) is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } o ? o.TypeArguments[0] : Of(ca.Expression) : null;
            case AssignmentExpressionSyntax { Parent: InitializerExpressionSyntax { Parent: ExpressionSyntax made } } a when a.Left == n: return model.GetTypeInfo(made).Type;
            case NameColonSyntax { Parent: SubpatternSyntax { Parent.Parent: PatternSyntax p } }: return model.GetTypeInfo(p).ConvertedType;
            case QualifiedNameSyntax or AliasQualifiedNameSyntax: return null;
        }
        // Alone, it asks the type it is written in.
        return n.FirstAncestorOrSelf<TypeDeclarationSyntax>() is { } d ? model.GetDeclaredSymbol(d) : null;
    }

    private IEnumerable<TextChange> Types(CompilationUnitSyntax root, SemanticModel model, string owner, string old)
    {
        var (space, name) = to.Contains('.') ? SymbolNames.Split(to) : (owner, to);
        // Attributes are written without their last word.
        var shortOld = old.EndsWith("Attribute") ? old[..^9] : old;
        var shortNew = old.EndsWith("Attribute") && name.EndsWith("Attribute") ? name[..^9] : name;
        HashSet<string> open = ["System", "System.Collections.Generic", "System.Text", .. root.DescendantNodes(n => n is CompilationUnitSyntax or BaseNamespaceDeclarationSyntax).OfType<UsingDirectiveSyntax>().Where(u => u.Alias is null && u.StaticKeyword.RawKind == 0).Select(u => u.NamespaceOrType.ToString())];
        bool needsUsing = false;
        foreach (var t in root.DescendantTokens().Where(t => t.IsKind(SyntaxKind.IdentifierToken) && (t.ValueText == old || t.ValueText == shortOld)).ToList())
        {
            var text = t.ValueText == old ? name : shortNew;
            if (t.Parent is not SimpleNameSyntax n)
            {
                if (t.ValueText == old && t.Parent is BaseTypeDeclarationSyntax or DelegateDeclarationSyntax or ConstructorDeclarationSyntax or DestructorDeclarationSyntax
                    && model.GetDeclaredSymbol(t.Parent) is { } d && SymbolNames.Full(d as INamedTypeSymbol ?? d.ContainingType) == from) yield return new(t.Span, name);
                continue;
            }
            // `Space.Old` is one name.
            var whole = n.Parent switch { QualifiedNameSyntax q when q.Right == n => q, MemberAccessExpressionSyntax m when m.Name == n => m, _ => (SyntaxNode)n };
            var before = whole switch { QualifiedNameSyntax q => q.Left.ToString(), MemberAccessExpressionSyntax m => m.Expression.ToString(), _ => null };
            var info = model.GetSymbolInfo(n);
            var s = info.Symbol ?? info.CandidateSymbols.FirstOrDefault();
            if (s is IMethodSymbol { MethodKind: MethodKind.Constructor }) s = s.ContainingType;
            bool hit = s is null or IErrorTypeSymbol ? before == null ? open.Contains(owner) && IsTypePlace(n) : before == owner : s is INamedTypeSymbol && SymbolNames.Full(s) == from;
            if (!hit) continue;
            if (before != null && before == owner) { yield return new(TextSpan.FromBounds(whole.SpanStart, t.Span.End), space + "." + text); continue; }
            yield return new(t.Span, text);
            needsUsing |= before == null && !open.Contains(space) && space != owner;
        }
        if (needsUsing) yield return new(new(root.Usings.Count > 0 ? root.Usings.Last().FullSpan.End : root.GetFirstToken().SpanStart, 0), $"using {space};\n");
    }

    // A variable or a method of the same name is not the type.
    private static bool IsTypePlace(SimpleNameSyntax n) => n.Parent is not MemberAccessExpressionSyntax m || m.Expression == n;
}

/// <summary>
/// Replaces code by its shape. In a pattern, `$x` stands for any expression, the same one wherever it is repeated, and `$..x` for any
/// number of arguments. Spaces and comments do not matter.
/// </summary>
public sealed class ReplaceRule : RewriteRule
{
    private const string One = "__one_", Many = "__many_";
    private readonly SyntaxNode _pattern;
    private readonly string? _with;
    private readonly string? _note;
    private readonly Dictionary<string, string> _types;

    /// <summary>With `with`, replaces what matches; with `note`, tells the person about it. Types restrict what a placeholder can be.</summary>
    public ReplaceRule(string pattern, string? with, string? note, IReadOnlyDictionary<string, string>? types = null)
    {
        (_with, _note, _types) = (with, note, types?.ToDictionary() ?? []);
        _pattern = Read(pattern);
        var names = _pattern.DescendantTokens().Select(t => t.ValueText).Where(t => t.StartsWith(One) || t.StartsWith(Many)).Select(Bare).ToHashSet();
        if (with != null)
            foreach (Match m in s_holder.Matches(with)) if (!names.Contains(m.Groups[2].Value)) throw new CliError($"`{with}` uses `{m.Value}`, which `{pattern}` does not have");
        foreach (var t in _types.Keys) if (!names.Contains(t)) throw new CliError($"`{pattern}` has no `${t}`");
    }

    private static readonly Regex s_holder = new(@"\$(\.\.)?([A-Za-z_]\w*)", RegexOptions.CultureInvariant);
    private static string Hold(string s) => s_holder.Replace(s, m => (m.Groups[1].Success ? Many : One) + m.Groups[2].Value);
    private static string Bare(string t) => t.StartsWith(One) ? t[One.Length..] : t[Many.Length..];

    private static SyntaxNode Read(string text)
    {
        var held = Hold(text);
        var tree = Frontend.Parse(held.TrimEnd().EndsWith(';') ? $"void F() {{ {held} }}" : $"void F() {{ _ = {held}; }}", "<pattern>");
        if (tree.GetDiagnostics().FirstOrDefault(d => d.Severity == DiagnosticSeverity.Error) is { } bad) throw new CliError($"`{text}` is not an expression or a statement: {bad.GetMessage(System.Globalization.CultureInfo.InvariantCulture)}");
        var block = tree.GetRoot().DescendantNodes().OfType<BlockSyntax>().First();
        if (block.Statements.Count != 1) throw new CliError($"`{text}` must be one expression or one statement");
        return held.TrimEnd().EndsWith(';') ? block.Statements[0] : ((AssignmentExpressionSyntax)((ExpressionStatementSyntax)block.Statements[0]).Expression).Right;
    }

    public override int Run(RewriteSet set) => set.Each((root, model) =>
    {
        var changes = new List<TextChange>();
        Visit(root);
        return changes;

        void Visit(SyntaxNode n)
        {
            if (Try(n) is { } found)
            {
                if (_note != null) set.Note(n, _note);
                if (_with != null) { changes.Add(new(n.Span, Fill(n, found))); return; }
            }
            foreach (var c in n.ChildNodes()) Visit(c);
        }

        Dictionary<string, List<SyntaxNode>>? Try(SyntaxNode n)
        {
            if (n.RawKind != _pattern.RawKind) return null;
            var found = new Dictionary<string, List<SyntaxNode>>();
            if (!Match(_pattern, n, found)) return null;
            foreach (var (name, type) in _types) if (!found[name].All(e => e is ExpressionSyntax x && SymbolNames.Is(model.GetTypeInfo(x).Type, type))) return null;
            return found;
        }

        // The text of a node, with the rule applied inside it.
        string Inside(SyntaxNode n)
        {
            if (Try(n) is { } found) return Fill(n, found);
            var sb = new StringBuilder();
            int at = n.SpanStart;
            var text = root.SyntaxTree.GetText();
            foreach (var c in n.ChildNodes())
            {
                sb.Append(text.ToString(TextSpan.FromBounds(at, c.SpanStart))).Append(Inside(c));
                at = c.Span.End;
            }
            return sb.Append(text.ToString(TextSpan.FromBounds(at, n.Span.End))).ToString();
        }

        string Fill(SyntaxNode n, Dictionary<string, List<SyntaxNode>> found)
        {
            // An operator inside another needs parentheses to keep its meaning.
            var template = Read(_with!);
            var tight = template.DescendantNodesAndSelf().OfType<IdentifierNameSyntax>().Where(i => i.Identifier.ValueText.StartsWith(One) && !Loose(i.Parent)).Select(i => Bare(i.Identifier.ValueText)).ToHashSet();
            var result = s_holder.Replace(_with!, m =>
            {
                var name = m.Groups[2].Value;
                if (m.Groups[1].Success) return string.Join(", ", found[name].Select(Inside));
                var e = found[name][0];
                return tight.Contains(name) && (!Primary(e) || !Primary(template) && Try(e) != null) ? $"({Inside(e)})" : Inside(e);
            });
            return template is ExpressionSyntax t && !Primary(t) && !Loose(n.Parent) ? $"({result})" : result;
        }
    });

    private static bool Primary(SyntaxNode e) => e is not (BinaryExpressionSyntax or ConditionalExpressionSyntax or AssignmentExpressionSyntax or LambdaExpressionSyntax or CastExpressionSyntax or PrefixUnaryExpressionSyntax
        or RangeExpressionSyntax or IsPatternExpressionSyntax or CheckedExpressionSyntax or SwitchExpressionSyntax or WithExpressionSyntax or ThrowExpressionSyntax or QueryExpressionSyntax);
    private static bool Loose(SyntaxNode? parent) => parent is null or ArgumentSyntax or ParenthesizedExpressionSyntax or StatementSyntax or EqualsValueClauseSyntax or ArrowExpressionClauseSyntax or InitializerExpressionSyntax
        or AssignmentExpressionSyntax or InterpolationSyntax or LambdaExpressionSyntax or CollectionElementSyntax or AnonymousObjectMemberDeclaratorSyntax;

    private static bool Match(SyntaxNode p, SyntaxNode n, Dictionary<string, List<SyntaxNode>> found)
    {
        if (p is IdentifierNameSyntax { Identifier.ValueText: var id } && id.StartsWith(One))
        {
            if (n is not ExpressionSyntax) return false;
            if (found.TryGetValue(Bare(id), out var same)) return same[0].IsEquivalentTo(n, false) || SyntaxFactory.AreEquivalent(same[0], n);
            found[Bare(id)] = [n];
            return true;
        }
        if (p.RawKind != n.RawKind) return false;
        var (a, b) = (p.ChildNodesAndTokens(), n.ChildNodesAndTokens());
        if (p is BaseArgumentListSyntax pl && n is BaseArgumentListSyntax nl && pl.Arguments.LastOrDefault()?.Expression is IdentifierNameSyntax { Identifier.ValueText: var rest } && rest.StartsWith(Many))
        {
            int fixedCount = pl.Arguments.Count - 1;
            if (nl.Arguments.Count < fixedCount) return false;
            for (int i = 0; i < fixedCount; i++) if (!Match(pl.Arguments[i], nl.Arguments[i], found)) return false;
            found[Bare(rest)] = [.. nl.Arguments.Skip(fixedCount)];
            return true;
        }
        if (a.Count != b.Count) return false;
        for (int i = 0; i < a.Count; i++)
        {
            if (a[i].IsToken != b[i].IsToken) return false;
            if (a[i].IsToken ? a[i].AsToken().Text != b[i].AsToken().Text : !Match(a[i].AsNode()!, b[i].AsNode()!, found)) return false;
        }
        return true;
    }
}

/// <summary>Tells the person where a symbol is used.</summary>
public sealed class NoteRule(string symbol, string text) : RewriteRule
{
    public override int Run(RewriteSet set)
    {
        var last = SymbolNames.Split(symbol).Last;
        set.Each((root, model) =>
        {
            foreach (var n in root.DescendantNodes().OfType<SimpleNameSyntax>().Where(n => n.Identifier.ValueText == last))
                if ((model.GetSymbolInfo(n).Symbol ?? model.GetSymbolInfo(n).CandidateSymbols.FirstOrDefault()) is not { } s || SymbolNames.Full(s is IMethodSymbol { MethodKind: MethodKind.Constructor } ? s.ContainingType : s) == symbol) set.Note(n, text);
            return [];
        });
        return 0;
    }
}

/// <summary>Rewrites that need more than a rule in a file.</summary>
public static class Passes
{
    public static readonly (string Name, string Text, Func<RewriteSet, int> Run)[] All =
    [
        ("file-scoped-namespace", "`namespace N { ... }` around a whole file becomes `namespace N;`", s => s.Each(Namespace)),
        ("from-csharp", "C# that has a direct B# form: `ref` becomes `mut`, `throw` becomes `fail`, `async` and `await` go away; the rest is listed", FromCSharp),
    ];
    public static RewriteRule? Find(string name) => All.FirstOrDefault(p => p.Name == name).Run is { } run ? new Pass(run) : null;
    private sealed class Pass(Func<RewriteSet, int> run) : RewriteRule { public override int Run(RewriteSet set) => run(set); }

    private static IEnumerable<TextChange> Namespace(CompilationUnitSyntax root, SemanticModel _)
    {
        if (root.Members is not [NamespaceDeclarationSyntax { Members.Count: > 0 } n] || n.Members.Any(m => m is BaseNamespaceDeclarationSyntax) || n.SemicolonToken.Span.Length > 0) yield break;
        var text = root.SyntaxTree.GetText();
        var open = text.Lines.GetLineFromPosition(n.OpenBraceToken.SpanStart);
        var close = text.Lines.GetLineFromPosition(n.CloseBraceToken.SpanStart);
        if (close.ToString().Trim() != "}" || text.ToString(TextSpan.FromBounds(n.OpenBraceToken.Span.End, open.End)).Trim() != "") yield break;
        yield return new(TextSpan.FromBounds(n.Name.Span.End, open.EndIncludingLineBreak), ";\n\n");
        // Lines that begin inside a text that spans lines keep their spaces, because these belong to the text.
        var kept = n.DescendantTokens().Where(t => t.Span.Length > 0 && (t.IsKind(SyntaxKind.StringLiteralToken) || t.IsKind(SyntaxKind.InterpolatedStringTextToken) || t.IsKind(SyntaxKind.Utf8StringLiteralToken))).Select(t => t.Span).ToList();
        for (int i = open.LineNumber + 1; i < close.LineNumber; i++)
        {
            var line = text.Lines[i];
            int spaces = 0;
            while (spaces < 4 && line.Start + spaces < line.End && text[line.Start + spaces] == ' ') spaces++;
            if (spaces == 0 && line.Start < line.End && text[line.Start] == '\t') spaces = 1;
            if (spaces > 0 && !kept.Exists(k => k.Start < line.Start && line.Start < k.End)) yield return new(new(line.Start, spaces), "");
        }
        yield return new(TextSpan.FromBounds(close.Start, close.EndIncludingLineBreak), "");
    }

    private static int FromCSharp(RewriteSet set) => set.Each((root, model) =>
    {
        var changes = new List<TextChange>();
        void Drop(SyntaxToken t) => changes.Add(new(TextSpan.FromBounds(t.SpanStart, t.GetNextToken().SpanStart), ""));
        foreach (var t in root.DescendantTokens())
            switch (t.Kind())
            {
                case SyntaxKind.RefKeyword when t.Parent is ParameterSyntax or ArgumentSyntax: changes.Add(new(t.Span, "mut")); break;
                case SyntaxKind.OutKeyword when t.Parent is ParameterSyntax p: set.Note(p, "B# has no `out`; return a tuple, an `Option<T>` or a value that `fails`"); break;
                case SyntaxKind.OutKeyword when t.Parent is ArgumentSyntax a: set.Note(a, "B# has no `out`; `TryX(out var y)` is usually `X() is Some(var y)`"); break;
                case SyntaxKind.ThrowKeyword when t.Parent is ThrowStatementSyntax { Expression: null }: set.Note(t.Parent, "`throw;` has no direct form; propagate the error with `?`, or `fail` with the caught value"); break;
                case SyntaxKind.ThrowKeyword: changes.Add(new(t.Span, "fail")); break;
                case SyntaxKind.AsyncKeyword: Drop(t); break;
                case SyntaxKind.AwaitKeyword when t.Parent is AwaitExpressionSyntax: Drop(t); break;
                case SyntaxKind.LockKeyword when t.Parent is LockStatementSyntax: set.Note(t.Parent, "B# has no `lock`; keep what it protects in a `Mutex<T>`"); break;
                case SyntaxKind.UsingKeyword when t.Parent is LocalDeclarationStatementSyntax or UsingStatementSyntax: set.Note(t.Parent, "`using` is not needed: a value is freed when its scope ends"); break;
                case SyntaxKind.DelegateKeyword when t.Parent is AnonymousMethodExpressionSyntax: set.Note(t.Parent, "write a lambda instead of `delegate`"); break;
            }
        return changes;
    });
}
