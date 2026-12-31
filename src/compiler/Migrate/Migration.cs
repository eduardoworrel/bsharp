using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace BSharp.Migrate;

/// <summary>One thing for a person to look at, where it was in C# and where it is now.</summary>
public sealed record MigrationNote(FindingKind Kind, string Code, string Reason, string? Advice, string From, int FromLine, string To, int ToLine);
public sealed record MigratedFile(string From, string To, string Text);

/// <summary>What became of a C# program.</summary>
public sealed class MigrationResult
{
    public required IReadOnlyList<MigratedFile> Files { get; init; }
    public required IReadOnlyList<MigrationNote> Notes { get; init; }
    /// <summary>Functions, and those among them that nothing is left to decide about.</summary>
    public required int Functions { get; init; }
    public required int Ready { get; init; }
    public required int Arithmetic { get; init; }
    /// <summary>The result has no errors.</summary>
    public required bool Compiles { get; init; }
    public IEnumerable<MigrationNote> Decisions => Notes.Where(n => n.Kind == FindingKind.Decision);
    public IEnumerable<MigrationNote> Checks => Notes.Where(n => n.Kind == FindingKind.Check);
}

/// <summary>
/// Converts, asks the B# compiler, and repairs what it says until nothing more can be learned from it. Every round starts again from the C#.
/// A repair never changes what the program does: it says who owns a value, or copies one that nobody can tell from the original.
/// </summary>
public sealed class Migration
{
    private const int Rounds = 40;
    private readonly CSharpInput _input;
    private readonly bool _single;
    private readonly Facts _facts;

    private sealed record Output(SyntaxTree From, string Path, Converter Converter, Rendered Rendered);

    /// <param name="single">One text in and one text out: what the program needs from .NET goes at its end.</param>
    public static MigrationResult Run(CSharpInput input, bool single) => new Migration(input, single).Run();

    private Migration(CSharpInput input, bool single)
    {
        (_input, _single) = (input, single);
        _facts = new(input.Compilation, input.Trees, Converter.Effects);
    }

    private string Target(string path) => Path.ChangeExtension(Path.IsPathRooted(path) && _input.Root != "" ? Path.GetRelativePath(_input.Root, path) : path, ".bs");

    private MigrationResult Run()
    {
        Analysis.Mark();
        for (int round = 0; ; round++)
        {
            var outputs = _input.Trees.Select(t => { var c = new Converter(_facts, t, _facts.Model(t.GetRoot()), _input.Checked); return new Output(t, Target(t.FilePath), c, c.Convert()); }).ToList();
            var support = Support.Write(outputs.SelectMany(o => o.Converter.Used));
            var texts = outputs.Select(o => (o.Path, o.Rendered.Text)).ToList();
            if (support != "")
                if (_single) texts[^1] = (texts[^1].Path, $"{texts[^1].Text.TrimEnd()}\n\n{support}"); else texts.Add(("CSharp.bs", support));
            var trees = texts.Select(t => Frontend.Parse(t.Text, t.Path)).ToList();
            bool program = trees.Any(t => t.GetCompilationUnitRoot().Members.Any(m => m is GlobalStatementSyntax)) || _input.Compilation.GetSymbolsWithName("Main", SymbolFilter.Member).Any(s => s is IMethodSymbol m && Facts.IsMain(m));
            var analysis = Analysis.Run(Frontend.Create("migrated", trees, program ? OutputKind.ConsoleApplication : OutputKind.DynamicallyLinkedLibrary));
            var errors = analysis.Diagnostics.ToList();
            bool learned = false;
            if (round < Rounds) foreach (var d in errors) learned |= Learn(d, outputs, trees);
            // Some things only show when the generic code of the library is written out for these types.
            var late = new List<string>();
            if (!learned && errors.Count == 0 && analysis.Main is { } main)
            {
                var gen = new CGen(analysis.Body, analysis.Late, false);
                gen.Program(main);
                late.AddRange(analysis.Late.Select(d => d.Message).Concat(gen.Errors).Distinct());
            }
            Analysis.Release();
            if (Environment.GetEnvironmentVariable("BSHARP_MIGRATE") == "rounds") { Console.Error.WriteLine($"---- round {round}"); foreach (var d in errors) Console.Error.WriteLine(Driver.Render(d)); }
            if (learned) continue;

            // What is left is for a person. It is written down where it is, and the text is made once more with the notes in it.
            bool noted = false;
            foreach (var d in errors) noted |= Leave(d, outputs, trees);
            if (noted && round <= Rounds) continue;
            return Finish(outputs, texts, errors, late);
        }
    }

