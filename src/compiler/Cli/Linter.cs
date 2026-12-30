using System.Collections.Immutable;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace BSharp;

/// <summary>Edits that solve a finding; empty when a person has to decide.</summary>
public sealed record Finding(string Rule, Location At, string Message, IReadOnlyList<TextChange> Fix);

/// <summary>Finds code that compiles but is wasteful, dead or misleading. Runs only on programs without errors.</summary>
public sealed class Linter
{
    public static readonly (string Name, bool Fixes, string Text)[] Rules =
    [
        ("needless-clone", true, "a `.Clone()` whose result is only borrowed"),
        ("needless-move", true, "`move` on a value that is copied anyway"),
        ("needless-mut", false, "a `mut` parameter or method that never changes anything"),
        ("needless-fails", false, "`fails` on a function that cannot fail"),
        ("unused-service", true, "a service in `needs` that the function does not use"),
        ("unused-variable", false, "a variable whose value is never read"),
        ("unused-parameter", false, "a parameter the function ignores"),
        ("unused-function", false, "a function nothing calls and other packages cannot see"),
        ("unused-using", true, "a `using` that nothing needs"),
        ("empty-catch", false, "a `catch` that hides an error"),
        ("bool-comparison", true, "`== true` and `== false`"),
        ("constant-condition", false, "a comparison that always gives the same answer"),
        ("self-assignment", false, "a variable assigned or compared to itself"),
        ("empty-statement", false, "a stray `;` as the body of an `if` or a loop"),
        ("string-append-in-loop", false, "text built with `+=` in a loop, which copies it every time"),
        ("naming", false, "names that do not follow the C# conventions"),
    ];

    private static readonly Dictionary<string, string> s_warnings = new()
    {
        ["CS0168"] = "unused-variable", ["CS0219"] = "unused-variable", ["CS1717"] = "self-assignment", ["CS1718"] = "self-assignment", ["CS0642"] = "empty-statement",
        ["CS0652"] = "constant-condition", ["CS0183"] = "constant-condition", ["CS0184"] = "constant-condition", ["CS0472"] = "constant-condition",
    };

    private readonly CSharpCompilation _c;
    private readonly Analysis _program;
    private readonly List<Finding> _found = [];
    private readonly HashSet<ISymbol> _used = new(SymbolEqualityComparer.Default);
    private SemanticModel _model = null!;

    private Linter(CSharpCompilation c, Analysis program) { _c = c; _program = program; }

    public static List<Finding> Run(CSharpCompilation c, Analysis program)
    {
        var l = new Linter(c, program);
        foreach (var d in c.GetDiagnostics())
            if (s_warnings.TryGetValue(d.Id, out var rule) && d.Location.IsInSource) l.Add(rule, d.Location, d.GetMessage(System.Globalization.CultureInfo.InvariantCulture));
        var trees = c.SyntaxTrees.Where(t => t.FilePath != "<usings>" && t != program.Dotnet?.Tree).ToList();
        foreach (var t in trees) { l._model = c.GetSemanticModel(t); l.CollectUses(t.GetRoot()); }
        foreach (var t in trees) { l._model = c.GetSemanticModel(t); l.Visit(t); }
        l.Bodies();
        return [.. l._found.Where(f => !Allowed(f)).DistinctBy(f => (f.Rule, f.At.SourceTree, f.At.SourceSpan)).OrderBy(f => f.At.SourceTree!.FilePath, StringComparer.Ordinal).ThenBy(f => f.At.SourceSpan.Start)];
    }

    private void Add(string rule, Location at, string message, params TextChange[] fix) => _found.Add(new(rule, at, message, fix));

    /// <summary>`// lint: allow RULE` on the line or on the one before it.</summary>
    private static bool Allowed(Finding f)
    {
        var lines = f.At.SourceTree!.GetText().Lines;
        int n = lines.GetLineFromPosition(f.At.SourceSpan.Start).LineNumber;
        return Has(n) || n > 0 && lines[n - 1].ToString().TrimStart().StartsWith("//") && Has(n - 1);
        bool Has(int i) => Regex.Match(lines[i].ToString(), @"//\s*lint: allow ([\w, -]+)") is { Success: true } m && m.Groups[1].Value.Split(',', ' ').Contains(f.Rule);
    }

