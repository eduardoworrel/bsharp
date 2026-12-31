using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace BSharp.Migrate;

public enum FindingKind
{
    /// <summary>The C# was left as it is, and a person has to write the B#.</summary>
    Decision,
    /// <summary>It was converted, and it may behave in another way.</summary>
    Check,
}

/// <param name="Mark">Whether a comment in the result points at it.</param>
internal sealed record Finding(FindingKind Kind, string Code, SyntaxNode At, string Reason, string? Advice, bool Mark = true);

/// <summary>Writes one C# file as B#, with what is known so far.</summary>
internal sealed partial class Converter(Facts facts, SyntaxTree tree, SemanticModel model, bool isChecked) : CSharpSyntaxWalker
{
    public Edits Edits { get; } = new(tree.GetText().ToString());
    public List<Finding> Findings { get; } = [];
    /// <summary>Names of <see cref="Support"/> that the result uses.</summary>
    public HashSet<string> Used { get; } = [];
    
    public Rendered Convert()
    {
        var root = tree.GetCompilationUnitRoot();
        Visit(root);
        Branches(root);
        foreach (var (at, (reason, advice)) in facts.Unsolved) if (at.SyntaxTree == tree) Decide("compiler", at, reason, advice);
        Marks();
        return Edits.Render();
    }

    /// <summary>`#if` was settled when the C# was read: only what the C# build uses is converted, and what is left out would say nothing about itself.</summary>
    private void Branches(SyntaxNode root)
    {
        if (!root.ContainsDirectives) return;
        var text = tree.GetText();
        SyntaxNode? first = null;
        foreach (var t in root.DescendantTrivia())
            if (t.IsKind(SyntaxKind.DisabledTextTrivia)) Edits.Replace(t.Span, "");
            else if (t.Kind() is SyntaxKind.IfDirectiveTrivia or SyntaxKind.ElifDirectiveTrivia or SyntaxKind.ElseDirectiveTrivia or SyntaxKind.EndIfDirectiveTrivia or SyntaxKind.DefineDirectiveTrivia or SyntaxKind.UndefDirectiveTrivia)
            {
                var line = text.Lines.GetLineFromPosition(t.SpanStart);
                Edits.Replace(line.SpanIncludingLineBreak, "");
                first ??= t.IsKind(SyntaxKind.IfDirectiveTrivia) ? t.Token.Parent : null;
            }
        if (first != null) Check("condition", first, "of each `#if`, only the side that the C# build takes was converted", mark: false);
    }

    private void Decide(string code, SyntaxNode at, string reason, string? advice = null) => Findings.Add(new(FindingKind.Decision, code, at, reason, advice));
    private void Check(string code, SyntaxNode at, string reason, string? advice = null, bool mark = true) => Findings.Add(new(FindingKind.Check, code, at, reason, advice, mark));

    private void Marks()
    {
        var text = tree.GetText();
        foreach (var group in Findings.Where(f => f.Mark).GroupBy(f => Line(f.At)).OrderBy(g => g.Key))
            foreach (var f in group.DistinctBy(f => (f.Code, f.Reason)))
                Edits.Comment(group.Key, $"// {(f.Kind == FindingKind.Decision ? "TODO" : "CHECK")}(migrate): {f.Reason}");

        // The start of the first thing around the node that begins a line.
        int Line(SyntaxNode at)
        {
            for (SyntaxNode? n = at; n != null; n = n.Parent)
                if (n is not BlockSyntax { Parent: not BlockSyntax } && n is (StatementSyntax or MemberDeclarationSyntax or UsingDirectiveSyntax or CatchClauseSyntax or SwitchSectionSyntax or SwitchExpressionArmSyntax or AccessorDeclarationSyntax or EnumMemberDeclarationSyntax))
                {
                    var line = text.Lines.GetLineFromPosition(n.SpanStart);
                    if (text.ToString(TextSpan.FromBounds(line.Start, n.SpanStart)).Trim() == "") return n.SpanStart;
                }
            return 0;
        }
    }

    // A question may go to a function of another file.
    private ISymbol? Symbol(SyntaxNode n) => facts.Model(n).GetSymbolInfo(n).Symbol;
    private ITypeSymbol? Type(ExpressionSyntax e) => facts.Model(e).GetTypeInfo(e).Type;
    private string Text(SyntaxNode n) => tree.GetText().ToString(n.Span);

    // ---- files, types and members ----

