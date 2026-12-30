using System.Collections.Immutable;
using BSharp.Dotnet;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace BSharp.Tools;

/// <summary>Keeps the last .NET bindings, which only change when a program names something else.</summary>
internal static class DotnetCache
{
    private const int Size = 8;
    private static readonly Lock s_lock = new(), s_binding = new();
    private static readonly List<(string Key, DotnetBindings? Net, List<Diag> Problems)> s_entries = [];

    public static bool Has(IReadOnlyList<SyntaxTree> trees) { var k = Key(trees); lock (s_lock) return s_entries.Any(e => e.Key == k); }

    public static (DotnetBindings? Net, IReadOnlyList<Diag> Problems) Bind(IReadOnlyList<SyntaxTree> trees)
    {
        if (!trees.Any(DotnetBinder.IsUsed)) return (null, []);
        var key = Key(trees);
        lock (s_binding)
        {
            lock (s_lock) if (s_entries.FindIndex(e => e.Key == key) is >= 0 and var i)
            {
                var e = s_entries[i];
                s_entries.RemoveAt(i);
                s_entries.Add(e);
                return (e.Net, Place(e.Problems, trees));
            }
            var problems = new List<Diag>();
            var net = DotnetBinder.Bind(trees, problems);
            lock (s_lock) { s_entries.Add((key, net, problems)); if (s_entries.Count > Size) s_entries.RemoveAt(0); }
            return (net, Place(problems, trees));
        }
    }

    /// <summary>Puts problems in the current text: at the first use of .NET when they have no place of their own.</summary>
    private static List<Diag> Place(List<Diag> problems, IReadOnlyList<SyntaxTree> trees) => [.. problems.Select(p =>
    {
        if (p.Location.IsInSource && trees.FirstOrDefault(t => t.FilePath == p.Location.SourceTree!.FilePath) is { } same)
            return p with { Location = Location.Create(same, Microsoft.CodeAnalysis.Text.TextSpan.FromBounds(Math.Min(p.Location.SourceSpan.Start, same.Length), Math.Min(p.Location.SourceSpan.End, same.Length))) };
        // The files of the program itself come last.
        var user = trees.Last(DotnetBinder.IsUsed);
        return p with { Location = user.GetRoot().DescendantTokens().First(t => t.IsKind(SyntaxKind.IdentifierToken) && t.Text.StartsWith("Dotnet", StringComparison.Ordinal)).GetLocation() };
    })];

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<SyntaxTree, HashSet<string>> s_parts = [];

    /// <summary>Everything the bindings depend on: directives, names, and how names are chained.</summary>
    private static string Key(IReadOnlyList<SyntaxTree> trees) => string.Join('\n', trees.SelectMany(t => s_parts.GetValue(t, Parts)).ToHashSet().Order(StringComparer.Ordinal));

    private static HashSet<string> Parts(SyntaxTree tree)
    {
        var parts = new HashSet<string>();
        var root = tree.GetRoot();
        foreach (var t in root.DescendantTokens(descendIntoTrivia: false)) if (!t.IsKind(SyntaxKind.StringLiteralToken) && t.ValueText.Length > 0 && (char.IsLetter(t.ValueText[0]) || t.ValueText[0] == '_')) parts.Add(t.ValueText);
        foreach (var n in root.DescendantNodes())
            if (n is UsingDirectiveSyntax || n is QualifiedNameSyntax or MemberAccessExpressionSyntax && n.Parent is not (QualifiedNameSyntax or MemberAccessExpressionSyntax)) parts.Add(n.ToString());
        foreach (var x in root.DescendantTrivia().Where(x => x.IsKind(SyntaxKind.IgnoredDirectiveTrivia))) parts.Add(tree.FilePath + x);
        return parts;
    }
}

// .NET libraries in completion. A program only binds the members it names, so what could be named comes from .NET itself.
public sealed partial class LanguageServer
{
    private static readonly SymbolDisplayFormat s_net = SymbolDisplayFormat.CSharpShortErrorMessageFormat.WithParameterOptions(SymbolDisplayParameterOptions.IncludeType | SymbolDisplayParameterOptions.IncludeName | SymbolDisplayParameterOptions.IncludeDefaultValue | SymbolDisplayParameterOptions.IncludeParamsRefOut)
        .WithMemberOptions(SymbolDisplayMemberOptions.IncludeParameters | SymbolDisplayMemberOptions.IncludeType | SymbolDisplayMemberOptions.IncludeContainingType);