    private MigrationResult Finish(List<Output> outputs, List<(string Path, string Text)> texts, List<Diag> errors, List<string> late)
    {
        var notes = new List<MigrationNote>();
        foreach (var e in late) notes.Add(new(FindingKind.Decision, "compiler", e, null, Shown(outputs[0].From.FilePath), 1, outputs[0].Path, 1));
        foreach (var o in outputs)
        {
            var target = SourceText.From(o.Rendered.Text);
            foreach (var f in o.Converter.Findings.OrderBy(f => f.At.SpanStart).DistinctBy(f => (f.Code, f.Reason, f.At.GetLocation().GetLineSpan().StartLinePosition.Line)))
                notes.Add(new(f.Kind, f.Code, f.Reason, f.Advice, Shown(o.From.FilePath), f.At.GetLocation().GetLineSpan().StartLinePosition.Line + 1, o.Path, target.Lines.GetLineFromPosition(o.Rendered.Target(f.At.SpanStart)).LineNumber + 1));
        }
        int all = 0, ready = 0;
        foreach (var o in outputs)
            foreach (var n in o.From.GetRoot().DescendantNodes().Where(IsFunction))
            {
                all++;
                if (!o.Converter.Findings.Any(f => f.Kind == FindingKind.Decision && f.At.Span.IntersectsWith(n.Span) && (n.Span.Contains(f.At.Span) || f.At == n))) ready++;
            }
        var files = texts.Select((t, i) => new MigratedFile(i < outputs.Count ? Shown(outputs[i].From.FilePath) : "", t.Path, t.Text)).ToList();
        return new() { Files = files, Notes = notes, Functions = all, Ready = ready, Arithmetic = outputs.Sum(o => o.Converter.Arithmetic), Compiles = errors.Count == 0 && late.Count == 0 };
        string Shown(string path) => Path.IsPathRooted(path) && _input.Root != "" ? Path.GetRelativePath(_input.Root, path) : path;
    }

    private static bool IsFunction(SyntaxNode n) => n is BaseMethodDeclarationSyntax { Body: not null } or BaseMethodDeclarationSyntax { ExpressionBody: not null } or LocalFunctionStatementSyntax or AccessorDeclarationSyntax { Body: not null } or AccessorDeclarationSyntax { ExpressionBody: not null }
        or PropertyDeclarationSyntax { ExpressionBody: not null } or IndexerDeclarationSyntax { ExpressionBody: not null };

    // ---- learning from the compiler ----

    /// <summary>The C# behind a place in the result.</summary>
    private static SyntaxNode? Origin(Location at, List<Output> outputs, List<SyntaxTree> trees)
    {
        int i = at.SourceTree is { } t ? trees.IndexOf(t) : -1;
        if (i < 0 || i >= outputs.Count) return null;
        var o = outputs[i];
        if (at.SourceSpan.Start >= o.Rendered.Text.Length) return null;
        var span = o.Rendered.Source(at.SourceSpan);
        var root = o.From.GetRoot();
        if (span.End > root.FullSpan.End) return null;
        return root.FindNode(span, getInnermostNodeForTie: true);
    }