    public override void VisitUsingDirective(UsingDirectiveSyntax n)
    {
        if (n.Name is { } name && Symbol(name) is INamespaceSymbol space && !Shapes.InSource(space) && !Library.HasNamespace(space.ToDisplayString())) { RemoveLine(n); return; }
        if (n.NamespaceOrType is { } t && n.Name is null || n.StaticKeyword != default) Visit(n.NamespaceOrType);
    }

    private void RemoveLine(SyntaxNode n)
    {
        var line = tree.GetText().Lines.GetLineFromPosition(n.SpanStart);
        Edits.Replace(line.ToString().Trim() == Text(n).Trim() ? line.SpanIncludingLineBreak : n.Span, "");
    }

    public override void VisitAttributeList(AttributeListSyntax n)
    {
        foreach (var a in n.Attributes)
            if (a.Name.ToString() is "Obsolete" or "ObsoleteAttribute" or "System.Obsolete" && a.ArgumentList?.Arguments is not { Count: 1 }) Edits.Replace(a.ArgumentList?.Span ?? new(a.Span.End, 0), a.ArgumentList?.Arguments is [var why, ..] ? ["(", why.Span, ")"] : ["(\"\")"]);
            else if (Symbol(a)?.ContainingType is not { } t || Shapes.InSource(t) || Library.Type(t) != null) { }
            // Only for tools: the program does the same without it.
            else if (s_notes.Contains(t.Name.Replace("Attribute", "")) && !Text(a).Contains("Synchronized"))
            {
                if (n.Attributes.All(x => x == a || Symbol(x)?.ContainingType is { } y && s_notes.Contains(y.Name.Replace("Attribute", "")))) { if (n.Attributes[0] == a) Take(n); }
                else { int i = n.Attributes.IndexOf(a); Edits.Replace(i > 0 ? TextSpan.FromBounds(n.Attributes[i - 1].Span.End, a.Span.End) : TextSpan.FromBounds(a.SpanStart, n.Attributes[1].SpanStart), ""); }
            }
            else Decide("attribute", a, $"B# has no attribute `{t.Name.Replace("Attribute", "")}`", "take it out if nothing reads it; what code reads through reflection is written by `@derive` or by hand");
    }

    private static readonly HashSet<string> s_notes = ["MethodImpl", "DebuggerDisplay", "DebuggerNonUserCode", "DebuggerStepThrough", "DebuggerHidden", "DebuggerBrowsable", "DebuggerTypeProxy", "GeneratedCode", "CompilerGenerated", "SuppressMessage", "UnconditionalSuppressMessage",
        "EditorBrowsable", "StringSyntax", "ExcludeFromCodeCoverage", "CLSCompliant", "DoesNotReturn", "NotNullWhen", "NotNull", "MaybeNull", "MaybeNullWhen", "AllowNull", "DisallowNull", "NotNullIfNotNull", "MemberNotNull", "MemberNotNullWhen", "SkipLocalsInit"];

    /// <summary>Takes something out, with its line when nothing else is on it.</summary>
    private void Take(SyntaxNode n)
    {
        var text = tree.GetText();
        int from = text.Lines.GetLineFromPosition(n.SpanStart).Start, end = text.Lines.GetLineFromPosition(n.Span.End).End, to = text.Lines.GetLineFromPosition(n.Span.End).EndIncludingLineBreak;
        bool alone = text.ToString(TextSpan.FromBounds(from, n.SpanStart)).Trim() == "" && text.ToString(TextSpan.FromBounds(n.Span.End, end)).Trim() == "";
        Edits.Replace(alone ? TextSpan.FromBounds(from, to) : TextSpan.FromBounds(n.SpanStart, n.GetLastToken().GetNextToken().SpanStart), "");
    }

    /// <summary>A test for null of something that is never null in B#.</summary>
    private bool Guard(StatementSyntax n)
    {
        if (!facts.Guards.Contains(n)) return false;
        if (n.Parent is BlockSyntax or SwitchSectionSyntax) Take(n); else Edits.Replace(n, "{ }");
        return true;
    }

    /// <summary>A `?` after the type of a place that holds null.</summary>
    private void Null(ISymbol? s, TypeSyntax? type)
    {
        if (s != null && type is not null and not NullableTypeSyntax && !(type is IdentifierNameSyntax { IsVar: true }) && facts.IsNullable(s)) Edits.After(type, "?");
    }

    private void Unsafe(SyntaxTokenList modifiers, SyntaxNode at)
    {
        foreach (var m in modifiers)
            if (m.Kind() is SyntaxKind.UnsafeKeyword or SyntaxKind.ExternKeyword) Decide("unsafe", at, $"`{m.Text}` belongs only to the base library in B#", "C libraries are called through a .NET library, or through a program of their own");
            else if (m.IsKind(SyntaxKind.VolatileKeyword)) Decide("threads", at, "B# has no `volatile`", "use `Atomic<T>`");
    }