    private void CollectUses(SyntaxNode root)
    {
        foreach (var n in root.DescendantNodes())
        {
            if (n is not (SimpleNameSyntax or ConstructorInitializerSyntax or BaseObjectCreationExpressionSyntax or BinaryExpressionSyntax or PrefixUnaryExpressionSyntax or PostfixUnaryExpressionSyntax or CastExpressionSyntax or AssignmentExpressionSyntax or ElementAccessExpressionSyntax)) continue;
            var info = _model.GetSymbolInfo(n);
            if (info.Symbol is { } s) Use(s); else foreach (var x in info.CandidateSymbols) Use(x);
        }
        void Use(ISymbol s)
        {
            if (s is IMethodSymbol { ReducedFrom: { } r }) s = r;
            _used.Add(s.OriginalDefinition);
        }
    }

    private static bool IsPlace(ExpressionSyntax e) => e is IdentifierNameSyntax or ThisExpressionSyntax || e is MemberAccessExpressionSyntax m && IsPlace(m.Expression) || e is ElementAccessExpressionSyntax x && IsPlace(x.Expression);
    private static string Shorten(SyntaxNode n) { var s = Regex.Replace(n.ToString(), @"\s+", " "); return s.Length > 60 ? s[..57] + "..." : s; }

    private void Visit(SyntaxTree tree)
    {
        var root = tree.GetCompilationUnitRoot();
        foreach (var n in root.DescendantNodes())
        {
            switch (n)
            {
                case InvocationExpressionSyntax { ArgumentList.Arguments.Count: 0, Expression: MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Clone" } m } call when OnlyBorrowed(call):
                    Add("needless-clone", m.Name.GetLocation(), $"`{Shorten(call)}` is only read here, so the copy is not needed", new TextChange(TextSpan.FromBounds(m.Expression.Span.End, call.Span.End), ""));
                    break;
                case CheckedExpressionSyntax { Keyword.Text: "move" } mv when _model.GetTypeInfo(mv.Expression).Type is { TypeKind: not (TypeKind.Error or TypeKind.TypeParameter) } t && Ty.Of(t).IsCopy:
                    Add("needless-move", mv.Keyword.GetLocation(), $"`{t.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)}` is copied, so `move` has no effect", new TextChange(TextSpan.FromBounds(mv.Keyword.SpanStart, mv.Expression.SpanStart), ""));
                    break;
                case CatchClauseSyntax { Block.Statements.Count: 0 } k when !k.Block.DescendantTrivia().Any(t => k.Block.Span.Contains(t.Span) && (t.IsKind(SyntaxKind.SingleLineCommentTrivia) || t.IsKind(SyntaxKind.MultiLineCommentTrivia))):
                    Add("empty-catch", k.CatchKeyword.GetLocation(), "this `catch` hides the error; handle it, or say in a comment why it can be ignored");
                    break;
                case BinaryExpressionSyntax { RawKind: (int)SyntaxKind.EqualsExpression or (int)SyntaxKind.NotEqualsExpression } b: BoolComparison(b); break;
                case AssignmentExpressionSyntax { RawKind: (int)SyntaxKind.AddAssignmentExpression } s when _model.GetTypeInfo(s.Left).Type?.SpecialType == SpecialType.System_String && InLoopOutsideOf(s):
                    Add("string-append-in-loop", s.GetLocation(), $"`{Shorten(s.Left)}` is copied on every iteration; use a `StringBuilder`");
                    break;
                case VariableDeclaratorSyntax { Parent.Parent: LocalDeclarationStatementSyntax or ForStatementSyntax } or SingleVariableDesignationSyntax or ForEachStatementSyntax:
                    if (_model.GetDeclaredSymbol(n) is ILocalSymbol local) Variable(local, n);
                    break;
                case MethodDeclarationSyntax or LocalFunctionStatementSyntax:
                    if (_model.GetDeclaredSymbol(n) is IMethodSymbol f) Function(f, n);
                    break;
            }
            Name(n);
        }
        Usings(root);
    }

    // The parent only reads the value during the expression, so the original serves as well.
    private bool OnlyBorrowed(InvocationExpressionSyntax call)
    {
        if (_model.GetSymbolInfo(call).Symbol is not IMethodSymbol) return false;
        SyntaxNode at = call;
        while (at.Parent is ParenthesizedExpressionSyntax p) at = p;
        switch (at.Parent)
        {
            case InterpolationSyntax: return true;
            case BinaryExpressionSyntax b: return b.Kind() is SyntaxKind.AddExpression or SyntaxKind.EqualsExpression or SyntaxKind.NotEqualsExpression;
            // The copy may be there because the call changes what the value came from.
            case ArgumentSyntax { Parent: BaseArgumentListSyntax all } when all.Arguments.Any(x => x.RefKindKeyword.IsKind(SyntaxKind.RefKeyword) && Root(x.Expression) == Root(call.Expression)): return false;
            case ArgumentSyntax a when _model.GetOperation(a) is Microsoft.CodeAnalysis.Operations.IArgumentOperation { Parameter: { RefKind: RefKind.None } q } && q.ContainingSymbol is IMethodSymbol m:
                return !q.IsMoveParam() && m.MethodKind is MethodKind.Ordinary or MethodKind.LocalFunction && Signature.ParamTy(q.OriginalDefinition).Kind == TyKind.View && !MayKeep(m);
            case MemberAccessExpressionSyntax o when o.Expression == at:
                return _model.GetSymbolInfo(o).Symbol switch
                {
                    IMethodSymbol m => !Signature.Modifier(m, "mut") && !Signature.Modifier(m, "move") && !MayKeep(m) && m.Name != "Clone",
                    IPropertySymbol p => p.Type is { } t && Ty.Of(t).IsCopy,
                    _ => false,
                };
        }
        return false;
        // A result that borrows from the argument would live longer than this expression.
        static bool MayKeep(IMethodSymbol m) => m.ReturnsByRef || m.ReturnsByRefReadonly || Ty.Of(m.ReturnType).Kind == TyKind.View;
    }

    private static string Root(ExpressionSyntax e) => e switch { MemberAccessExpressionSyntax m => Root(m.Expression), ElementAccessExpressionSyntax x => Root(x.Expression), InvocationExpressionSyntax i => Root(i.Expression), ParenthesizedExpressionSyntax p => Root(p.Expression), _ => e.ToString() };

    private void BoolComparison(BinaryExpressionSyntax b)
    {
        var (value, literal) = b.Right is LiteralExpressionSyntax r ? (b.Left, r) : b.Left is LiteralExpressionSyntax l ? (b.Right, l) : (null, null);
        if (value is null || literal!.Kind() is not (SyntaxKind.TrueLiteralExpression or SyntaxKind.FalseLiteralExpression) || _model.GetTypeInfo(value).Type?.SpecialType != SpecialType.System_Boolean) return;
        bool same = literal.IsKind(SyntaxKind.TrueLiteralExpression) == b.IsKind(SyntaxKind.EqualsExpression);
        var text = value.ToString();
        if (!same) text = value is IdentifierNameSyntax or InvocationExpressionSyntax or MemberAccessExpressionSyntax or ParenthesizedExpressionSyntax or ElementAccessExpressionSyntax ? "!" + text : $"!({text})";
        Add("bool-comparison", b.GetLocation(), $"write `{(text.Length > 60 ? "the condition" : text)}`", new TextChange(b.Span, text));
    }

    private bool InLoopOutsideOf(AssignmentExpressionSyntax s)
    {
        var loop = s.Ancestors().TakeWhile(a => a is not (MemberDeclarationSyntax or LocalFunctionStatementSyntax or AnonymousFunctionExpressionSyntax) || a is GlobalStatementSyntax).FirstOrDefault(a => a is ForStatementSyntax or ForEachStatementSyntax or WhileStatementSyntax or DoStatementSyntax);
        return loop != null && (_model.GetSymbolInfo(s.Left).Symbol is not ILocalSymbol v || !v.DeclaringSyntaxReferences.Any(d => loop.Span.Contains(d.Span)));
    }

    private void Variable(ILocalSymbol v, SyntaxNode at)
    {
        if (v.Name.StartsWith('_') || v.Name == "" || _used.Contains(v)) return;
        // A value kept only for what happens when it goes out of scope.
        if (Ty.Of(v.Type) is { Kind: TyKind.Class or TyKind.Interface or TyKind.Struct } && !v.Type.IsRecord) return;
        Add("unused-variable", v.Locations[0], $"`{v.Name}` is never used; remove it or call it `_`");
        _ = at;
    }

    private static bool Free(IMethodSymbol m) => !m.IsOverride && !m.IsVirtual && !m.IsAbstract && !m.IsExtern && m.ContainingType is { } t && t.TypeKind != TypeKind.Interface
        && !t.AllInterfaces.Any(i => i.GetMembers().OfType<IMethodSymbol>().Any(x => SymbolEqualityComparer.Default.Equals(t.FindImplementationForInterfaceMember(x), m)));
    private static bool Special(IMethodSymbol m) => m.Name is "Main" or "<Main>$" || m.GetAttributes().Any(a => a.AttributeClass?.Name is "testAttribute" or "BenchmarkAttribute");
    // Can another package see it?
    private static bool Exported(ISymbol s) { for (; s is not (null or INamespaceSymbol); s = s.ContainingSymbol) if (s.DeclaredAccessibility is Accessibility.Private or Accessibility.Internal or Accessibility.ProtectedAndInternal or Accessibility.NotApplicable) return false; return true; }

    private void Function(IMethodSymbol m, SyntaxNode n)
    {
        if (!Free(m) || Special(m) || m.ContainingType.IsRefinement()) return;
        if (!_used.Contains(m) && !Exported(m) && !m.Name.StartsWith('_')) Add("unused-function", m.Locations[0], $"nothing calls `{m.Name}`");

        if (m.IsPartialDefinition) return;
        foreach (var p in m.Parameters)
            // The type of a delegate may demand the parameter, so functions used as values are skipped.
            if (!_used.Contains(p) && !p.Name.StartsWith('_') && !p.IsThis && !UsedAsValue(m)) Add("unused-parameter", p.Locations[0], $"`{m.Name}` ignores `{p.Name}`; remove it, or call it `_{p.Name}`");

        var clauses = n is MethodDeclarationSyntax d ? d.ConstraintClauses : ((LocalFunctionStatementSyntax)n).ConstraintClauses;
        if (clauses.FirstOrDefault(c => c.WhereKeyword.Text == "needs") is { } needs) UnusedServices(m, n, needs);
        if (clauses.FirstOrDefault(c => c.WhereKeyword.Text == "fails") is { } fails && !CanFail(n))
            Add("needless-fails", TextSpanOf(n.SyntaxTree, fails), $"`{m.Name}` never fails");
    }
    private static Location TextSpanOf(SyntaxTree t, SyntaxNode n) => Location.Create(t, n.Span);

    private HashSet<ISymbol>? _values;
    private bool UsedAsValue(IMethodSymbol m)
    {
        if (_values is null)
        {
            _values = new(SymbolEqualityComparer.Default);
            foreach (var t in _c.SyntaxTrees)
            {
                var model = _c.GetSemanticModel(t);
                foreach (var n in t.GetRoot().DescendantNodes().OfType<SimpleNameSyntax>())
                    if (!(n.Parent is InvocationExpressionSyntax i && i.Expression == n || n.Parent is MemberAccessExpressionSyntax { Parent: InvocationExpressionSyntax j } a && a.Name == n && j.Expression == a)
                        && model.GetSymbolInfo(n).Symbol is IMethodSymbol f) _values.Add(f.OriginalDefinition);
            }
        }
        return _values.Contains(m.OriginalDefinition);
    }

    private static bool CanFail(SyntaxNode n) => n.DescendantTokens().Any(t => t.IsKind(SyntaxKind.ThrowKeyword) || t.Text == "?") || ReturnsResult(n);
    private static bool ReturnsResult(SyntaxNode n)
    {
        // `return Other();` passes on the result of a function that may fail.
        var model = Models.For(n.SyntaxTree);
        var values = n.DescendantNodes().OfType<ReturnStatementSyntax>().Select(r => r.Expression).Concat(n.ChildNodes().OfType<ArrowExpressionClauseSyntax>().Select(a => a.Expression));
        return values.OfType<ExpressionSyntax>().SelectMany(e => e.DescendantNodesAndSelf().OfType<ExpressionSyntax>()).Any(e => model.GetTypeInfo(e).Type is INamedTypeSymbol t && t.OriginalDefinition.IsSystem("Result", 2));
    }

    private void UnusedServices(IMethodSymbol m, SyntaxNode n, TypeParameterConstraintClauseSyntax clause)
    {
        var needed = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
        foreach (var x in n.DescendantNodes())
        {
            if (clause.Contains(x)) continue;
            var s = x is SimpleNameSyntax or BaseObjectCreationExpressionSyntax ? _model.GetSymbolInfo(x).Symbol : null;
            if (s is INamedTypeSymbol t) needed.Add(t);
            if (s is IMethodSymbol f) foreach (var u in Services(f)) needed.Add(u);
        }
        var types = clause.Constraints.OfType<TypeConstraintSyntax>().ToList();
        var unused = types.Where(t => _model.GetTypeInfo(t.Type).Type is { TypeKind: not TypeKind.Error } s && !needed.Contains(s)).ToList();
        foreach (var t in unused)
        {
            TextSpan cut;
            int i = clause.Constraints.IndexOf(t);
            if (unused.Count == types.Count) cut = TextSpan.FromBounds(clause.GetFirstToken().GetPreviousToken().Span.End, clause.Span.End);
            else if (i + 1 < clause.Constraints.Count) cut = TextSpan.FromBounds(t.SpanStart, clause.Constraints[i + 1].SpanStart);
            else cut = TextSpan.FromBounds(clause.Constraints[i - 1].Span.End, t.Span.End);
            Add("unused-service", Location.Create(n.SyntaxTree, t.Span), $"`{m.Name}` does not use the service `{t}`", new TextChange(cut, ""));
        }
    }
    private static IEnumerable<ISymbol> Services(IMethodSymbol f)
    {
        for (; f.OverriddenMethod != null; f = f.OverriddenMethod) { }
        var clauses = SymbolFacts.Syntax(f) switch { MethodDeclarationSyntax d => d.ConstraintClauses, LocalFunctionStatementSyntax l => l.ConstraintClauses, _ => default };
        foreach (var c in clauses)
            if (c.WhereKeyword.Text == "needs")
                foreach (var t in c.Constraints.OfType<TypeConstraintSyntax>())
                    if (Models.For(t.SyntaxTree).GetTypeInfo(t.Type).Type is { } s) yield return s;
    }

    /// <summary>Uses the lowered bodies, where every change of a parameter is explicit.</summary>
    private void Bodies()
    {
        foreach (var m in Analysis.Methods(_c))
        {
            if (m.IsImplicitlyDeclared || !Free(m) || Special(m) || m.MethodKind != MethodKind.Ordinary || UsedAsValue(m)) continue;
            if (_program.Body(m) is not { } b) continue;
            int first = Signature.ThisTy(m) is null ? 1 : 2;
            var changed = new HashSet<int>();
            foreach (var s in b.Blocks.SelectMany(x => x.Stmts)) Changes(s, changed);
            for (int i = 0; i < m.Parameters.Length; i++)
                if (m.Parameters[i].RefKind == RefKind.Ref && !changed.Contains(first + i) && _used.Contains(m.Parameters[i]))
                    Add("needless-mut", m.Parameters[i].Locations[0], $"`{m.Name}` never changes `{m.Parameters[i].Name}`, so it does not need `mut`");
            if (first == 2 && Signature.Modifier(m, "mut") && !changed.Contains(1) && SymbolFacts.Syntax(m) is MethodDeclarationSyntax d)
                Add("needless-mut", d.Modifiers.First(x => x.Text == "mut").GetLocation(), $"`{m.Name}` never changes the object, so it does not need `mut`");
        }
    }

    private static void Changes(Stmt s, HashSet<int> r)
    {
        void Of(object? x)
        {
            switch (x)
            {
                // Any use of the reference other than reading through it counts as a change.
                case Operand { Place: { } p } o when o.Use is Use.Mut or Use.RefMut or Use.Move || o.Use == Use.Copy && p.IsLocal && p.Ty.Kind is TyKind.Ref: r.Add(p.Local); break;
                case IEnumerable<Operand> many: foreach (var y in many) Of(y); break;
            }
        }
        switch (s)
        {
            case SDrop { Place: { IsLocal: false } p }: r.Add(p.Local); break;
            case SAssign a:
                if (a.To is { IsLocal: false, Static: null } to) r.Add(to.Local);
                switch (a.Value)
                {
                    case RUse v: Of(v.Value); break;
                    case RCast v: Of(v.A); break;
                    case RBox v: Of(v.A); break;
                    case RSum v: Of(v.Payload); break;
                    case RCall v: Of(v.Args); Of(v.Services); break;
                    case RInvoke v: Of(v.Fn); Of(v.Args); break;
                    case RNative v: Of(v.Args); break;
                    case RRaw v: Of(v.Args); break;
                    case RClosure v: Of(v.Captures); break;
                    case RMethodGroup v: Of(v.Receiver); break;
                }
                break;
        }
    }

    private void Usings(CompilationUnitSyntax root)
    {
        var all = root.DescendantNodes(n => n is CompilationUnitSyntax or BaseNamespaceDeclarationSyntax).OfType<UsingDirectiveSyntax>().Where(u => u.Alias is null && u.GlobalKeyword.IsKind(SyntaxKind.None) && u.StaticKeyword.IsKind(SyntaxKind.None)).ToList();
        if (all.Count == 0) return;
        var used = new HashSet<string>();
        foreach (var n in root.DescendantNodes())
        {
            if (n.FirstAncestorOrSelf<UsingDirectiveSyntax>() != null || n is not (SimpleNameSyntax or BaseObjectCreationExpressionSyntax)) continue;
            if (n.Parent is QualifiedNameSyntax q && q.Right == n) continue;
            var s = _model.GetSymbolInfo(n).Symbol;
            if (s is IMethodSymbol { IsExtensionMethod: true } or IMethodSymbol { ReducedFrom: not null } or INamedTypeSymbol) used.Add(s.ContainingNamespace.ToDisplayString());
            if (s is IMethodSymbol { MethodKind: MethodKind.Constructor }) used.Add(s.ContainingNamespace.ToDisplayString());
        }
        // Always visible without a `using`.
        HashSet<string> given = ["System", "System.Collections.Generic", "System.Text"];
        foreach (var u in all)
        {
            var name = _model.GetSymbolInfo(u.Name!).Symbol?.ToDisplayString();
            if (name is null || used.Contains(name) && !given.Contains(name)) continue;
            var lines = root.SyntaxTree.GetText().Lines;
            var line = lines.GetLineFromPosition(u.SpanStart);
            // Remove the whole line when the directive is alone in it.
            var cut = lines.GetLineFromPosition(u.Span.End) == line && line.ToString().Trim() == u.ToString() ? line.SpanIncludingLineBreak : u.Span;
            Add("unused-using", u.GetLocation(), given.Contains(name) ? $"`{name}` is always visible" : $"nothing here uses `{name}`", new TextChange(cut, ""));
        }
    }

    private void Name(SyntaxNode n)
    {
        void Check(SyntaxToken t, bool upper, string kind)
        {
            var name = t.ValueText;
            if (name.Length == 0 || t.IsMissing || t.Span.Length == 0) return;
            bool ok = upper ? char.IsUpper(name[0]) && !name.Contains('_') : name[0] == '_' || char.IsLower(name[0]);
            if (!ok) Add("naming", t.GetLocation(), $"{kind} `{name}` should be written `{Cased(name, upper)}`");
        }
        switch (n)
        {
            // Lowercase attributes are written by the B# parser itself.
            case BaseTypeDeclarationSyntax t: Check(t.Identifier, true, "type"); break;
            case DelegateDeclarationSyntax t: Check(t.Identifier, true, "type"); break;
            case MethodDeclarationSyntax m when !m.Identifier.ValueText.StartsWith("__"): Check(m.Identifier, true, "function"); break;
            case LocalFunctionStatementSyntax m: Check(m.Identifier, true, "function"); break;
            case PropertyDeclarationSyntax p: Check(p.Identifier, true, "property"); break;
            case ParameterSyntax p when p.Parent?.Parent is not RecordDeclarationSyntax: Check(p.Identifier, false, "parameter"); break;
            case VariableDeclaratorSyntax { Parent.Parent: LocalDeclarationStatementSyntax l } v when !l.IsConst: Check(v.Identifier, false, "variable"); break;
        }
    }
    private static string Cased(string s, bool upper)
    {
        var parts = s.Split('_', StringSplitOptions.RemoveEmptyEntries).Select(p => char.ToUpperInvariant(p[0]) + (p.ToUpperInvariant() == p && p.Length > 1 ? p[1..].ToLowerInvariant() : p[1..]));
        var r = string.Concat(parts);
        return upper || r == "" ? r : char.ToLowerInvariant(r[0]) + r[1..];
    }

    /// <summary>Applies the fixes that do not overlap.</summary>
    public static SourceText Apply(SourceText text, IEnumerable<Finding> findings, out int applied)
    {
        var changes = new List<TextChange>();
        applied = 0;
        foreach (var f in findings.Where(f => f.Fix.Count > 0))
        {
            if (f.Fix.Any(x => changes.Any(y => y.Span.OverlapsWith(x.Span) || y.Span == x.Span))) continue;
            changes.AddRange(f.Fix);
            applied++;
        }
        return text.WithChanges(changes.OrderBy(c => c.Span.Start));
    }
}
