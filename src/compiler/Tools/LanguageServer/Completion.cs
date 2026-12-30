using System.Text.Json.Nodes;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace BSharp.Tools;

// Completion and signature help.
public sealed partial class LanguageServer
{
    private sealed record Item(string Label, int Kind, ISymbol? Symbol = null, string? Insert = null, int Rank = 5, string? Detail = null, string? Documentation = null, int Order = 0);

    /// <summary>Symbols behind the last list, for resolving one item.</summary>
    private List<ISymbol?> _offered = [];
    private int _offer;

    private static readonly string[] s_statementWords = ["var", "if", "else", "for", "foreach", "while", "do", "switch", "return", "break", "continue", "try", "catch", "fail", "defer", "errdefer", "provide", "scope", "fork", "const", "unchecked"];
    private static readonly string[] s_expressionWords = ["new", "true", "false", "null", "this", "base", "default", "move", "mut", "fork", "nameof", "is", "switch", "with", "and", "or", "not", "in", "when"];
    private static readonly string[] s_typeWords = ["bool", "byte", "char", "double", "float", "int", "long", "nint", "object", "sbyte", "short", "string", "uint", "ulong", "ushort", "void", "view"];
    private static readonly string[] s_memberWords = ["public", "private", "protected", "internal", "static", "readonly", "const", "virtual", "abstract", "override", "sealed", "mut", "move", "ref", "class", "struct", "record", "enum", "interface"];
    private static readonly string[] s_fileWords = ["namespace", "using", "service", "layer", "type", "test", "delegate", "@derive"];

    private JsonNode Completion(RequestContext c)
    {
        var items = Complete(c);
        _offered = [];
        _offer++;
        var list = new JsonArray();
        foreach (var g in items.GroupBy(i => (i.Label, i.Insert is { } s && s.StartsWith("mut ") || i.Insert is { } m && m.StartsWith("move "))))
        {
            var i = g.First();
            var o = new JsonObject { ["label"] = i.Label, ["kind"] = i.Kind, ["sortText"] = $"{i.Rank}{(i.Order > 0 ? i.Order.ToString("000") : "")}{i.Label}" };
            if (i.Insert != null)
            {
                o["insertText"] = i.Insert;
                if (i.Insert.Contains('$')) o["insertTextFormat"] = 2;
            }
            int overloads = g.Count(x => x.Symbol != null) - 1;
            if (i.Detail != null) o["detail"] = i.Detail;
            else if (overloads > 0) o["detail"] = $"{Display.Signature(i.Symbol!)} (+{overloads})";
            if (i.Documentation != null) o["documentation"] = Markdown("", i.Documentation);
            if (i.Symbol is IMethodSymbol && i.Insert?.EndsWith("($0)") == true) o["command"] = new JsonObject { ["title"] = "parameters", ["command"] = "editor.action.triggerParameterHints" };
            o["data"] = new JsonArray(_offer, _offered.Count);
            _offered.Add(i.Symbol);
            list.Add((JsonNode)o);
        }
        return new JsonObject { ["isIncomplete"] = false, ["items"] = list };
    }

    private JsonNode? ResolveCompletion(JsonNode? item)
    {
        if (item?.DeepClone() is not JsonObject o) return null;
        if (o["data"] is JsonArray { Count: 2 } d && (int)d[0]! == _offer && (int)d[1]! is var i && i < _offered.Count && _offered[i] is { } s)
        {
            if (o["detail"] is null) o["detail"] = Display.Signature(s);
            if (o["documentation"] is null && Symbols.Documentation(s) is { Length: > 0 } text) o["documentation"] = Markdown("", text);
        }
        return o;
    }