    private bool Learn(Diag d, List<Output> outputs, List<SyntaxTree> trees)
    {
        if (Origin(d.Location, outputs, trees) is not { } at) return false;
        var e = at as ExpressionSyntax ?? (at as ArgumentSyntax)?.Expression ?? (at as EqualsValueClauseSyntax)?.Value ?? (at as ArrowExpressionClauseSyntax)?.Expression;
        switch (d.Id)
        {
            case "BS1002": return e != null && _facts.Changed(e, at);
            case "BS1007" or "BS1003" or "BS1006" or "BS1010" or "BS1013": return e != null && Own(e);
            case "BS1004" when at.FirstAncestorOrSelf<ExpressionStatementSyntax>() is { } taken && _facts.Lifted.Keys.Any(k => k.SyntaxTree == taken.SyntaxTree && taken.Span.Contains(k.Span)):
                return _facts.Owner(at).Method?.ContainingType.OriginalDefinition is { Arity: > 0 } generic && _facts.OwnedType.Add(generic);
            // Something else borrows it: the copy goes where the borrow began.
            case "BS1004" or "BS1005" when d.Notes is [var (from, _), ..]:
                return Origin(from, outputs, trees) is { } began && ((began as ExpressionSyntax ?? (began as VariableDeclaratorSyntax)?.Initializer?.Value ?? (began as ArgumentSyntax)?.Expression) is { } b) && Own(b, copy: true);
            case "BS1001": return e != null && KeepBefore(e);
            // Another name through which a field changes.
            case "BS1009" when e != null && _facts.Model(e).GetSymbolInfo(Shapes.Bare(e)).Symbol is IFieldSymbol { IsReadOnly: true, IsStatic: false } kept && Shapes.InSource(kept): return _facts.Rewritten.Add(kept.OriginalDefinition);
            // Programs older than `string?` do not say what may be null, so it shows in what they do.
            case "CS8600" or "CS8601" or "CS8603" or "CS8604" or "CS8625": return e != null && _facts.SetNullable(Holder(e));
            case "CS8618" when d.Message.Split('\'') is [_, var member, ..]:
                return at.AncestorsAndSelf().OfType<TypeDeclarationSyntax>().FirstOrDefault() is { } type && _facts.Model(type).GetDeclaredSymbol(type) is { } made0 && _facts.SetNullable(made0.GetMembers(member).FirstOrDefault(m => m is IFieldSymbol or IPropertySymbol));
            case "CS8602":
                if (e == null) return false;
                // The copy that was added is what cannot be made of null.
                if (_facts.Cloned.Contains(Shapes.Bare(e))) return _facts.Perhaps.Add(Shapes.Bare(e));
                return Used(e) is { } used && _facts.Present.Add(used);
            case "BS1008": return Lift(at);
            // A collection that was lent is not taken for a sequence.
            case "CS1503" or "CS0411" when d.Message.Contains("System.view"): return e != null && !Facts.IsNull(e) && Items(_facts.Model(e).GetTypeInfo(e).Type) && _facts.Iterated.Add(e);
            // A result that a type of the caller stands for may be a borrow, unless it is said that it is not.
            case "BS1014": return at.FirstAncestorOrSelf<MethodDeclarationSyntax>() is { } made && _facts.Model(made).GetDeclaredSymbol(made) is { ReturnType: ITypeParameterSymbol { TypeParameterKind: TypeParameterKind.Method } } maker && _facts.OwnedType.Add(_facts.Family(maker));
            case "BS1016": return Property(at) is { } p && _facts.OwnedProperty.Add(_facts.Family(p));
            case "BS1017": return Property(at) is { } q && Getter(q) is { } value && Own(value, copy: true);
            default: return false;
        }
    }

    /// <summary>What holds the value of this expression from now on, if the program declares it.</summary>
    private ISymbol? Holder(ExpressionSyntax e)
    {
        SyntaxNode n = e;
        while (n.Parent is ParenthesizedExpressionSyntax or CastExpressionSyntax or SwitchExpressionArmSyntax or SwitchExpressionSyntax or PostfixUnaryExpressionSyntax { RawKind: (int)SyntaxKind.SuppressNullableWarningExpression }
            || n.Parent is ConditionalExpressionSyntax c && c.Condition != n || n.Parent is BinaryExpressionSyntax { RawKind: (int)SyntaxKind.CoalesceExpression } b && b.Right == n) n = n.Parent;
        var model = _facts.Model(n);
        switch (n.Parent)
        {
            case EqualsValueClauseSyntax { Parent: { } declared }: return model.GetDeclaredSymbol(declared);
            case AssignmentExpressionSyntax { RawKind: (int)SyntaxKind.SimpleAssignmentExpression or (int)SyntaxKind.CoalesceAssignmentExpression } a when a.Right == n: return a.Left is ElementAccessExpressionSyntax ? null : model.GetSymbolInfo(a.Left).Symbol;
            case ArgumentSyntax { Parent.Parent: { } call } when model.GetSymbolInfo(call).Symbol is IMethodSymbol m: return _facts.Arguments(call, m).FirstOrDefault(x => x.Argument == n).Parameter;
            case ReturnStatementSyntax or ArrowExpressionClauseSyntax when _facts.Owner(n) is ({ } owner, false):
                return n.Ancestors().OfType<LocalFunctionStatementSyntax>().FirstOrDefault() is { } local ? model.GetDeclaredSymbol(local) : owner is { MethodKind: MethodKind.PropertyGet, AssociatedSymbol: { } p } ? p : owner.IsAsync || Shapes.Awaited(owner.ReturnType, _input.Compilation) != null ? null : owner;
            default: return null;
        }
    }
    /// <summary>The expression that is asked for something, when it can take a `!`.</summary>
    private static ExpressionSyntax? Used(ExpressionSyntax e)
    {
        if (e.Parent is MemberAccessExpressionSyntax m && m.Name == e) e = m;
        if (e.Parent is ConditionalAccessExpressionSyntax) return null;
        return e is IdentifierNameSyntax or MemberAccessExpressionSyntax or InvocationExpressionSyntax or ElementAccessExpressionSyntax or ParenthesizedExpressionSyntax ? e : null;
    }