    public override void VisitClassDeclaration(ClassDeclarationSyntax n) { TypeStart(n); base.VisitClassDeclaration(n); }
    public override void VisitStructDeclaration(StructDeclarationSyntax n) { TypeStart(n); base.VisitStructDeclaration(n); }
    public override void VisitRecordDeclaration(RecordDeclarationSyntax n)
    {
        TypeStart(n);
        if (model.GetDeclaredSymbol(n) is { } t && !n.Modifiers.Any(SyntaxKind.PartialKeyword))
        {
            var fields = Shapes.Fields(t).Where(f => !f.IsImplicitlyDeclared || f.AssociatedSymbol != null).ToList();
            if (fields.FirstOrDefault(f => IsCollection(f.Type)) is { } list)
                Check("equality", n, $"`{t.Name}` records are equal in B# when `{(list.AssociatedSymbol ?? list).Name}` has the same items; in C# it has to be the same object");
            if (!t.GetMembers("ToString").Any(m => !m.IsImplicitlyDeclared) && t.GetMembers().OfType<IPropertySymbol>().FirstOrDefault(p => p is { IsStatic: false, IsIndexer: false, IsImplicitlyDeclared: false, DeclaredAccessibility: Accessibility.Public }
                && !fields.Any(f => SymbolEqualityComparer.Default.Equals(f.AssociatedSymbol, p))) is { } computed)
                Check("text", n, $"the text of a `{t.Name}` leaves out `{computed.Name}`, which C# writes, because it is computed");
            if (!t.GetMembers("ToString").Any(m => !m.IsImplicitlyDeclared) && fields.FirstOrDefault(f => f.Type.SpecialType == SpecialType.System_Boolean) is { } flag)
                Check("text", n, $"the text of a `{t.Name}` has `true` or `false` for `{(flag.AssociatedSymbol ?? flag).Name}`, where C# writes `True` or `False`");
        }
        base.VisitRecordDeclaration(n);
    }

    private string Owned => tree.GetCompilationUnitRoot().Usings.Any(u => u.Name?.ToString() == "System" && u.Alias is null) ? "Owned" : "System.Owned";

    private void TypeStart(TypeDeclarationSyntax n)
    {
        Unsafe(n.Modifiers, n);
        if (model.GetDeclaredSymbol(n) is not { } t) return;
        if (facts.OwnedType.Contains(t) && n.TypeParameterList is { } generic) foreach (var p in generic.Parameters) Edits.Before(p, $"[{Owned}] ");
        if (t.GetMembers().OfType<IMethodSymbol>().Any(m => m.MethodKind == MethodKind.PropertyGet && m.Name == "get_Current") && t.AllInterfaces.Any(i => i.Name == "IEnumerator"))
            Decide("iterator", n, "B# has no enumerators written by hand", "write a function with `yield return` that gives a `Seq<T>`");
        if (Shapes.Derives(t, facts.Exception) && n is ClassDeclarationSyntax c && !c.Members.OfType<ConstructorDeclarationSyntax>().Any(x => x.Initializer != null) && n.BaseList?.Types.Any(b => b is PrimaryConstructorBaseTypeSyntax) != true
            && t.BaseType!.Is("System.Exception") && !t.GetMembers("Message").Any())
            Check("text", n, $"the `Message` of `{t.Name}` is empty in B#; C# writes \"Exception of type '{t.ToDisplayString()}' was thrown.\"");
    }

    public override void VisitMethodDeclaration(MethodDeclarationSyntax n)
    {
        Unsafe(n.Modifiers, n);
        if (model.GetDeclaredSymbol(n) is not { } m) return;
        if (m is { Name: "GetHashCode", IsOverride: true } or { Name: "Equals", IsOverride: true, Parameters: [{ Type.SpecialType: SpecialType.System_Object }] })
            Decide("equality", n, $"`{m.Name}` is not what B# calls to compare values", "implement `IEquatable<T>` and `IHashable`, or write `@derive(Eq, Hash)` above the type");
        if (facts.OwnedType.Contains(facts.Family(m)) && n.TypeParameterList is { } generic) foreach (var p in generic.Parameters) Edits.Before(p, $"[{Owned}] ");
        if (m.Name == "GetEnumerator") Decide("iterator", n, "`foreach` over a type of yours reads `Iter()` in B#", "write `public Seq<view T> Iter()` instead of `GetEnumerator`");
        Function(m, n.ReturnType, n.ParameterList, n.Modifiers, n);
        if (Facts.IsMain(m)) Main(n, m);
        base.VisitMethodDeclaration(n);
    }