    private static IEnumerable<Item> Complete(RequestContext c)
    {
        var root = c.Root;
        if (InText(root, c.Position)) return [];
        var before = Structure.TokenBefore(root, c.Position);
        // Inside a word, what matters is what comes before the word.
        if (before.Span.End == c.Position && before.Span.Length > 0 && (SyntaxFacts.IsIdentifierPartCharacter(before.Text[^1]) || before.Text[0] == '@'))
        {
            if (char.IsDigit(before.Text[0])) return [];
            before = Structure.TokenBefore(root, before.SpanStart);
        }
        int at = c.Position;
        if (before.IsKind(SyntaxKind.DotToken)) return Members(c, before, at);
        if (before.Text is "needs" or "fails" && Structure.TokenBefore(root, before.SpanStart).Text is ")") return Effects(c, before.Text, at);
        var clause = before.Parent?.AncestorsAndSelf().OfType<TypeParameterConstraintClauseSyntax>().FirstOrDefault();
        if (clause != null && before.Text is "needs" or "fails" or "," && clause.WhereKeyword.Text is "needs" or "fails")
            return Effects(c, clause.WhereKeyword.Text, at);
        if (before.Parent?.AncestorsAndSelf().OfType<AttributeSyntax>().FirstOrDefault() is { Name: IdentifierNameSyntax { Identifier.Text: "@derive" } } && before.Text is "(" or ",")
            return Words.Traits.Select(t => new Item(t, 8)).Concat(Types(c, at, t => t.GetAttributes().Any(a => a.AttributeClass?.Name is "ShapeTraitAttribute" or "ShapeTrait")).Select(i => i with { Kind = 8 }));
        if (before.IsKind(SyntaxKind.NewKeyword)) return Created(c, before, at);
        if (before.Text is "service" or "layer" or "class" or "struct" or "enum" or "interface" or "record" or "namespace" or "type" && (Words.IsKeyword(before) || !before.IsKind(SyntaxKind.IdentifierToken))) return [];
        var r = new List<Item>();
        if (Governed(c, before) is { } governed) r.AddRange(CasesOf(c, governed));

        bool type = before.Parent?.AncestorsAndSelf().Any(a => a is BlockSyntax or ArrowExpressionClauseSyntax or GlobalStatementSyntax or EqualsValueClauseSyntax) != true
            && before.Parent?.AncestorsAndSelf().Any(a => a is TypeDeclarationSyntax or ParameterListSyntax) == true;
        if (ExpectedParameter(c, before) is { } expected) r.AddRange(Arguments(c, expected, at));
        foreach (var s in c.Model.LookupSymbols(at))
            if (Offer(c, s, at) is { } item && (!type || s is INamespaceOrTypeSymbol)) r.Add(item);
        if (c.Program.Dotnet is { } net) r.AddRange(DotnetOpened(c, net).Where(i => !r.Any(x => x.Label == i.Label)).ToList());
        bool start = before.IsKind(SyntaxKind.None) || before.Text is ";" or "{" or "}";
        IEnumerable<string> words = type ? s_typeWords.Concat(s_memberWords).Concat(s_fileWords)
            : start ? s_statementWords.Concat(s_expressionWords).Concat(s_typeWords).Concat(before.Parent?.AncestorsAndSelf().Any(a => a is BlockSyntax) == true ? [] : s_memberWords.Concat(s_fileWords))
            : before.Text is ")" ? ["needs", "fails", "where", .. s_statementWords, .. s_expressionWords, .. s_typeWords] : s_expressionWords.Concat(s_typeWords);
        r.AddRange(words.Distinct().Select(w => new Item(w, 14, Rank: 7)));
        if (start) r.AddRange(Snippets(before));
        return r;
    }

    private static IEnumerable<Item> Effects(RequestContext c, string word, int at)
        => Types(c, at, word == "needs" ? t => t.IsService() : t => t.TypeKind is TypeKind.Class or TypeKind.Struct && !t.IsStatic && !t.IsSumCase());

    private static bool InText(SyntaxNode root, int position)
    {
        var trivia = root.FindTrivia(position > 0 ? position - 1 : 0);
        if (trivia.Kind() is SyntaxKind.SingleLineCommentTrivia or SyntaxKind.MultiLineCommentTrivia or SyntaxKind.SingleLineDocumentationCommentTrivia && trivia.SpanStart < position) return true;
        var t = position > 0 ? root.FindToken(position - 1) : default;
        return t.Kind() is SyntaxKind.StringLiteralToken or SyntaxKind.CharacterLiteralToken or SyntaxKind.InterpolatedStringTextToken or SyntaxKind.SingleLineRawStringLiteralToken or SyntaxKind.MultiLineRawStringLiteralToken
            && t.SpanStart < position && (position < t.Span.End || t.ContainsDiagnostics || t.IsKind(SyntaxKind.InterpolatedStringTextToken));
    }