    private IPropertySymbol? Property(SyntaxNode at) => at.AncestorsAndSelf().OfType<BasePropertyDeclarationSyntax>().FirstOrDefault() is { } p ? _facts.Model(p).GetDeclaredSymbol(p) as IPropertySymbol : null;
    private static ExpressionSyntax? Getter(IPropertySymbol p) => p.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() switch
    {
        PropertyDeclarationSyntax { ExpressionBody.Expression: var e } when e != null => e,
        PropertyDeclarationSyntax { AccessorList: { } l } => l.Accessors.FirstOrDefault(a => a.IsKind(SyntaxKind.GetAccessorDeclaration)) is { } g ? g.ExpressionBody?.Expression ?? g.Body?.Statements.OfType<ReturnStatementSyntax>().LastOrDefault()?.Expression : null,
        _ => null,
    };

    /// <summary>A value of one's own is needed where the program has another name for it.</summary>
    private bool Own(ExpressionSyntax e, bool copy = false)
    {
        e = Shapes.Bare(e);
        switch (e)
        {
            // Only the sides that are borrowed need something.
            case ConditionalExpressionSyntax c: return Own(c.WhenTrue, copy) | Own(c.WhenFalse, copy);
            case BinaryExpressionSyntax { RawKind: (int)SyntaxKind.CoalesceExpression } b: return Own(b.Left, copy) | Own(b.Right, copy);
            case SwitchExpressionSyntax s: return s.Arms.Aggregate(false, (any, a) => any | Own(a.Expression, copy));
            case LiteralExpressionSyntax or InterpolatedStringExpressionSyntax or ThrowExpressionSyntax or BaseObjectCreationExpressionSyntax or LambdaExpressionSyntax or ArrayCreationExpressionSyntax: return false;
        }
        var model = _facts.Model(e);
        var type = model.GetTypeInfo(e).Type;
        bool plain = Shapes.Immutable(type);
        var symbol = model.GetSymbolInfo(e).Symbol;
        if (e is InvocationExpressionSyntax && type?.SpecialType != SpecialType.System_String && !(symbol != null && _facts.ViewResult.Contains(_facts.Family(symbol)))) return false;
        if (_facts.Cloned.Contains(e)) return false;
        if (!copy && !_facts.Moved.Contains(e))
        {
            if (symbol is ILocalSymbol l && _facts.Borrowed(l) is null && !Loops(l) && !Given(l) && !_kept.Contains(e)) return _facts.Moved.Add(e);
            if (symbol is IParameterSymbol p && !_kept.Contains(e) && (!plain || p.ContainingSymbol is IMethodSymbol { MethodKind: MethodKind.Constructor }) && p.RefKind == RefKind.None && !Lambda(p))
            {
                if (_facts.SetMove(p, true)) { _facts.Moved.Add(e); return true; }
                if (_facts.Move(p)) return _facts.Moved.Add(e);
                // The parameters of a record, or of a class with them after its name, own what they are given.
                if (IsPrimary(p)) return _facts.Moved.Add(e);
            }
        }
        // `x = F(x)`: the place gets another value before anyone looks at it.
        if (!copy && !_facts.Moved.Contains(e) && symbol is IFieldSymbol { IsStatic: false } or IPropertySymbol { IsStatic: false, SetMethod: not null } && !plain
            && e.FirstAncestorOrSelf<AssignmentExpressionSyntax>() is { } a && a.Right.Span.Contains(e.Span) && SyntaxFactory.AreEquivalent(Shapes.Bare(a.Left), e)
            // An error on the way would leave the place empty, and in C# it keeps what it had.
            && !a.Right.DescendantNodesAndSelf().Any(x => _facts.ErrorsOf(x).Count > 0)) return _facts.Moved.Add(e);
        if (plain) { _facts.Moved.Remove(e); return _facts.Cloned.Add(e); }
        // A function that only looks something up gives a borrow of it.
        if (!copy && e.FirstAncestorOrSelf<AnonymousFunctionExpressionSyntax>() is null && IsResult(e) && _facts.Owner(e).Method is { MethodKind: MethodKind.Ordinary } m) return _facts.ViewResult.Add(_facts.Family(m));
        return false;
    }