    public override void VisitLocalFunctionStatement(LocalFunctionStatementSyntax n)
    {
        Unsafe(n.Modifiers, n);
        if (model.GetDeclaredSymbol(n) is IMethodSymbol m) Function(m, n.ReturnType, n.ParameterList, n.Modifiers, n);
        base.VisitLocalFunctionStatement(n);
    }

    private void Function(IMethodSymbol m, TypeSyntax result, ParameterListSyntax parameters, SyntaxTokenList modifiers, SyntaxNode at)
    {
        if (facts.MutThis.Contains(facts.Family(m))) Edits.Before(result, "mut ");
        if (modifiers.FirstOrDefault(x => x.IsKind(SyntaxKind.AsyncKeyword)) is { RawKind: not 0 } a) Edits.Remove(a);
        var end = (m.IsAsync || IsTask(m.ReturnType)) && Shapes.Awaited(m.ReturnType, model.Compilation) is { } inner ? inner : null;
        if (end != null)
        {
            if (result is GenericNameSyntax { TypeArgumentList.Arguments: [var only] } g) Edits.Replace(result, only.Span);
            else if (result is QualifiedNameSyntax { Right: GenericNameSyntax { TypeArgumentList.Arguments: [var inside] } }) Edits.Replace(result, inside.Span);
            else Edits.Replace(result, "void");
        }
        if (m.IsAsync && m.ReturnsVoid) Decide("async", at, "nothing waits for an `async void`", "return the work, or start it with `fork` inside a `scope`");
        else if (Sequence(m.ReturnType) is { } item && result is GenericNameSyntax name)
        {
            bool iterator = at.DescendantNodes(x => x is not (AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax) || x == at).Any(x => x is YieldStatementSyntax);
            Edits.Replace(name.Identifier, "Seq");
            if (!iterator)
            {
                var results = Results(at).ToList();
                if (results.Any(r => IsCollection(Type(r)))) Decide("sequence", at, "a list given back as `IEnumerable<T>` can be read many times, and `Seq<T>` only once", $"say what it gives: `view List<{item.Name}>`");
                else if (results.Any(Lent) && !Shapes.Copied(item)) Edits.Before(name.TypeArgumentList.Arguments[0], "view ");
                Check("sequence", at, $"what `{m.Name}` gives can be read once in B#; in C# it starts again at each `foreach`");
            }
        }
        else if (facts.ViewResult.Contains(facts.Family(m))) Edits.Before(result, "view ");
        if (end is null) Null(m, result);
        Clauses(m, parameters.CloseParenToken);
    }

    /// <summary>`Task F() => Task.CompletedTask;` does nothing.</summary>
    public override void VisitArrowExpressionClause(ArrowExpressionClauseSyntax n)
    {
        if (n.Parent is MethodDeclarationSyntax { SemicolonToken: var end } && Shapes.Bare(n.Expression) is var e && Type(e) is { } t && IsTask(t) && (e is LiteralExpressionSyntax or DefaultExpressionSyntax || e is MemberAccessExpressionSyntax { Name.Identifier.ValueText: "CompletedTask" })
            && model.GetTypeInfo(e).ConvertedType is INamedTypeSymbol { Arity: 0 }) { Edits.Replace(TextSpan.FromBounds(n.SpanStart, end.Span.End), "{ }"); return; }
        base.VisitArrowExpressionClause(n);
    }

    private static bool IsTask(ITypeSymbol t) => Shapes.Full(t) is "System.Threading.Tasks.Task" or "System.Threading.Tasks.ValueTask";
    private static ITypeSymbol? Sequence(ITypeSymbol? t) => t is INamedTypeSymbol { Name: "IEnumerable", Arity: 1 } n ? n.TypeArguments[0] : null;

    private static IEnumerable<ExpressionSyntax> Results(SyntaxNode function)
    {
        if (function is MethodDeclarationSyntax { ExpressionBody.Expression: var e } && e != null) return [e];
        if (function is LocalFunctionStatementSyntax { ExpressionBody.Expression: var l } && l != null) return [l];
        return function.DescendantNodes(x => x is not (AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax) || x == function).OfType<ReturnStatementSyntax>().Select(r => r.Expression).OfType<ExpressionSyntax>();
    }