    private static IEnumerable<Item> Snippets(SyntaxToken before)
    {
        bool code = before.Parent?.AncestorsAndSelf().Any(a => a is BlockSyntax) == true;
        bool type = !code && before.Parent?.AncestorsAndSelf().Any(a => a is TypeDeclarationSyntax) == true;
        (string, string, string)[] all = code
            ? [("foreach", "foreach (var ${1:x} in ${2:items})\n{\n    $0\n}", "loop over a collection"), ("for", "for (int ${1:i} = 0; ${1:i} < ${2:n}; ${1:i}++)\n{\n    $0\n}", "counting loop"),
               ("try", "try { $1 }\ncatch (${2:Error} e) { $0 }", "handle an error"), ("provide", "provide (${1:new Layer()})\n{\n    $0\n}", "supply a service")]
            : type ? [("prop", "public ${1:int} ${2:Name} { get; set; }$0", "property"), ("test", "test \"${1:name}\"\n{\n    $0\n}", "test")]
            : [("test", "test \"${1:name}\"\n{\n    $0\n}", "test"), ("service", "service ${1:Name}\n{\n    $0\n}", "service declaration"), ("layer", "layer ${1:Name} : ${2:Service}\n{\n    $0\n}", "service implementation"),
               ("enum", "enum ${1:Name} { ${2:Case(int Value)}, ${3:Empty} }$0", "sum type"), ("type", "type ${1:Name} = ${2:int} where value ${3:> 0};$0", "refinement"), ("fn", "static ${1:void} ${2:Name}($3)\n{\n    $0\n}", "function")];
        return all.Select(s => new Item(s.Item1, 15, Insert: s.Item2, Rank: 6, Detail: s.Item3));
    }

    private static Item? Offer(RequestContext c, ISymbol s, int position, bool member = false)
    {
        if (s.Name.Length == 0 || !SyntaxFacts.IsIdentifierStartCharacter(s.Name[0]) || s.Name.StartsWith("__") || s.IsImplicitlyDeclared && s is not (IPropertySymbol or IMethodSymbol { ContainingType.IsRecord: true })) return null;
        if (s is INamedTypeSymbol { SpecialType: SpecialType.System_Array or SpecialType.System_ValueType or SpecialType.System_Enum or SpecialType.System_Delegate or SpecialType.System_MulticastDelegate }) return null;
        if (s is INamedTypeSymbol { Name: "Globals" or "View" or "moveAttribute" or "testAttribute" or "deriveAttribute" or "Nullable" }) return null;
        if (s is ILocalSymbol l && l.Locations is [{ IsInSource: true } at, ..] && at.SourceTree == c.Tree && at.SourceSpan.Start >= position) return null;
        if (s is IMethodSymbol { MethodKind: not (MethodKind.Ordinary or MethodKind.LocalFunction or MethodKind.ReducedExtension) }) return null;
        if (s is IMethodSymbol { Name: "Propagate" or "Fork" }) return null;
        int rank = s switch { ILocalSymbol or IParameterSymbol => 2, _ when s.ContainingType is { SpecialType: SpecialType.System_Object } => 8, INamespaceSymbol => 7, INamedTypeSymbol => 5, _ => member ? 3 : 4 };
        return s switch
        {
            IMethodSymbol m => new Item(m.Name, Display.IsGlobals(m.ContainingType) || m.MethodKind == MethodKind.LocalFunction ? 3 : 2, m, m.Parameters.IsEmpty ? m.Name + "()" : m.Name + "($0)", rank),
            IPropertySymbol { IsIndexer: true } => null,
            IPropertySymbol p => new Item(p.Name, 10, p, null, rank),
            IFieldSymbol { ContainingType.TypeKind: TypeKind.Enum } f => new Item(f.Name, 20, f, null, 3),
            IFieldSymbol f => new Item(f.Name, f.IsConst ? 21 : 5, f, null, rank),
            INamedTypeSymbol t => TypeItem(t, rank),
            ITypeParameterSymbol t => new Item(t.Name, 25, t, null, 3),
            INamespaceSymbol n => new Item(n.Name, 9, n, null, rank),
            ILocalSymbol or IParameterSymbol or IRangeVariableSymbol => new Item(s.Name, 6, s, null, rank),
            _ => null,
        };
    }