    /// <summary>`root = Insert(root, x)` changes `this` and takes a part of it: the part is taken first, if nothing that runs meanwhile looks at it.</summary>
    private bool Lift(SyntaxNode at)
    {
        if (at.FirstAncestorOrSelf<ExpressionStatementSyntax>() is not { Parent: BlockSyntax, Expression: AssignmentExpressionSyntax { RawKind: (int)SyntaxKind.SimpleAssignmentExpression } a } s) return false;
        var tree = s.SyntaxTree.GetText();
        if (tree.ToString(TextSpan.FromBounds(tree.Lines.GetLineFromPosition(s.SpanStart).Start, s.SpanStart)).Trim() != "") return false;
        var model = _facts.Model(s);
        var moved = _facts.Moved.OfType<ExpressionSyntax>().Where(m => m.SyntaxTree == s.SyntaxTree && a.Right.Span.Contains(m.Span) && Facts.Receiver(m) is null or ThisExpressionSyntax && model.GetSymbolInfo(m).Symbol is IFieldSymbol or IPropertySymbol).ToList();
        if (moved is not [var place] || model.GetSymbolInfo(place).Symbol is not { } part) return false;
        // The place has to hold something meanwhile.
        if (part is not (IFieldSymbol { NullableAnnotation: Microsoft.CodeAnalysis.NullableAnnotation.Annotated } or IPropertySymbol { NullableAnnotation: Microsoft.CodeAnalysis.NullableAnnotation.Annotated, SetMethod: not null })) return false;
        if (a.Right.DescendantNodes().Any(x => x != place && !place.Contains(x) && x is SimpleNameSyntax && SymbolEqualityComparer.Default.Equals(model.GetSymbolInfo(x).Symbol, part))) return false;
        if (a.Right.DescendantNodesAndSelf().Any(x => model.GetSymbolInfo(x).Symbol is IMethodSymbol m && _facts.MayRead(m, part))) return false;
        var name = "held";
        for (int i = 2; model.LookupSymbols(s.SpanStart, name: name).Any() || s.Parent.DescendantTokens().Any(t => t.ValueText == name); i++) name = $"held{i}";
        return _facts.Lifted.TryAdd(place, name);
    }

    private static bool Items(ITypeSymbol? t) => t is IArrayTypeSymbol || t is INamedTypeSymbol && Shapes.Full(t).StartsWith("System.Collections.Generic.") && !Facts.IsSequence(t);
    private static bool IsPrimary(IParameterSymbol p) => p.ContainingSymbol.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() is TypeDeclarationSyntax;
    private static bool Lambda(IParameterSymbol p) => p.ContainingSymbol is IMethodSymbol { MethodKind: MethodKind.AnonymousFunction };
    private static bool Loops(ILocalSymbol l) => l.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() is ForEachStatementSyntax;
    /// <summary>Names that a pattern gives to a part of something.</summary>
    private static bool Given(ILocalSymbol l) => l.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() is SingleVariableDesignationSyntax { Parent: DeclarationPatternSyntax or VarPatternSyntax or RecursivePatternSyntax or ParenthesizedVariableDesignationSyntax or DeclarationExpressionSyntax };
    private static bool IsResult(ExpressionSyntax e)
    {
        SyntaxNode n = e;
        while (n.Parent is ParenthesizedExpressionSyntax or ConditionalExpressionSyntax or SwitchExpressionArmSyntax or SwitchExpressionSyntax or BinaryExpressionSyntax { RawKind: (int)SyntaxKind.CoalesceExpression }) n = n.Parent;
        return n.Parent is ReturnStatementSyntax or ArrowExpressionClauseSyntax;
    }

    /// <summary>Places that must not give their value away, because it is used again.</summary>
    private readonly HashSet<SyntaxNode> _kept = [];