    /// <summary>The .NET namespace or type an expression names, as in `Dotnet.System.IO.File`, with aliases resolved.</summary>
    private static INamespaceOrTypeSymbol? DotnetNamed(RequestContext c, DotnetBindings net, SyntaxNode name)
    {
        var words = new List<string>();
        for (var n = name; ;)
        {
            var (left, right) = n switch { QualifiedNameSyntax q => ((SyntaxNode?)q.Left, q.Right), MemberAccessExpressionSyntax m => (m.Expression, m.Name), SimpleNameSyntax s => (null, s), _ => (null, null!) };
            if (right is null) return null;
            words.Insert(0, right.Identifier.ValueText);
            if (left is null) break;
            n = left;
        }
        var usings = c.Root.DescendantNodes(x => x is CompilationUnitSyntax or BaseNamespaceDeclarationSyntax).OfType<UsingDirectiveSyntax>().ToList();
        if (usings.FirstOrDefault(u => u.Alias?.Name.Identifier.ValueText == words[0]) is { } alias) words = [.. alias.NamespaceOrType.ToString().Split('.', StringSplitOptions.TrimEntries), .. words.Skip(1)];
        if (words[0] != "Dotnet") return null;
        INamespaceOrTypeSymbol at = net.Net.GlobalNamespace;
        foreach (var w in words.Skip(1))
        {
            INamespaceOrTypeSymbol? next = at is INamespaceSymbol ns ? ns.GetNamespaceMembers().FirstOrDefault(x => x.Name == w) : null;
            next ??= at.GetTypeMembers(w).FirstOrDefault(IsVisible);
            if (next is null) return null;
            at = next;
        }
        return at;
    }

    private static bool IsVisible(ISymbol s) => s.DeclaredAccessibility == Accessibility.Public && s.CanBeReferencedByName;

    /// <summary>The .NET type behind one of its B# classes.</summary>
    private static INamedTypeSymbol? DotnetType(DotnetBindings net, ITypeSymbol? t)
    {
        if (t is not INamedTypeSymbol n) return null;
        if (n.ContainingType is { } outer) return DotnetType(net, outer)?.GetTypeMembers(n.Name, n.Arity).FirstOrDefault();
        var ns = n.ContainingNamespace?.ToDisplayString() ?? "";
        return ns.StartsWith("Dotnet.") ? net.Net.GetTypesByMetadataName(ns["Dotnet.".Length..] + "." + n.MetadataName).FirstOrDefault(IsVisible) : null;
    }

    private static IEnumerable<Item> DotnetIn(INamespaceSymbol ns)
    {
        foreach (var n in ns.GetNamespaceMembers()) if (HasTypes(n)) yield return new Item(n.Name, 9, Rank: 4);
        foreach (var t in ns.GetTypeMembers().Where(IsVisible)) yield return DotnetItem(t);
    }
    private static bool HasTypes(INamespaceSymbol n) => n.GetTypeMembers().Any(IsVisible) || n.GetNamespaceMembers().Any(HasTypes);

    private static Item DotnetItem(INamedTypeSymbol t) => new(t.Name, t.TypeKind switch { TypeKind.Interface => 8, TypeKind.Enum => 13, TypeKind.Struct => 22, _ => 7 }, Insert: t.Arity > 0 ? t.Name + "<$0>" : null, Rank: 5, Detail: "Dotnet." + t.ToDisplayString());

    /// <summary>Types a file can name without qualification because of `using Dotnet.…`.</summary>
    private static IEnumerable<Item> DotnetOpened(RequestContext c, DotnetBindings net)
    {
        foreach (var u in c.Root.DescendantNodes(x => x is CompilationUnitSyntax or BaseNamespaceDeclarationSyntax).OfType<UsingDirectiveSyntax>())
            if (u.Alias is null && DotnetNamed(c, net, u.NamespaceOrType) is INamespaceSymbol ns)
                foreach (var t in ns.GetTypeMembers().Where(t => IsVisible(t) && t.TypeKind != TypeKind.Delegate)) yield return DotnetItem(t) with { Rank = 6 };
    }

