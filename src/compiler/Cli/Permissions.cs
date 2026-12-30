using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace BSharp;

/// <summary>Limits what a package reaches: host layers need a grant, native code is never allowed.</summary>
public static class Permissions
{
    /// <summary>Allowed null means the package is trusted with every service.</summary>
    public static List<Diag> Check(string package, CSharpCompilation compilation, HashSet<string>? allowed, bool nativeCode)
    {
        var diags = CheckDotnet(package, compilation.SyntaxTrees, allowed);
        if (allowed is null && nativeCode || diags.Count > 0) return diags;
        foreach (var tree in compilation.SyntaxTrees)
        {
            var model = compilation.GetSemanticModel(tree);
            var seen = new HashSet<(int, string)>();
            void Report(string id, SyntaxNode at, params object?[] args)
            {
                if (seen.Add((at.GetLocation().GetLineSpan().StartLinePosition.Line, string.Concat(args)))) diags.Add(Diag.Create(id, at.GetLocation(), args));
            }
            foreach (var n in tree.GetRoot().DescendantNodes())
            {
                if (!nativeCode)
                {
                    if (n is PointerTypeSyntax or FunctionPointerTypeSyntax or StackAllocArrayCreationExpressionSyntax or FixedStatementSyntax
                        || n is PrefixUnaryExpressionSyntax && n.Kind() is SyntaxKind.AddressOfExpression or SyntaxKind.PointerIndirectionExpression)
                    { Report("BS8502", n, package, n.ToString()); continue; }
                    if (n is MemberDeclarationSyntax m && m.Modifiers.FirstOrDefault(SyntaxKind.ExternKeyword) is { Text: "extern" }) Report("BS8502", n, package, "extern");
                }
                if (n is not (ExpressionSyntax or AttributeSyntax or ConstructorInitializerSyntax)) continue;
                foreach (var t in Types(model, n))
                {
                    if (!nativeCode && IsNative(t)) Report("BS8502", n, package, t.Name);
                    else if (allowed != null && IsHost(t))
                    {
                        var names = Services(t);
                        if (names.Find(s => !allowed.Contains(s)) is { } missing) Report("BS8501", n, package, t.Name, missing);
                    }
                }
            }
        }
        return diags;
    }

    /// <summary>
    /// .NET reaches everything on the machine, and restoring its libraries runs their build scripts.
    /// So this looks only at the text, before anything else does.
    /// </summary>
    public static List<Diag> CheckDotnet(string package, IEnumerable<SyntaxTree> trees, HashSet<string>? allowed)
    {
        if (allowed is null || allowed.Contains(DotnetService)) return [];
        var diags = new List<Diag>();
        foreach (var root in trees.Where(t => t.FilePath != "<usings>").Select(t => t.GetRoot()))
        {
            if (root.DescendantTrivia().FirstOrDefault(t => t.IsKind(SyntaxKind.IgnoredDirectiveTrivia)) is { RawKind: not 0 } directive)
                diags.Add(Diag.Create("BS8501", directive.GetLocation(), package, directive.ToString().Trim(), DotnetService));
            else if (root.DescendantTokens().FirstOrDefault(t => t.IsKind(SyntaxKind.IdentifierToken) && t.ValueText == "Dotnet") is { RawKind: not 0 } name)
                diags.Add(Diag.Create("BS8501", name.GetLocation(), package, "Dotnet", DotnetService));
        }
        return diags;
    }
    private const string DotnetService = "DotnetRuntime";

    private static IEnumerable<INamedTypeSymbol> Types(SemanticModel model, SyntaxNode n)
    {
        var s = model.GetSymbolInfo(n).Symbol;
        if ((s as INamedTypeSymbol ?? s?.ContainingType) is { } a) for (var t = a.OriginalDefinition; t != null; t = t.BaseType?.OriginalDefinition) yield return t;
        if (n is ExpressionSyntax && model.GetTypeInfo(n).Type is INamedTypeSymbol b) for (var t = b.OriginalDefinition; t != null; t = t.BaseType?.OriginalDefinition) yield return t;
    }

    private static bool IsNative(INamedTypeSymbol t) => t.Name is "Raw" or "Rt" or "NativeAttribute" && t.ContainingNamespace.ToDisplayString() == "System.Runtime.CompilerServices";
    private static bool IsHost(INamedTypeSymbol t) => t.GetAttributes().Any(a => a.AttributeClass is { Name: "HostAttribute" } c && c.ContainingNamespace.ToDisplayString() == "System.Runtime.CompilerServices");

    /// <summary>Names that a grant must list: the services the layer implements, or the class itself.</summary>
    public static List<string> Services(INamedTypeSymbol t)
    {
        var r = t.AllInterfaces.Where(i => i.DeclaringSyntaxReferences.Any(d => d.GetSyntax() is InterfaceDeclarationSyntax { Keyword.Text: "service" })).Select(i => i.Name).Distinct().ToList();
        return r.Count > 0 ? r : [t.Name];
    }
}