    /// <summary>Something is used after it was moved: the moves of it before that become copies, if nobody can tell.</summary>
    private bool KeepBefore(ExpressionSyntax used)
    {
        used = Shapes.Bare(used);
        var symbol = _facts.Model(used).GetSymbolInfo(used).Symbol;
        // The compiler names the whole expression that uses it.
        if (symbol is not (ILocalSymbol or IParameterSymbol) && used.DescendantNodes().OfType<IdentifierNameSyntax>().FirstOrDefault(x => _facts.Model(x).GetSymbolInfo(x).Symbol is ILocalSymbol or IParameterSymbol
            && _facts.Moved.Any(m => m.SyntaxTree == x.SyntaxTree && m != x && m.SpanStart < x.SpanStart && SymbolEqualityComparer.Default.Equals(_facts.Model(m).GetSymbolInfo(m).Symbol, _facts.Model(x).GetSymbolInfo(x).Symbol))) is { } inside) return KeepBefore(inside);
        if (symbol is null || !Shapes.Immutable(symbol switch { ILocalSymbol l => l.Type, IParameterSymbol p => p.Type, _ => null })) return false;
        bool any = false;
        foreach (var m in _facts.Moved.Where(m => m.SyntaxTree == used.SyntaxTree && SymbolEqualityComparer.Default.Equals(_facts.Model(m).GetSymbolInfo(m).Symbol, symbol)).ToList())
        {
            // The last one can keep its move, unless a loop comes back to it.
            if (m.SpanStart > used.SpanStart && m != used) continue;
            if (m == used && _facts.Moved.Any(x => x != m && x.SyntaxTree == m.SyntaxTree && x.SpanStart < m.SpanStart && SymbolEqualityComparer.Default.Equals(_facts.Model(x).GetSymbolInfo(x).Symbol, symbol))) continue;
            _facts.Moved.Remove(m); _kept.Add(m);
            any |= _facts.Cloned.Add(m);
        }
        return any;
    }

    /// <summary>An error that stays: the person decides.</summary>
    private bool Leave(Diag d, List<Output> outputs, List<SyntaxTree> trees)
    {
        if (Origin(d.Location, outputs, trees) is not { } at) return false;
        var i = trees.IndexOf(d.Location.SourceTree!);
        // Where a decision is already asked for, what the compiler says about the same thing adds nothing.
        var place = at.FirstAncestorOrSelf<SyntaxNode>(n => n is StatementSyntax or MemberDeclarationSyntax or AccessorDeclarationSyntax) ?? at;
        if (outputs[i].Converter.Findings.Any(f => f.Kind == FindingKind.Decision && (place.Span.Contains(f.At.Span) || f.At.Span.Contains(at.Span) && f.Code != "compiler"))) return false;
        // The use of something that is still to be decided about.
        foreach (var n in place.DescendantNodesAndSelf().OfType<SimpleNameSyntax>().Where(n => at.Span.IntersectsWith(n.Span)))
            if (_facts.Model(n).GetSymbolInfo(n).Symbol?.DeclaringSyntaxReferences.FirstOrDefault() is { } where && outputs.Any(o => o.From == where.SyntaxTree && o.Converter.Findings.Any(f => f.Kind == FindingKind.Decision && f.Code != "compiler" && f.At.Span.Contains(where.Span) && f.At is BaseFieldDeclarationSyntax or BasePropertyDeclarationSyntax or LocalDeclarationStatementSyntax)))
                return _facts.Unsolved.TryAdd(at, ($"`{n.Identifier.ValueText}` is still to be decided about, where it is declared", null));
        return _facts.Unsolved.TryAdd(at, Say(d, at));
    }

    private (string, string?) Say(Diag d, SyntaxNode at)
    {
        var name = at.ToString().ReplaceLineEndings(" ");
        if (name.Length > 40) name = name[..40] + "…";
        return d.Id switch
        {
            "BS1007" or "BS1003" or "BS1010" => ($"`{name}` would have two owners", "decide who keeps it: `move` it here, lend it with `view`, copy it with `.Clone()`, or share it with `Shared<T>`"),
            "BS1001" => ($"`{(d.Message.Split('`') is [_, var used, ..] ? used : name)}` is used after it was given to somebody else", "use it before that, or keep an identifier instead of the object"),
            "BS1002" when at.DescendantNodesAndSelf().OfType<IdentifierNameSyntax>().Select(i => _facts.Model(i).GetSymbolInfo(i).Symbol).OfType<ILocalSymbol>().FirstOrDefault() is { } l
                && l.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() is VariableDeclaratorSyntax { Initializer.Value: InvocationExpressionSyntax } => ($"`{name}` changes `{l.Name}`, which was looked up, and a lookup gives something to look at", "find where it is and change it there: `int i = items.FindIndex(…); if (i >= 0) items[i].Count = 1;`, or `items[key].Count = 1`"),
            "BS1002" => ($"`{name}` changes through a name that only looks at it", d.Hint),
            _ => ($"{d.Id}: {d.Message.ReplaceLineEndings(" ")}", d.Hint),
        };
    }
}