    private void Clauses(IMethodSymbol m, SyntaxToken after)
    {
        bool main = Facts.IsMain(m);
        var needs = main ? "" : string.Join(", ", facts.Needs(m));
        var fails = facts.Fails(m).OrderBy(t => t.Name, StringComparer.Ordinal).ToList();
        if (facts.Many.TryGetValue(facts.Family(m), out var ways)) Check("errors", after.Parent!.Parent!, $"this can fail in {ways.Count} ways, and `fails` takes four: `Exception` stands for {string.Join(", ", ways.Select(w => $"`{w}`"))}");
        if (needs + fails.Count != "0") Edits.After(after, (needs != "" ? $" needs {needs}" : "") + (fails.Count > 0 ? $" fails {string.Join(", ", fails.Select(NameOf))}" : ""));
    }

    private string NameOf(INamedTypeSymbol t) { Use(t); return t.ContainingType != null ? $"{NameOf(t.ContainingType)}.{t.Name}" : t.Name; }
    private void Use(INamedTypeSymbol t) { if (!Shapes.InSource(t) && Support.IsException(Shapes.Full(t))) Used.Add(t.Name); }

    private void Main(MethodDeclarationSyntax n, IMethodSymbol m)
    {
        var fails = facts.Fails(m);
        bool given = facts.MainNeeds.Count > 0;
        if (given)
        {
            var services = string.Join(", ", facts.MainNeeds.Select(s => $"new Host{s}()"));
            if (n.Body is { } b) { Edits.After(b.OpenBraceToken, $" provide ({services}) {{"); Edits.Before(b.CloseBraceToken, "} "); }
            else if (n.ExpressionBody is { } e) { Edits.Replace(e.ArrowToken, $"{{ provide ({services}) {{ {(m.ReturnsVoid ? "" : "return ")}"); Edits.After(n.SemicolonToken, " } }"); }
        }
        if (fails.Count == 0) return;
        // C# ends with a message when nothing catches an error; `Main` does the same by hand.
        bool number = (Shapes.Awaited(m.ReturnType, model.Compilation) ?? m.ReturnType).SpecialType == SpecialType.System_Int32;
        var text = tree.GetText();
        var indent = text.ToString(TextSpan.FromBounds(text.Lines.GetLineFromPosition(n.SpanStart).Start, n.SpanStart));
        if (indent.Trim() != "") indent = "";
        var nl = Edits.Break + indent;
        Edits.Replace(n.Identifier, "Run");
        Used.Add("Unhandled");
        bool args = m.Parameters.Length > 0;
        var call = $"Run({(args ? "args" : "")})?;";
        Edits.After(n, $"{Edits.Break}{nl}static int Main({(args ? "string[] args" : "")}){nl}{{{nl}    try {{ {(number ? "return " + call : call + " return 0;")} }}"
            + string.Concat(fails.OrderByDescending(Depth).ThenBy(f => f.Name, StringComparer.Ordinal).Select(f => $"{nl}    catch ({NameOf(f)} e) {{ return CSharp.Unhandled(\"{f.ToDisplayString()}\", e.Message); }}")) + $"{nl}}}");
    }
    /// <summary>What is derived has to be caught before what it derives from.</summary>
    private static int Depth(INamedTypeSymbol t) { int n = 0; for (var b = t.BaseType; b != null; b = b.BaseType) n++; return n; }
    private static string Names(IEnumerable<INamedTypeSymbol> types) => string.Join(" or ", types.Select(t => $"`{t.Name}`").Order());

    public override void VisitParameter(ParameterSyntax n)
    {
        if (model.GetDeclaredSymbol(n) is IParameterSymbol p && n.Type != null)
        {
            foreach (var m in n.Modifiers)
                if (m.IsKind(SyntaxKind.RefKeyword)) Edits.Replace(m, "mut");
                else if (m.IsKind(SyntaxKind.InKeyword)) Edits.Remove(m);
            if (facts.Mut(p) && p.RefKind == RefKind.None) Edits.Before(n.Type, "mut ");
            else if (facts.Move(p)) Edits.Before(n.Modifiers.Any() ? n.Modifiers[0].SpanStart < n.Type.SpanStart ? n.Modifiers[0].Parent! : n.Type : n.Type, "move ");
            Null(p, n.Type);
            if (Sequence(p.Type) is { } item && n.Type is GenericNameSyntax g)
            {
                bool stream = facts.IsStream(p);
                if (stream) Edits.Replace(g.Identifier, "Seq");
                if (!Shapes.Copied(item) && (!stream || facts.LentTo(p, Lent, n))) Edits.Before(g.TypeArgumentList.Arguments[0], "view ");
            }
        }
        base.VisitParameter(n);
    }