    private static Item TypeItem(INamedTypeSymbol t, int rank)
    {
        if (t.IsSumCase()) return CaseItem(t, 1);
        return new Item(t.Name, t.IsUnion || t.TypeKind == TypeKind.Enum ? 13 : t.TypeKind switch { TypeKind.Interface => 8, TypeKind.Struct => 22, _ => 7 }, t, t.Arity > 0 ? t.Name + "<$0>" : null, rank);
    }

    private static Item CaseItem(INamedTypeSymbol t, int rank, bool pattern = false)
    {
        var ps = (SymbolFacts.Syntax(t) as RecordDeclarationSyntax)?.ParameterList?.Parameters;
        if (ps is null) return new Item(t.Name, 20, t, null, rank);
        if (!pattern) return new Item(t.Name, 20, t, t.Name + "($0)", rank);
        return new Item(t.Name, 20, t, t.Name + "(" + string.Join(", ", ps.Value.Select((p, i) => $"var ${{{i + 1}:{Lower(p.Identifier.ValueText)}}}")) + ")", rank);
    }

    private static string Lower(string s)
    {
        var l = char.ToLowerInvariant(s[0]) + s[1..];
        return SyntaxFacts.GetKeywordKind(l) != SyntaxKind.None || Words.Contains(l) ? l + "Value" : l;
    }

    /// <summary>After a dot.</summary>
    private static IEnumerable<Item> Members(RequestContext c, SyntaxToken dot, int at)
    {
        SyntaxNode? left = dot.Parent switch
        {
            MemberAccessExpressionSyntax m => m.Expression,
            QualifiedNameSyntax q => q.Left,
            MemberBindingExpressionSyntax b => b.Ancestors().OfType<ConditionalAccessExpressionSyntax>().FirstOrDefault()?.Expression,
            _ => null,
        };
        if (left is null) yield break;
        var net = c.Program.Dotnet;
        if (net != null && DotnetNamed(c, net, left) is { } named && c.Model.GetSymbolInfo(left).Symbol is null or INamespaceOrTypeSymbol)
        {
            foreach (var i in named is INamespaceSymbol x ? DotnetIn(x) : DotnetMembers(c, net, (INamedTypeSymbol)named, true)) yield return i;
            yield break;
        }
        // `using Dotnet.System.IO` wins over the `System.IO` that every file opens. The binding only has the .NET types that the program already uses.
        if (net != null && left is IdentifierNameSyntax { Identifier.ValueText: var simple } && c.Model.GetSymbolInfo(left).Symbol is INamedTypeSymbol { ContainingNamespace: { } home }
            && home.ToDisplayString() is ("System.IO" or "System.Linq" or "System.Threading" or "System.Threading.Tasks")
            && c.Root.DescendantNodes(x => x is CompilationUnitSyntax or BaseNamespaceDeclarationSyntax).OfType<UsingDirectiveSyntax>().FirstOrDefault(u => u.Alias is null && u.NamespaceOrType.ToString() == "Dotnet." + home.ToDisplayString()) is { } opened
            && DotnetNamed(c, net, opened.NamespaceOrType) is INamespaceSymbol space && space.GetTypeMembers(simple).FirstOrDefault(IsVisible) is { } wins)
        {
            foreach (var i in DotnetMembers(c, net, wins, true)) yield return i;
            yield break;
        }
        var symbol = c.Model.GetSymbolInfo(left).Symbol ?? c.Model.GetSymbolInfo(left).CandidateSymbols.FirstOrDefault();
        if (symbol is null && c.Model.GetTypeInfo(left).Type is null) symbol = TypeNamed(c, left);
        if (symbol is INamespaceSymbol ns)
        {
            foreach (var s in ns.GetMembers()) if (Offer(c, s, at) is { } i) yield return i;
            yield break;
        }
        bool isType = symbol is ITypeSymbol;
        var type = isType ? (ITypeSymbol)symbol! : c.Model.GetTypeInfo(left).Type;
        type = Symbols.Bare(type);
        if (dot.Parent is MemberBindingExpressionSyntax && type is INamedTypeSymbol n && n.IsSystem("Nullable", 1)) type = n.TypeArguments[0];
        if (type is null) yield break;
        if (net != null && DotnetType(net, type) is { } known)
        {
            foreach (var i in DotnetMembers(c, net, known, isType)) yield return i;
            foreach (var s in isType ? [] : c.Model.LookupSymbols(at, type).Where(IsDotnetHelper)) if (Offer(c, s, at, member: true) is { } i) yield return i;
            yield break;
        }
        bool service = isType && type.IsService();
        if (type is IArrayTypeSymbol)
        {
            yield return new Item("Length", 10, Frontend.Library.GetSpecialType(SpecialType.System_Array).GetMembers("Length").First(), Rank: 3);
            yield return new Item("Clone", 2, Insert: "Clone()", Rank: 3, Detail: $"{Display.Type(type)} Clone()");
            yield break;
        }
        // In enums with payload, the cases come first and in order.
        if (isType) foreach (var (i, x) in Symbols.Cases(type).Index()) yield return CaseItem(x, 1) with { Order = i + 1 };
        foreach (var s in c.Model.LookupSymbols(at, type, includeReducedExtensionMethods: !isType))
        {
            if (s is INamedTypeSymbol x && x.IsSumCase() || s is INamedTypeSymbol && !isType) continue;
            if (isType && !service && !(s.IsStatic || s is INamedTypeSymbol)) continue;
            if (!isType && s.IsStatic && s is not IMethodSymbol { IsExtensionMethod: true }) continue;
            if (Offer(c, s, at, member: true) is { } i) yield return i;
        }
        if (type is INamedTypeSymbol { IsTupleType: true } tuple) foreach (var e in tuple.TupleElements) yield return new Item(e.Name, 5, e, null, 2);
    }

