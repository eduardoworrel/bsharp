using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace BSharp.Tools;

/// <summary>Where a symbol is declared. Equal across compilations, and shared by the symbols one declaration produces (a record's parameter and its property, an enum case and its constructor).</summary>
public readonly record struct SymbolKey(string Path, TextSpan Span)
{
    public static SymbolKey? Of(ISymbol? s)
    {
        if (s is null) return null;
        s = Definition(s);
        if (s.DeclaringSyntaxReferences.FirstOrDefault() is not { } r) return s.Locations.FirstOrDefault(l => l.IsInSource) is { } l ? new(l.SourceTree!.FilePath, l.SourceSpan) : null;
        return new(r.SyntaxTree.FilePath, Structure.NameSpan(r.GetSyntax()));
    }

    /// <summary>The declaration behind reduced extensions, constructed generics, accessors and implicit constructors.</summary>
    public static ISymbol Definition(ISymbol s)
    {
        if (s is IMethodSymbol { ReducedFrom: { } red }) s = red;
        s = s.OriginalDefinition;
        if (s is IMethodSymbol { AssociatedSymbol: { } a }) s = a;
        if (s is IFieldSymbol { AssociatedSymbol: { } p }) s = p;
        if (s is IFieldSymbol { CorrespondingTupleField: { } t }) s = t;
        if (s is IMethodSymbol { MethodKind: MethodKind.Constructor, IsImplicitlyDeclared: true } c) s = c.ContainingType;
        if (s is IMethodSymbol { PartialImplementationPart: { } impl }) s = impl;
        return s;
    }
}

/// <summary>Questions about the symbols of a program.</summary>
internal static class Symbols
{
    /// <summary>The symbol a written token refers to or declares.</summary>
    public static ISymbol? At(CodeProgram program, SyntaxToken token)
    {
        if (token.Span.IsEmpty || token.Parent is not { } node) return null;
        var model = program.Model(token.SyntaxTree!);
        switch (token.Text)
        {
            case "?" when token.ValueText != "Propagate": return null;
            case "this" when node is ThisExpressionSyntax: return model.GetTypeInfo(node).Type;
            case "this" or "base" when node is ConstructorInitializerSyntax: return model.GetSymbolInfo(node).Symbol;
            case "var" when node is IdentifierNameSyntax { Parent: VariableDeclarationSyntax or DeclarationExpressionSyntax or ForEachStatementSyntax } or VarPatternSyntax:
                return node is VarPatternSyntax ? null : model.GetTypeInfo(node).Type;
            case "new" when node is ImplicitObjectCreationExpressionSyntax: return model.GetSymbolInfo(node).Symbol;
        }
        if (token.IsKind(SyntaxKind.OperatorKeyword) || Declares(node, token))
        {
            if (Declared(model, node) is { } d) return d;
        }
        if (!token.IsKind(SyntaxKind.IdentifierToken) && node is not PredefinedTypeSyntax)
        {
            if (node is BinaryExpressionSyntax b && b.OperatorToken == token || node is PrefixUnaryExpressionSyntax p && p.OperatorToken == token)
                return model.GetSymbolInfo(node).Symbol is IMethodSymbol { MethodKind: MethodKind.UserDefinedOperator } op ? op : null;
            return null;
        }
        // A generated name (`fork`, `mut` parameters) is not a use of a symbol the author wrote.
        if (token.IsKind(SyntaxKind.IdentifierToken) && token.Text.TrimStart('@') != token.ValueText && token.Text != "?") return null;
        for (var n = node; n != null; n = n.Parent)
        {
            if (n is StatementSyntax or MemberDeclarationSyntax) break;
            if (n is not (ExpressionSyntax or AttributeSyntax or ConstructorInitializerSyntax or SubpatternSyntax or NameColonSyntax or TypeConstraintSyntax or CrefSyntax)) continue;
            if (n is TypeConstraintSyntax) continue;
            // `Foo` in `new Foo(...)` is the constructor for navigation; the type if there is no symbol for it.
            if (n is NameSyntax && n.Parent is ObjectCreationExpressionSyntax o && o.Type == n && model.GetSymbolInfo(o).Symbol is { IsImplicitlyDeclared: false } ctor) return ctor;
            var info = model.GetSymbolInfo(n);
            var s = info.Symbol ?? info.CandidateSymbols.FirstOrDefault();
            if (s is null && n is IdentifierNameSyntax { Parent: AttributeSyntax at }) s = model.GetSymbolInfo(at).Symbol?.ContainingType;
            if (s is null && model.GetTypeInfo(n).Type is INamedTypeSymbol { TypeKind: not TypeKind.Error } t && t.Name == token.ValueText) s = t;
            if (s != null) return s;
            if (n.Parent is ExpressionSyntax parent && parent.Span.Start == n.Span.Start && n is SimpleNameSyntax && parent is not InvocationExpressionSyntax) break;
        }
        return null;
    }