    public override void VisitConstructorDeclaration(ConstructorDeclarationSyntax n)
    {
        Unsafe(n.Modifiers, n);
        if (model.GetDeclaredSymbol(n) is { } m)
        {
            if (facts.Needs(m).ToList() is { Count: > 0 } needs) Edits.After(n.ParameterList.CloseParenToken, $" needs {string.Join(", ", needs)}");
            if (facts.Fails(m).Count > 0) Maker(n, m);
        }
        base.VisitConstructorDeclaration(n);
    }

    /// <summary>
    /// A constructor cannot fail. When everything that fails comes first and looks only at the parameters, it moves to a function that then calls the constructor.
    /// </summary>
    private void Maker(ConstructorDeclarationSyntax n, IMethodSymbol m)
    {
        if (MakerOf(m) is not { } name)
        {
            Decide("constructor", n, $"a constructor cannot give back an error, and {Names(facts.Fails(m))} can leave this one", $"write `static {m.ContainingType.Name} Create(…) fails {facts.Fails(m).First().Name}`, which checks and then calls the constructor");
            return;
        }
        var guards = Guards(n.Body!);
        var text = tree.GetText();
        var line = text.Lines.GetLineFromPosition(n.SpanStart);
        var indent = text.ToString(TextSpan.FromBounds(line.Start, n.SpanStart));
        if (indent.Trim() != "") indent = "";
        var nl = Edits.Break;
        var span = TextSpan.FromBounds(guards[0].SpanStart, guards[^1].Span.End);
        // The whole lines go, when nothing else is on them.
        var before = text.ToString(TextSpan.FromBounds(text.Lines.GetLineFromPosition(span.Start).Start, span.Start));
        var type = m.ContainingType.ToMinimalDisplayString(model, n.SpanStart);
        var arguments = string.Join(", ", m.Parameters.Select(p => (facts.Move(p) && !Shapes.Copied(p.Type) ? "move " : facts.Mut(p) ? "mut " : "") + p.Name));
        Edits.Replace(TextSpan.FromBounds(before.Trim() == "" ? span.Start - before.Length : span.Start, guards[^1].FullSpan.End), "");
        var access = n.Modifiers.Any() ? n.Modifiers.ToString() + " " : "";
        Edits.After(n, nl + nl + indent + $"{access}static {type} {name}", n.ParameterList.Span, $" fails {string.Join(", ", facts.Fails(m).OrderBy(t => t.Name, StringComparer.Ordinal).Select(NameOf))}", nl + indent + "{" + nl + indent + "    ", span,
            nl + indent + $"    return new {type}({arguments});" + nl + indent + "}");
        // Who made the object with `new` now goes through the function, so nothing skips the checks.
        foreach (var x in n.Modifiers.Where(x => x.Kind() is SyntaxKind.PublicKeyword or SyntaxKind.InternalKeyword or SyntaxKind.ProtectedKeyword)) Edits.Replace(x, "private");
    }

    private static List<StatementSyntax> Guards(BlockSyntax body) => [.. body.Statements.TakeWhile(s => s is IfStatementSyntax { Else: null } i && i.Statement.DescendantNodesAndSelf().OfType<StatementSyntax>().All(x => x is ThrowStatementSyntax or BlockSyntax))];

    /// <summary>The name of the function that takes the place of a constructor that fails, or null when there cannot be one.</summary>
    private string? MakerOf(IMethodSymbol m)
    {
        if (m.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() is not ConstructorDeclarationSyntax { Body: { } body, Initializer: null } n || m.ContainingType is not { IsAbstract: false, TypeKind: TypeKind.Class } type) return null;
        var guards = Guards(body);
        var of = facts.Model(n);
        bool own = guards.SelectMany(g => g.DescendantNodes()).Any(x => x is ThisExpressionSyntax || x is SimpleNameSyntax && of.GetSymbolInfo(x).Symbol is { IsStatic: false } s and (IFieldSymbol or IPropertySymbol or IMethodSymbol { MethodKind: MethodKind.Ordinary }) && SymbolEqualityComparer.Default.Equals(s.ContainingType, type));
        // Everything that fails has to be in the part that moves.
        bool rest = body.Statements.Skip(guards.Count).SelectMany(s => s.DescendantNodesAndSelf()).Any(x => x is ThrowStatementSyntax or ThrowExpressionSyntax || facts.ErrorsOf(x).Count > 0);
        if (guards.Count == 0 || own || rest || type.GetMembers("Create").Any() || Extended(type)) return null;
        return "Create";
    }

    private bool Extended(INamedTypeSymbol t) => tree.GetRoot().DescendantNodes().Concat(facts.Trees.Where(x => x != tree).SelectMany(x => x.GetRoot().DescendantNodes())).OfType<ClassDeclarationSyntax>()
        .Any(c => facts.Model(c).GetDeclaredSymbol(c)?.BaseType is { } b && SymbolEqualityComparer.Default.Equals(b.OriginalDefinition, t.OriginalDefinition));