    /// <summary>Members as B# writes them: constructors are `New`, properties are functions, and every call may fail.</summary>
    private static IEnumerable<Item> DotnetMembers(RequestContext c, DotnetBindings net, INamedTypeSymbol type, bool isStatic)
    {
        var seen = new HashSet<string>();
        Item Call(string name, bool arguments, ISymbol s, int kind = 2) => new(name, kind, Insert: arguments ? name + "($0)?" : name + "()?", Rank: 3, Detail: s.ToDisplayString(s_net));
        if (type.TypeKind == TypeKind.Enum)
        {
            if (isStatic) foreach (var f in type.GetMembers().OfType<IFieldSymbol>().Where(f => f.HasConstantValue)) yield return new Item(f.Name, 20, Rank: 3);
            yield break;
        }
        if (isStatic && !type.IsStatic && !type.IsAbstract && type.InstanceConstructors.Where(x => x.DeclaredAccessibility == Accessibility.Public).ToList() is { Count: > 0 } made) yield return Call("New", made.Any(m => m.Parameters.Length > 0), made[0], 4) with { Rank = 2 };
        IEnumerable<INamedTypeSymbol> chain = type.TypeKind == TypeKind.Interface ? type.AllInterfaces.Prepend(type) : Lineage(type);
        foreach (var t in chain)
            foreach (var m in t.GetMembers())
            {
                if (m.DeclaredAccessibility != Accessibility.Public || m is not INamedTypeSymbol && m.IsStatic != isStatic) continue;
                switch (m)
                {
                    case INamedTypeSymbol n: if (isStatic && t.Equals(type, SymbolEqualityComparer.Default)) yield return DotnetItem(n); break;
                    case IMethodSymbol { MethodKind: MethodKind.Ordinary } f when t.SpecialType != SpecialType.System_Object:
                        if (seen.Add(f.Name)) yield return Call(f.Name, t.GetMembers(f.Name).OfType<IMethodSymbol>().Any(x => x.Parameters.Length > 0), f);
                        break;
                    case IPropertySymbol p:
                        var name = p.IsIndexer ? "Item" : p.Name;
                        if (p.GetMethod?.DeclaredAccessibility == Accessibility.Public && seen.Add(name)) yield return Call(name, p.IsIndexer, p, 10);
                        if (p.SetMethod is { DeclaredAccessibility: Accessibility.Public, IsInitOnly: false } && seen.Add("Set" + name)) yield return Call("Set" + name, true, p, 10);
                        break;
                    case IFieldSymbol f:
                        if (seen.Add(f.Name)) yield return Call(f.Name, false, f, 5);
                        if (!f.IsReadOnly && !f.IsConst && seen.Add("Set" + f.Name)) yield return Call("Set" + f.Name, true, f, 5);
                        break;
                    case IEventSymbol e: if (seen.Add("Add" + e.Name)) yield return Call("Add" + e.Name, true, e, 23); break;
                }
            }
        if (isStatic) yield break;
        foreach (var u in c.Root.DescendantNodes(x => x is CompilationUnitSyntax or BaseNamespaceDeclarationSyntax).OfType<UsingDirectiveSyntax>())
            if (u.Alias is null && DotnetNamed(c, net, u.NamespaceOrType) is INamespaceSymbol ns)
                foreach (var m in ns.GetTypeMembers().Where(t => t.MightContainExtensionMethods && IsVisible(t)).SelectMany(t => t.GetMembers().OfType<IMethodSymbol>()).Where(m => m.IsExtensionMethod && IsVisible(m)))
                    if (!seen.Contains(m.Name) && m.ReduceExtensionMethod(type) is { } r && seen.Add(m.Name)) yield return Call(m.Name, true, r) with { Rank = 4 };
    }

    private static IEnumerable<INamedTypeSymbol> Lineage(INamedTypeSymbol t) { for (INamedTypeSymbol? x = t; x != null; x = x.BaseType) yield return x; }

    /// <summary>What the B# class of every .NET object adds.</summary>
    private static bool IsDotnetHelper(ISymbol s) => s.Name is "Share" or "To" or "Is" or "Dispose" or "ToString" or "Equals";
}