    private static IEnumerable<Item> Types(RequestContext c, int at, Func<INamedTypeSymbol, bool> filter)
        => c.Model.LookupNamespacesAndTypes(at).OfType<INamedTypeSymbol>().Where(filter).Select(t => Offer(c, t, at)).OfType<Item>();

    private static IEnumerable<Item> Created(RequestContext c, SyntaxToken word, int at)
    {
        var target = Symbols.Bare(word.Parent is { } p ? c.Model.GetTypeInfo(p).ConvertedType : null) as INamedTypeSymbol;
        bool providing = word.Parent?.Parent is LockStatementSyntax;
        foreach (var t in c.Model.LookupNamespacesAndTypes(at))
        {
            if (t is INamespaceSymbol && Offer(c, t, at) is { } ns) { yield return ns; continue; }
            if (t is not INamedTypeSymbol { IsAbstract: false, IsStatic: false, TypeKind: TypeKind.Class or TypeKind.Struct } n || n.IsUnion || n.IsSumCase() || n.IsRefinement() || Offer(c, n, at) is not { } i) continue;
            if (providing && !n.AllInterfaces.Any(x => x.IsService())) continue;
            bool fits = target != null && (SymbolEqualityComparer.Default.Equals(n.OriginalDefinition, target.OriginalDefinition) || n.AllInterfaces.Contains(target, SymbolEqualityComparer.Default));
            bool empty = n.InstanceConstructors.All(x => x.Parameters.IsEmpty);
            yield return i with { Insert = n.Arity > 0 ? n.Name + "<$1>($0)" : empty ? n.Name + "()" : n.Name + "($0)", Rank = fits ? 1 : i.Rank };
        }
    }

    /// <summary>The value that a pattern at this point is matched against.</summary>
    private static ExpressionSyntax? Governed(RequestContext c, SyntaxToken before)
    {
        var n = before.Parent;
        if (before.IsKind(SyntaxKind.CaseKeyword)) return n?.Ancestors().OfType<SwitchStatementSyntax>().FirstOrDefault()?.Expression;
        if (before.Text is "is") return (n as IsPatternExpressionSyntax)?.Expression ?? (n as BinaryExpressionSyntax)?.Left;
        if (before.Text is "{" or "," or "or" or "not" && n?.AncestorsAndSelf().TakeWhile(a => a is not StatementSyntax).OfType<SwitchExpressionSyntax>().FirstOrDefault() is { } s && (before.Parent == s || n is PatternSyntax)) return s.GoverningExpression;
        return null;
    }