    public override void VisitConstructorInitializer(ConstructorInitializerSyntax n)
    {
        if (facts.ErrorsOf(n).Count > 0) Decide("constructor", n, "this calls a constructor that can fail, and a constructor cannot give back an error", "check the values before the object is made");
        base.VisitConstructorInitializer(n);
    }

    public override void VisitDestructorDeclaration(DestructorDeclarationSyntax n)
    {
        Decide("finalizer", n, "a finalizer runs in B# as soon as the owner's scope ends, not when a collector decides", "keep it if it frees something; `Dispose` that calls the same code would run it twice");
        base.VisitDestructorDeclaration(n);
    }

    public override void VisitPropertyDeclaration(PropertyDeclarationSyntax n)
    {
        if (model.GetDeclaredSymbol(n) is { } p)
        {
            if (facts.OwnedProperty.Contains(facts.Family(p)) && (p.IsAbstract || p.IsVirtual || p.ContainingType.TypeKind == TypeKind.Interface) && !p.IsOverride) Edits.Before(n, $"[{Owned}] ");
            Property(p, n.AccessorList, n.ExpressionBody, n);
            SharedState(p, n);
            Null(p, n.Type);
        }
        base.VisitPropertyDeclaration(n);
    }

    public override void VisitIndexerDeclaration(IndexerDeclarationSyntax n)
    {
        if (model.GetDeclaredSymbol(n) is { } p) Property(p, n.AccessorList, n.ExpressionBody, n);
        base.VisitIndexerDeclaration(n);
    }

    private void Property(IPropertySymbol p, AccessorListSyntax? accessors, ArrowExpressionClauseSyntax? body, SyntaxNode at)
    {
        if (facts.MutGet.Contains(facts.Family(p)))
        {
            if (accessors?.Accessors.FirstOrDefault(a => a.IsKind(SyntaxKind.GetAccessorDeclaration)) is { } get) Edits.Before(get.Keyword, "mut ");
            else if (body != null && at is PropertyDeclarationSyntax { SemicolonToken: var end }) { Edits.Replace(body.ArrowToken, "{ mut get =>"); Edits.After(end, " }"); }
        }
        foreach (var m in new[] { p.GetMethod, p.SetMethod })
            if (m != null && facts.Fails(m).Count > 0)
                Decide("property", at, $"a property cannot give back an error, and {Names(facts.Fails(m))} can leave this one", m == p.SetMethod ? $"write a method, `void Set{p.Name}(value) fails {facts.Fails(m).First().Name}`" : $"write a method, `{p.Name}() fails {facts.Fails(m).First().Name}`");
            else if (m != null && facts.Needs(m).ToList() is { Count: > 0 } needs)
                Decide("property", at, $"a property cannot say that it needs `{needs[0]}`", "write a method with `needs`");
    }

    public override void VisitFieldDeclaration(FieldDeclarationSyntax n)
    {
        Unsafe(n.Modifiers, n);
        foreach (var v in n.Declaration.Variables) if (model.GetDeclaredSymbol(v) is IFieldSymbol f) SharedState(f, n);
        var fields = n.Declaration.Variables.Select(v => model.GetDeclaredSymbol(v)).OfType<IFieldSymbol>().ToList();
        if (fields.Any(facts.IsNullable) && n.Declaration.Type is not NullableTypeSyntax) Edits.After(n.Declaration.Type, "?");
        if (fields.Any(f => !f.IsStatic && facts.Rewritten.Contains(f.OriginalDefinition)) && n.Modifiers.FirstOrDefault(m => m.IsKind(SyntaxKind.ReadOnlyKeyword)) is { RawKind: not 0 } only) Edits.Remove(only);
        base.VisitFieldDeclaration(n);
    }

    private void SharedState(ISymbol s, SyntaxNode at)
    {
        if (!s.IsStatic || s is IFieldSymbol { IsReadOnly: true } or IFieldSymbol { IsConst: true } or IPropertySymbol { SetMethod: null }) return;
        if (s is IFieldSymbol or IPropertySymbol && at is PropertyDeclarationSyntax { AccessorList.Accessors: var all } && all.Any(a => a.Body != null || a.ExpressionBody != null)) return;
        Decide("static", at, $"`{s.Name}` is static and can change, so any task could change it", "use `static readonly Atomic<T>` or `Mutex<T>`, or keep it in an object that is passed along");
    }

