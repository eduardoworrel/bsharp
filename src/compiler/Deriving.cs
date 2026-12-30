using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace BSharp;

/// <summary>One part of a type seen from outside: a property, a public field or a constructor parameter.</summary>
public sealed record Member(string Name, string Field, Ty Type, ISymbol Symbol, bool Nullable, bool Skip, int Parameter, bool HasDefault, object? Default, bool Initialized)
{
    /// <summary>The value may be absent when the type is read.</summary>
    public bool Optional => Nullable || HasDefault || Initialized || Type.Def is { } d && (d.IsSystem("Nullable", 1) || d.IsSystem("Option", 1));
}

/// <summary>Members of a type and the constructor that puts them together again.</summary>
public sealed record Layout(ImmutableArray<Member> Members, IMethodSymbol? Constructor, string? Problem);

/// <summary>What `@derive(...)` accepts.</summary>
public static class Deriving
{
    private static readonly HashSet<string> s_structural = ["Eq", "Ord", "Hash", "Show", "Clone"];

    public static INamedTypeSymbol? Required(ITypeParameterSymbol p) => p.GetAttributes().FirstOrDefault(a => a.AttributeClass?.Name == "DerivesAttribute")?.ConstructorArguments[0].Value as INamedTypeSymbol;

    private static bool IsStructural(INamedTypeSymbol trait) => s_structural.Contains(trait.Name) && trait.ContainingAssembly.Name == "bsharp.core";

    public static void Check(INamedTypeSymbol type, List<Diag> diags)
    {
        foreach (var a in type.GetAttributes())
        {
            if (a.AttributeClass?.Name != "deriveAttribute" || a.ConstructorArguments is not [{ Kind: TypedConstantKind.Array } args]) continue;
            var at = a.ApplicationSyntaxReference?.GetSyntax().GetLocation() ?? Location.None;
            foreach (var v in args.Values)
            {
                if (v.Value is not INamedTypeSymbol trait) continue;
                if (!IsStructural(trait) && !trait.HasAttribute("ShapeTraitAttribute")) { diags.Add(Diag.Create("BS7003", at, trait.Name)); continue; }
                var ty = Ty.Of(type);
                IEnumerable<Ty> parts = ty.Kind == TyKind.Sum ? ty.Cases : [ty];
                foreach (var part in parts)
                {
                    if (!IsStructural(trait) && Of(part).Problem is { } p) diags.Add(Diag.Create("BS7001", at, trait.Name, type.Name, p));
                    foreach (var m in Of(part).Members)
                        if (!(m.Skip && !IsStructural(trait)) && WhyNot(m.Type, trait, open: true) is { } why)
                            diags.Add(Diag.Create("BS7001", m.Symbol.Locations.FirstOrDefault() ?? at, trait.Name, type.Name, $"`{m.Name}`: {why}"));
                }
            }
        }
    }

    /// <summary>Null when the trait works for the type. Inside a declaration type parameters are open: each use checks them.</summary>
    public static string? WhyNot(Ty t, INamedTypeSymbol trait, bool open = false)
    {
        bool structural = IsStructural(trait);
        string? All(IEnumerable<Ty> ts) => ts.Select(x => WhyNot(x, trait, open)).FirstOrDefault(x => x != null);
        switch (t.Kind)
        {
            case TyKind.Bool or TyKind.Char or TyKind.Int or TyKind.Float or TyKind.String or TyKind.Enum or TyKind.Error: return null;
            case TyKind.Param: return open || Required(t.Param!) is { } r && SymbolEqualityComparer.Default.Equals(r, trait) ? null : structural ? null : $"the type parameter `{t}` needs `[Derives(typeof({trait.Name}))]`";
            case TyKind.Array: return WhyNot(t.Elem!, trait, open);
            case TyKind.View: return trait.Name is "Clone" || structural ? WhyNot(t.Elem!, trait, open) : $"`{t}` borrows, and a value that is read has to own its parts";
            case TyKind.Delegate: return trait.Name == "Show" ? null : $"`{t}` is a function";
            case TyKind.Struct or TyKind.Class or TyKind.Sum or TyKind.Case or TyKind.Interface: break;
            default: return $"`{t}` has no known contents";
        }
        if (trait.Name == "Show" && structural || t.Def!.IsSystem("Nullable", 1) || t.Def.IsSystem("Option", 1) || t.Def.Name == "ValueTuple" || t.Def.IsRefinement())
            return All(t.Def!.IsRefinement() ? [t.OwnFields[0].Type] : t.Args);
        if (t.Derives(trait.Name)) return All(t.Args);
        if (structural)
        {
            if (trait.Name is "Eq" or "Hash" or "Clone" && (t.Kind is TyKind.Sum or TyKind.Case or TyKind.Struct || t.Def.IsRecord)) return All(t.Args);
            if (trait.Name == "Hash" && t.Derives("Eq")) return null;
            var provides = trait.Name switch { "Eq" => "IEquatable", "Ord" => "IComparable", "Hash" => "IHashable", _ => "ICloneable" };
            if (t.Def.AllInterfaces.Any(i => i.Name == provides)) return All(t.Args);
        }
        else if (t.Def.AllInterfaces.Any(i => i.Name == "IShaped")) return All(t.Args);
        return $"`{t}` does not derive `{trait.Name}`";
    }