    private static IEnumerable<Item> CasesOf(RequestContext c, ExpressionSyntax governed)
    {
        var type = Symbols.Bare(c.Model.GetTypeInfo(governed).Type);
        var cases = Symbols.Cases(type).ToList();
        var used = CoveredCases(governed);
        foreach (var (i, x) in cases.Index()) if (!used.Contains(x.Name)) yield return CaseItem(x, 0, pattern: true) with { Order = i + 1 };
        if (type is INamedTypeSymbol { TypeKind: TypeKind.Enum } e)
            foreach (var f in e.GetMembers().OfType<IFieldSymbol>().Where(f => f.IsConst)) yield return new Item($"{e.Name}.{f.Name}", 20, f, null, 0);
    }

    /// <summary>Names of the cases that the arms of a switch already handle without a condition.</summary>
    private static HashSet<string> CoveredCases(ExpressionSyntax governed)
    {
        IEnumerable<PatternSyntax> patterns = governed.Parent switch
        {
            SwitchExpressionSyntax s => s.Arms.Where(a => a.WhenClause is null).Select(a => a.Pattern),
            SwitchStatementSyntax s => s.Sections.SelectMany(x => x.Labels).OfType<CasePatternSwitchLabelSyntax>().Where(l => l.WhenClause is null).Select(l => l.Pattern),
            _ => [],
        };
        var r = new HashSet<string>();
        foreach (var p in patterns)
        {
            var type = p switch { RecursivePatternSyntax x => x.Type, DeclarationPatternSyntax d => d.Type, TypePatternSyntax t => t.Type, ConstantPatternSyntax { Expression: NameSyntax n } => n, _ => null };
            if (p is RecursivePatternSyntax { PositionalPatternClause.Subpatterns: var sub } && sub.Any(s => s.Pattern is not (VarPatternSyntax or DiscardPatternSyntax))) continue;
            if (type != null) r.Add(type.GetLastToken().ValueText);
        }
        return r;
    }

    // ---- arguments ----

    private static (ArgumentListSyntax List, int Index)? CallAt(SyntaxToken before, int position)
    {
        for (var n = before.Parent; n != null; n = n.Parent)
        {
            if (n is ArgumentListSyntax l && l.OpenParenToken.Span.Length > 0 && l.OpenParenToken.Span.End <= position && (l.CloseParenToken.Span.IsEmpty || position <= l.CloseParenToken.SpanStart))
                return (l, l.Arguments.GetSeparators().Count(s => s.Span.End <= position));
            if (n is StatementSyntax or MemberDeclarationSyntax or LambdaExpressionSyntax { Body: BlockSyntax }) return null;
        }
        return null;
    }

    private static List<IMethodSymbol> Candidates(RequestContext c, ArgumentListSyntax list, out IMethodSymbol? chosen)
    {
        var call = list.Parent!;
        chosen = null;
        if (call is InvocationExpressionSyntax inv)
        {
            var group = c.Model.GetMemberGroup(inv.Expression).OfType<IMethodSymbol>().ToList();
            chosen = c.Model.GetSymbolInfo(inv).Symbol as IMethodSymbol;
            if (group.Count == 0 && chosen != null) group = [chosen];
            if (group.Count == 0 && c.Model.GetSymbolInfo(inv.Expression) is var s && (s.Symbol ?? s.CandidateSymbols.FirstOrDefault() ?? TypeNamed(c, inv.Expression)) is INamedTypeSymbol t && t.IsSumCase()) group = Constructors(t);
            if (group.Count == 0 && Symbols.Bare(c.Model.GetTypeInfo(inv.Expression).Type) is INamedTypeSymbol { TypeKind: TypeKind.Delegate, DelegateInvokeMethod: { } d }) group = [d];
            return group;
        }
        if (call is BaseObjectCreationExpressionSyntax o)
        {
            chosen = c.Model.GetSymbolInfo(o).Symbol as IMethodSymbol;
            return c.Model.GetTypeInfo(o).Type is INamedTypeSymbol t ? Constructors(t) : [];
        }
        if (call is ConstructorInitializerSyntax k) return c.Model.GetSymbolInfo(k).Symbol is IMethodSymbol m ? Constructors(m.ContainingType) : [];
        return [];
        static List<IMethodSymbol> Constructors(INamedTypeSymbol t) => [.. t.InstanceConstructors.Where(x => !(t.IsRecord && x.Parameters.Length == 1 && SymbolEqualityComparer.Default.Equals(x.Parameters[0].Type, t)))];
    }