    public override void VisitEventFieldDeclaration(EventFieldDeclarationSyntax n) => Decide("event", n, "B# has no events", "keep a `List<Action<T>>` and call each one");
    public override void VisitEventDeclaration(EventDeclarationSyntax n) => Decide("event", n, "B# has no events", "keep a `List<Action<T>>` and call each one");

    // ---- types ----

    public override void VisitIdentifierName(IdentifierNameSyntax n) { Name(n); }
    public override void VisitGenericName(GenericNameSyntax n)
    {
        Name(n);
        // A function that gives a task is an ordinary function: `Func<int, Task>` is `Action<int>`.
        if (Symbol(n) is INamedTypeSymbol t && t.Is("System.Func") && n.TypeArgumentList.Arguments is [.., var last] all && facts.Model(n).GetTypeInfo(last).Type is { } result && IsTask(result))
        {
            if (last is GenericNameSyntax { TypeArgumentList.Arguments: [var inner] }) Edits.Replace(last, inner.Span);
            else
            {
                Edits.Replace(n.Identifier, "Action");
                Edits.Replace(all.Count == 1 ? n.TypeArgumentList.Span : TextSpan.FromBounds(all[^2].Span.End, last.Span.End), "");
                if (all.Count == 1) return;
            }
        }
        base.VisitGenericName(n);
    }

    private void Name(SimpleNameSyntax n)
    {
        var s = Symbol(n);
        if (n.Identifier.ValueText == "dynamic" && s is IDynamicTypeSymbol) { Decide("dynamic", n, "B# has no `dynamic`: every type is known when the program is compiled", "use a sum type, `enum Value { Number(double N), Text(string T) }`, or an interface"); return; }
        if (n.IsVar) return;
        if (s is INamedTypeSymbol t && !Shapes.InSource(t)) { TypeName(n, t); return; }
        if (s is IPropertySymbol or IFieldSymbol or IMethodSymbol && !Shapes.InSource(s)) Member(n, s);
        if (n.Parent is not MemberAccessExpressionSyntax m || m.Name != n) return;
        if (s is not null || Type(m.Expression)?.TypeKind != TypeKind.Dynamic) return;
        Decide("dynamic", n, "a member of a `dynamic` is found while the program runs, which B# does not do", "say the type");
    }

    private static readonly Dictionary<string, string> s_concrete = new()
    {
        ["System.Collections.Generic.IReadOnlyList"] = "List", ["System.Collections.Generic.IList"] = "List", ["System.Collections.Generic.ICollection"] = "List", ["System.Collections.Generic.IReadOnlyCollection"] = "List",
        ["System.Collections.Generic.IDictionary"] = "Dictionary", ["System.Collections.Generic.IReadOnlyDictionary"] = "Dictionary",
        ["System.Collections.Generic.ISet"] = "HashSet", ["System.Collections.Generic.IReadOnlySet"] = "HashSet",
    };

    private void TypeName(SimpleNameSyntax n, INamedTypeSymbol t)
    {
        var full = Shapes.Full(t);
        // The name of a class before a dot is judged by the member it is asked for.
        if (n.Parent is MemberAccessExpressionSyntax a && a.Expression == n || n.Parent is QualifiedNameSyntax q && q.Left == n || n.FirstAncestorOrSelf<AttributeSyntax>() != null) return;
        if (Support.IsException(full)) { Used.Add(t.Name); return; }
        if (s_concrete.TryGetValue(full, out var own)) { Edits.Replace(n.Identifier, own); return; }
        if (IsTask(t) || t.IsTupleType || t.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T || full is "System.Collections.Generic.KeyValuePair") return;
        if (Library.Type(t) is null)
            Decide("library", n, $"B# has no `{t.Name}`", Hints.Name(t.Name) ?? "look for it in docs/reference, or keep this part in .NET and call it from B#");
    }

    public override void VisitTypeOfExpression(TypeOfExpressionSyntax n) => Decide("reflection", n, "B# has no reflection, so `typeof` gives nothing to look at", "use a type parameter, `nameof` or `@derive`");
    public override void VisitArrayType(ArrayTypeSyntax n) => base.VisitArrayType(n);
    public override void VisitPointerType(PointerTypeSyntax n) => Decide("unsafe", n, "pointers belong only to the base library in B#", "use a `view T[]`, as in `array[1..3]`");

    private static bool IsCollection(ITypeSymbol? t) => t is IArrayTypeSymbol || t is INamedTypeSymbol n && t.SpecialType != SpecialType.System_String && !Shapes.InSource(n) && n.Name is not ("IEnumerable" or "IOrderedEnumerable") && n.AllInterfaces.Any(i => i.Name == "IEnumerable");
}