    /// <summary>Last check, on concrete types, for library code that skipped `[Derives]`.</summary>
    public static string? WhyNotShape(Ty t) => t.Kind is TyKind.Struct or TyKind.Class or TyKind.Case
        ? t.Kind == TyKind.Case || t.Def!.GetAttributes().Any(a => a.AttributeClass?.Name == "deriveAttribute") ? Of(t).Problem is { } p ? $"`{t}`: {p}" : null : $"`{t}` derives no trait that gives it a shape"
        : $"`{t}` has no shape";

    private static readonly Dictionary<Ty, Layout> s_layouts = [];

    public static Layout Of(Ty t)
    {
        lock (s_layouts) return s_layouts.TryGetValue(t, out var l) ? l : s_layouts[t] = Compute(t);
    }

    private static Layout Compute(Ty t)
    {
        var fields = new List<(string Field, Ty Type, IFieldSymbol? Symbol, Ty Owner)>();
        for (var c = t; c != null; c = c.BaseClass) fields.InsertRange(0, c.OwnFields.Select(f => (f.Name, f.Type, f.Symbol, c)));
        var named = fields.Select(f =>
        {
            ISymbol s = f.Symbol is { } x ? x.AssociatedSymbol ?? x : Ty.CapturedPrimaryParameters(f.Owner.Def!).First(p => Ty.CaptureName(p) == f.Field);
            return (f.Field, f.Type, Symbol: s, f.Symbol);
        }).ToList();

        IMethodSymbol? ctor = null;
        string? problem = null;
        bool Matches(IMethodSymbol c) => c.Parameters.All(p => named.Any(n => Same(n.Symbol.Name, p.Name)));
        if (t.Kind is TyKind.Class or TyKind.Struct && t.Def!.Name != "ValueTuple")
        {
            var all = t.Def!.InstanceConstructors.Where(c => !(t.Def.IsRecord && c.Parameters.Length == 1 && SymbolEqualityComparer.Default.Equals(c.Parameters[0].Type, t.Def))).ToList();
            ctor = all.FirstOrDefault(c => c.Parameters.Length > 0 && SymbolFacts.Syntax(c) is TypeDeclarationSyntax && Matches(c))
                ?? all.FirstOrDefault(c => c.Parameters.IsEmpty && !(t.Kind == TyKind.Struct && all.Any(x => !x.IsImplicitlyDeclared)) ) ?? all.Where(Matches).MaxBy(c => c.Parameters.Length);
            if (ctor is null) problem = "no constructor takes only values that its members hold";
            else if (t.Def.IsAbstract) problem = "the class is abstract";
            else if (!Signature.Needs(ctor).IsEmpty) problem = "its constructor needs services";
        }
        else if (t.Kind == TyKind.Case) ctor = t.Def!.InstanceConstructors.FirstOrDefault(c => SymbolFacts.Syntax(c) is TypeDeclarationSyntax);

        var members = named.Select(n =>
        {
            var p = ctor?.Parameters.FirstOrDefault(p => Same(n.Symbol.Name, p.Name));
            var type = n.Symbol switch { IPropertySymbol x => x.Type, IFieldSymbol x => x.Type, _ => ((IParameterSymbol)n.Symbol).Type };
            bool nullable = type is { IsReferenceType: true, NullableAnnotation: NullableAnnotation.Annotated };
            bool initialized = p is null && SymbolFacts.Syntax(n.Symbol) switch
            {
                PropertyDeclarationSyntax d => d.Initializer != null,
                VariableDeclaratorSyntax d => d.Initializer != null,
                _ => false,
            };
            bool skip = n.Symbol.HasAttribute("SkipAttribute") || p?.HasAttribute("SkipAttribute") == true;
            var m = new Member(n.Symbol.Name, n.Field, n.Type, n.Symbol, nullable, skip, p?.Ordinal ?? -1, p?.HasExplicitDefaultValue == true, p?.HasExplicitDefaultValue == true ? p.ExplicitDefaultValue : null, initialized);
            if (skip && !m.Optional) problem ??= $"`{m.Name}` is skipped but has no default value";
            return m;
        }).ToImmutableArray();
        return new(members, ctor, problem);
    }

    private static bool Same(string member, string parameter) => member == parameter || member.TrimStart('_') is { Length: > 0 } m && char.ToLowerInvariant(m[0]) == char.ToLowerInvariant(parameter[0]) && m[1..] == parameter[1..];

    /// <summary>Attributes of a member, wherever they were written: the property or the parameter that declares it.</summary>
    public static IEnumerable<AttributeData> Attributes(Ty owner, Member m)
    {
        var own = m.Symbol.GetAttributes();
        var ctor = Of(owner).Constructor;
        return m.Parameter >= 0 && m.Symbol is not IParameterSymbol ? own.Concat(ctor!.Parameters[m.Parameter].GetAttributes()) : own;
    }

    /// <summary>The `///` text above a declaration.</summary>
    public static string Doc(ISymbol s)
    {
        var node = SymbolFacts.Syntax(s) is { } n ? n is VariableDeclaratorSyntax ? n.FirstAncestorOrSelf<FieldDeclarationSyntax>() : n : null;
        if (node is null) return "";
        var lines = new List<string>();
        var lists = node switch { MemberDeclarationSyntax m => m.AttributeLists, ParameterSyntax p => p.AttributeLists, _ => default };
        // The text may come before or after the attributes.
        foreach (var x in lists.Select(l => l.GetLastToken().GetNextToken()).Prepend(node.GetFirstToken()).Distinct().SelectMany(t => t.LeadingTrivia))
            if (x.ToString() is var text && text.StartsWith("///")) lines.Add(text[3..].Trim());
        return string.Join(" ", lines);
    }
}