    /// <summary>What a dotted name means as a type or namespace, for code that does not bind as a value yet.</summary>
    private static ISymbol? TypeNamed(RequestContext c, SyntaxNode name)
        => name is NameSyntax or MemberAccessExpressionSyntax ? c.Model.GetSpeculativeSymbolInfo(name.SpanStart, SyntaxFactory.ParseTypeName(name.ToString()), SpeculativeBindingOption.BindAsTypeOrNamespace).Symbol : null;

    private static IParameterSymbol? ExpectedParameter(RequestContext c, SyntaxToken before)
    {
        if (before.Text is not ("(" or ",") || CallAt(before, c.Position) is not var (list, index)) return null;
        var all = Candidates(c, list, out var chosen);
        return (chosen ?? all.FirstOrDefault(m => m.Parameters.Length > index))?.Parameters.ElementAtOrDefault(index);
    }

    /// <summary>For a parameter that borrows exclusively or takes ownership, offers the variables with the word the call needs.</summary>
    private static IEnumerable<Item> Arguments(RequestContext c, IParameterSymbol p, int at)
    {
        string? word = p.RefKind == RefKind.Ref ? "mut" : p.IsMoveParam() && !IsPlainValue(p.Type) ? "move" : null;
        foreach (var s in c.Model.LookupSymbols(at))
        {
            var type = s switch { ILocalSymbol l => l.Type, IParameterSymbol x => x.Type, _ => null };
            if (type is null || Offer(c, s, at) is not { } i || !SymbolEqualityComparer.Default.Equals(Symbols.Bare(type), Symbols.Bare(p.Type))) continue;
            yield return word is null ? i with { Rank = 1 } : i with { Label = $"{word} {s.Name}", Insert = $"{word} {s.Name}", Rank = 0 };
        }
    }

    private static bool IsPlainValue(ITypeSymbol t) => t.TypeKind == TypeKind.Enum || t.SpecialType is >= SpecialType.System_Boolean and <= SpecialType.System_Double || t.SpecialType is SpecialType.System_IntPtr or SpecialType.System_UIntPtr;

    private static JsonNode? SignatureHelp(RequestContext c)
    {
        if (CallAt(Structure.TokenBefore(c.Root, c.Position), c.Position) is not var (list, index)) return null;
        var all = Candidates(c, list, out var chosen);
        if (all.Count == 0) return null;
        int active = chosen is null ? -1 : all.FindIndex(m => SymbolEqualityComparer.Default.Equals(m.OriginalDefinition, chosen.OriginalDefinition));
        if (active < 0 || all[active].Parameters.Length <= index && list.Arguments.Count > 0) active = Math.Max(0, all.FindIndex(m => m.Parameters.Length > index || m.Parameters is [.., { IsParams: true }]));
        var signatures = all.Select(m =>
        {
            var label = Display.Signature(m, container: false);
            var ps = new JsonArray();
            int from = label.IndexOf('(') + 1;
            foreach (var p in m.Parameters)
            {
                var text = Display.Parameter(p);
                int i = label.IndexOf(text, from, StringComparison.Ordinal);
                if (i < 0) i = from;
                ps.Add((JsonNode)new JsonObject { ["label"] = new JsonArray(i, i + text.Length) });
                from = i + text.Length;
            }
            var o = new JsonObject { ["label"] = label, ["parameters"] = ps };
            if (Symbols.Documentation(m) is { Length: > 0 } d) o["documentation"] = Markdown("", d);
            return (JsonNode)o;
        }).ToJson();
        int count = all[active].Parameters.Length;
        return new JsonObject { ["signatures"] = signatures, ["activeSignature"] = active, ["activeParameter"] = count > 0 && all[active].Parameters[^1].IsParams ? Math.Min(index, count - 1) : index };
    }
}