    private static bool Declares(SyntaxNode node, SyntaxToken token) => Structure.NameSpan(node) == token.Span && node is MemberDeclarationSyntax or VariableDeclaratorSyntax or ParameterSyntax or TypeParameterSyntax
        or LocalFunctionStatementSyntax or SingleVariableDesignationSyntax or ForEachStatementSyntax or CatchDeclarationSyntax or LabeledStatementSyntax or UsingDirectiveSyntax;

    public static ISymbol? Declared(SemanticModel model, SyntaxNode node) => node switch
    {
        FieldDeclarationSyntax f => model.GetDeclaredSymbol(f.Declaration.Variables[0]),
        BaseFieldDeclarationSyntax => null,
        IncompleteMemberSyntax or GlobalStatementSyntax => null,
        _ => model.GetDeclaredSymbol(node),
    };

    /// <summary>Whether the token names the case, property or captured parameter in a pattern or call.</summary>
    public static bool IsDeclaration(SyntaxToken token) => token.Parent is { } n && Declares(n, token);

    /// <summary>
    /// Type of a variable without a written type. Roslyn infers `T?` for every `var`, because it could later hold null;
    /// here `?` appears only when the initial value may be null.
    /// </summary>
    public static ITypeSymbol Inferred(SemanticModel model, SyntaxNode declaration, ITypeSymbol type)
    {
        if (type.IsValueType || type.NullableAnnotation != Microsoft.CodeAnalysis.NullableAnnotation.Annotated) return type;
        if (declaration is VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax { Type: IdentifierNameSyntax { Identifier.Text: "var" } }, Initializer.Value: var value })
            return model.GetTypeInfo(value).Nullability.FlowState == Microsoft.CodeAnalysis.NullableFlowState.MaybeNull ? type : type.WithNullableAnnotation(Microsoft.CodeAnalysis.NullableAnnotation.NotAnnotated);
        return declaration is VariableDeclaratorSyntax or ParameterSyntax ? type : type.WithNullableAnnotation(Microsoft.CodeAnalysis.NullableAnnotation.NotAnnotated);
    }

    public static INamedTypeSymbol? Unwrap(ITypeSymbol? t) => t is INamedTypeSymbol n && n.IsSystem("View", 1) ? n.TypeArguments[0] as INamedTypeSymbol : t as INamedTypeSymbol;
    public static ITypeSymbol? Bare(ITypeSymbol? t) => t is INamedTypeSymbol n && n.IsSystem("View", 1) ? n.TypeArguments[0] : t;

    /// <summary>The cases of an enum with payload, in order.</summary>
    public static IEnumerable<INamedTypeSymbol> Cases(ITypeSymbol? sum) => Bare(sum) is INamedTypeSymbol { IsUnion: true } n ? n.GetTypeMembers().Where(t => t.IsSumCase()) : [];

    /// <summary>The symbol together with everything that must keep the same name: base members, overrides and interface implementations.</summary>
    public static HashSet<SymbolKey> Family(CodeProgram program, ISymbol symbol)
    {
        symbol = SymbolKey.Definition(symbol);
        var keys = new HashSet<SymbolKey>();
        if (symbol is IMethodSymbol { MethodKind: MethodKind.Constructor }) symbol = symbol.ContainingType;
        if (SymbolKey.Of(symbol) is { } own) keys.Add(own);
        // A primary constructor's parameter and the property it creates are the same name.
        if (symbol is not (IMethodSymbol or IPropertySymbol or IEventSymbol) || symbol.ContainingType is not { } declaring || symbol.IsStatic) return keys;
        var related = AllTypes(program).Where(t => t.TypeKind is not (TypeKind.Enum or TypeKind.Delegate)).ToList();
        var edges = new List<(SymbolKey, SymbolKey)>();
        foreach (var t in related)
        {
            foreach (var m in t.GetMembers(symbol.Name))
                if (Overridden(m) is { } b && SymbolKey.Of(m) is { } x && SymbolKey.Of(b) is { } y) edges.Add((x, y));
            if (t.TypeKind == TypeKind.Interface) continue;
            foreach (var i in t.AllInterfaces)
                foreach (var m in i.GetMembers(symbol.Name))
                    if (t.FindImplementationForInterfaceMember(m) is { } impl && SymbolKey.Of(impl) is { } x && SymbolKey.Of(m) is { } y) edges.Add((x, y));
        }
        for (bool grown = true; grown;)
        {
            grown = false;
            foreach (var (a, b) in edges)
                if (keys.Contains(a) != keys.Contains(b)) { keys.Add(a); keys.Add(b); grown = true; }
        }
        return keys;
    }

    private static ISymbol? Overridden(ISymbol m) => m switch { IMethodSymbol x => x.OverriddenMethod, IPropertySymbol p => p.OverriddenProperty, _ => null };

    public static IEnumerable<INamedTypeSymbol> AllTypes(CodeProgram program)
    {
        static IEnumerable<INamedTypeSymbol> Walk(INamespaceOrTypeSymbol s)
        {
            foreach (var m in s.GetMembers())
            {
                if (m is INamespaceSymbol n) foreach (var t in Walk(n)) yield return t;
                else if (m is INamedTypeSymbol t) { yield return t; foreach (var x in Walk(t)) yield return x; }
            }
        }
        var own = ((Compilation)program.Compilation).Assembly.GlobalNamespace;
        var types = Walk(own);
        foreach (var r in program.References) types = types.Concat(Walk(((Compilation)r).Assembly.GlobalNamespace));
        if (!program.IsLibrary) types = types.Concat(Walk(((Compilation)Frontend.Core).Assembly.GlobalNamespace));
        return types;
    }

    /// <summary>Every written use of the keys, declarations included.</summary>
    public static IEnumerable<SyntaxToken> References(CodeProgram program, HashSet<SymbolKey> keys, string name, IEnumerable<SyntaxTree> trees)
    {
        foreach (var tree in trees)
        {
            var text = tree.GetText().ToString();
            if (!text.Contains(name, StringComparison.Ordinal)) continue;
            foreach (var t in Structure.WrittenTokens(tree.GetRoot()))
            {
                if (!t.IsKind(SyntaxKind.IdentifierToken) || t.ValueText != name || t.Text.TrimStart('@') != name) continue;
                var s = At(program, t);
                if (s is null) continue;
                if (s is IMethodSymbol { MethodKind: MethodKind.Constructor } c && c.ContainingType.Name == name) s = c.ContainingType;
                if (SymbolKey.Of(s) is { } k && keys.Contains(k)) yield return t;
            }
        }
    }

    /// <summary>Location of a symbol's declared name.</summary>
    public static IEnumerable<Location> Declarations(ISymbol s)
    {
        s = SymbolKey.Definition(s);
        foreach (var r in s.DeclaringSyntaxReferences)
            if (!r.Span.IsEmpty) yield return Location.Create(r.SyntaxTree, Structure.NameSpan(r.GetSyntax()));
    }

    public static string Documentation(ISymbol s) => SymbolKey.Definition(s).DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() is { } n ? Structure.Documentation(n) : "";
}
