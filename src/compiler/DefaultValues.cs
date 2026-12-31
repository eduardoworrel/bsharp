using System.Numerics;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

namespace BSharp;

/// <summary>
/// A type whose zero breaks a refinement (`type Port = int where value > 0`) has no default value. Nothing may start with one:
/// not `default`, not the items of `new Port[8]`, not a member that no constructor sets.
/// </summary>
internal static class DefaultValues
{
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Ty, Ty?> s_broken = new();

    /// <summary>The refinement that the default of this type would break; null when the default is fine or the type is a parameter.</summary>
    public static Ty? Broken(Ty t) => t.Kind is TyKind.Struct or TyKind.Sum or TyKind.Case ? s_broken.GetOrAdd(t, Find) : null;

    private static Ty? Find(Ty t)
    {
        if (t.Kind == TyKind.Sum) return t.IsRecursiveSum || t.Cases.IsEmpty ? null : Broken(t.Cases[0]);
        if (t.Def is { } d && (d.IsSystem("Nullable", 1) || d.IsSystem("Option", 1))) return null;
        if (!t.Def.IsRefinement()) return t.OwnFields.Select(f => Broken(f.Type)).FirstOrDefault(b => b != null);
        var inner = t.OwnFields[0].Type;
        if (Broken(inner) is { } deeper) return deeper;
        object? zero = inner.Kind switch { TyKind.Int => 0, TyKind.Float => 0.0, TyKind.Bool => false, TyKind.Char => '\0', _ => null };
        var check = t.Def!.GetMembers("Check").OfType<IMethodSymbol>().FirstOrDefault();
        return zero is null || check is null || ConstantPredicate.Holds(check, zero) != true ? t : null;
    }

    /// <summary>
    /// The object that a value of this type would lack if it started as zeros; null when it lacks none, or when it may lack one, as in `C?`.
    /// Text and arrays are fine: without a value they are empty.
    /// </summary>
    public static ITypeSymbol? Absent(ITypeSymbol t, int depth = 0)
    {
        if (t.TypeKind is TypeKind.Class or TypeKind.Interface or TypeKind.Delegate)
            return t.NullableAnnotation == NullableAnnotation.Annotated || t.SpecialType == SpecialType.System_String ? null : t;
        if (t is not INamedTypeSymbol { TypeKind: TypeKind.Struct } s || depth > 8 || s.IsSystem("Nullable", 1) || s.IsSystem("Option", 1) || s.IsSystem("Result", 2) || s.IsSystem("View", 1)) return null;
        return s.GetMembers().OfType<IFieldSymbol>().Where(f => !f.IsStatic).Select(f => Absent(f.Type, depth + 1)).FirstOrDefault(a => a != null);
    }
}

public sealed partial class Lowering
{
    private void StartsAsDefault(ITypeSymbol t, IOperation at, string what)
    {
        if (DefaultValues.Absent(t) is { } absent) Report("BS4005", at, what, absent.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat));
        else StartsAsDefault(Ty.Of(t), at, what);
    }

    /// <summary>`null!` and `default!` where an object is expected.</summary>
    private void NotThere(IOperation op, ITypeSymbol? type)
    {
        if (type is not { SpecialType: not SpecialType.System_String, TypeKind: TypeKind.Class or TypeKind.Interface or TypeKind.Delegate }) return;
        for (var s = op.Syntax is LiteralExpressionSyntax or DefaultExpressionSyntax ? op.Syntax.Parent : op.Syntax; s is ParenthesizedExpressionSyntax or PostfixUnaryExpressionSyntax; s = s.Parent)
            if (s.RawKind == (int)Microsoft.CodeAnalysis.CSharp.SyntaxKind.SuppressNullableWarningExpression) 
            {
                var d = Diag.Create("BS4005", Loc(op), "this", type.WithNullableAnnotation(NullableAnnotation.None).ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat));
                // The usual reason in C# is a function that calls itself.
                _diags.Add(type.TypeKind == TypeKind.Delegate ? d with { Hint = "give it where it is made; a function that calls itself is a local function: `int F(int n) => n < 2 ? n : F(n - 1) + F(n - 2);`" } : d);
                return;
            }
    }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<ISymbol, HashSet<ISymbol>> s_empties = new();

    /// <summary>A call to a generic method, or the making of a generic object, whose code starts something with the default of a type parameter that is an object here.</summary>
    private void LeavesEmpty(IMethodSymbol m, IOperation at)
    {
        ISymbol code = m.MethodKind == MethodKind.Constructor ? m.ContainingType : m;
        foreach (var (p, given) in Given(m))
            if (DefaultValues.Absent(given) is { } absent && Empties(code.OriginalDefinition).Contains(p))
            {
                Report("BS4005", at, $"what `{code.Name}` leaves empty", absent.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat));
                return;
            }
    }

    /// <summary>Who calls a method through an interface or a base class cannot be told what its code leaves empty, so it leaves nothing empty.</summary>
    private void LeavesNothingEmpty()
    {
        if (_method is not { TypeParameters.IsEmpty: false, ContainingType: { } type } || SymbolFacts.Syntax(_method) is not { } syntax) return;
        if (!(_method.IsVirtual || _method.IsOverride || !_method.ExplicitInterfaceImplementations.IsEmpty || type.TypeKind == TypeKind.Interface
            || type.AllInterfaces.SelectMany(i => i.GetMembers(_method.Name)).Any(m => SymbolEqualityComparer.Default.Equals(type.FindImplementationForInterfaceMember(m), _method)))) return;
        var empty = Empties(_method.OriginalDefinition);
        if (_method.OriginalDefinition.TypeParameters.FirstOrDefault(empty.Contains) is { } p) _diags.Add(Diag.Create("BS4005", (syntax is MethodDeclarationSyntax d ? d.Identifier.GetLocation() : syntax.GetLocation()), $"what `{_method.Name}` leaves empty", p.Name));
    }

    private static IEnumerable<(ISymbol, ITypeSymbol)> Given(IMethodSymbol m)
        => (m.ContainingType is { } c ? c.OriginalDefinition.TypeParameters.Zip(c.TypeArguments) : []).Concat(m.OriginalDefinition.TypeParameters.Zip(m.TypeArguments)).Select(x => ((ISymbol)x.First, x.Second));

    /// <summary>The type parameters whose default the code of a method, or of all members of a type, puts somewhere as if it were a value: `default!`, `new T[n]`.</summary>
    private static HashSet<ISymbol> Empties(ISymbol code)
    {
        if (s_empties.TryGetValue(code, out var known)) return known;
        // Code may call itself through other code: go over all of it until nothing new is found.
        var sets = new Dictionary<ISymbol, HashSet<ISymbol>>(SymbolEqualityComparer.Default);
        int before;
        do
        {
            before = sets.Values.Sum(s => s.Count);
            Collect(code, sets, new(SymbolEqualityComparer.Default));
        }
        while (sets.Values.Sum(s => s.Count) != before);
        return s_empties.GetValue(code, _ => sets[code]);
    }

    private static HashSet<ISymbol> Collect(ISymbol code, Dictionary<ISymbol, HashSet<ISymbol>> sets, HashSet<ISymbol> visited)
    {
        if (!sets.TryGetValue(code, out var found)) sets[code] = found = new(SymbolEqualityComparer.Default);
        if (code.ContainingAssembly?.Name == "bsharp.core" || !visited.Add(code)) return found;
        foreach (var r in code.DeclaringSyntaxReferences)
        {
            // The bridge to .NET, which the compiler writes, fills its places before it hands them over.
            if (r.SyntaxTree.FilePath == "<.NET>") continue;
            var syntax = r.GetSyntax();
            var roots = code is IMethodSymbol ? [syntax] : syntax.DescendantNodes(n => n == syntax || n is not TypeDeclarationSyntax).Where(n => n is BaseMethodDeclarationSyntax or AccessorDeclarationSyntax or EqualsValueClauseSyntax { Parent: PropertyDeclarationSyntax or VariableDeclaratorSyntax { Parent.Parent: FieldDeclarationSyntax } } or ArrowExpressionClauseSyntax { Parent: BasePropertyDeclarationSyntax });
            foreach (var root in roots)
                foreach (var op in Model(root).GetOperation(root)?.DescendantsAndSelf() ?? [])
                    switch (op)
                    {
                        case IDefaultValueOperation when op.Type is ITypeParameterSymbol p: if (Suppressed(op)) found.Add(p); break;
                        case IDefaultValueOperation: Parameters(op.Type, 0); break;
                        case IArrayCreationOperation { Initializer: null, Type: IArrayTypeSymbol a } made when !made.DimensionSizes.Any(d => d.ConstantValue is { HasValue: true, Value: 0 }): Parameters(a.ElementType, 0); break;
                        case IInvocationOperation i: Through(i.TargetMethod, i.TargetMethod); break;
                        // A struct that nobody wrote a constructor for starts with what its initializer does not set.
                        case IObjectCreationOperation { Constructor: { IsImplicitlyDeclared: true, Parameters.IsEmpty: true }, Type: INamedTypeSymbol { TypeKind: TypeKind.Struct } made } o:
                            var set = o.Initializer?.Initializers.OfType<ISimpleAssignmentOperation>().Select(a => a.Target is IMemberReferenceOperation m ? m.Member.Name : null).ToHashSet() ?? [];
                            foreach (var f in made.GetMembers().OfType<IFieldSymbol>()) if (!f.IsStatic && !set.Contains((f.AssociatedSymbol ?? f).Name)) Parameters(f.Type, 0);
                            break;
                        case IObjectCreationOperation { Constructor: { } c }: Through(c, c.ContainingType); break;
                    }
        }
        return found;

        // What a type parameter of the inner code is here.
        void Through(IMethodSymbol m, ISymbol inner)
        {
            if (!Given(m).Any(g => Mentions(g.Item2))) return;
            bool all = m.HasAttribute("NeedsDefaultAttribute");
            var deeper = Collect(inner.OriginalDefinition, sets, visited);
            foreach (var (p, given) in Given(m)) if (all || deeper.Contains(p)) Parameters(given, 0);
        }
        void Parameters(ITypeSymbol? t, int depth)
        {
            if (t is ITypeParameterSymbol { NullableAnnotation: not NullableAnnotation.Annotated } p) found.Add(p.OriginalDefinition);
            else if (t is INamedTypeSymbol { TypeKind: TypeKind.Struct } s && depth < 8 && !s.IsSystem("Nullable", 1) && !s.IsSystem("Option", 1) && !s.IsSystem("Result", 2) && !s.IsSystem("View", 1))
                foreach (var f in s.GetMembers().OfType<IFieldSymbol>()) if (!f.IsStatic) Parameters(f.Type, depth + 1);
        }
        static bool Mentions(ITypeSymbol t) => t is ITypeParameterSymbol || t is INamedTypeSymbol n && n.TypeArguments.Any(Mentions) || t is IArrayTypeSymbol a && Mentions(a.ElementType);
        static bool Suppressed(IOperation op)
        {
            for (var s = op.Syntax; s is DefaultExpressionSyntax or LiteralExpressionSyntax or ParenthesizedExpressionSyntax or PostfixUnaryExpressionSyntax; s = s.Parent)
                if (s.RawKind == (int)Microsoft.CodeAnalysis.CSharp.SyntaxKind.SuppressNullableWarningExpression) return true;
            return false;
        }
    }

    /// <summary>Something starts with the default of a type. A type parameter is looked at for each type that takes its place.</summary>
    private void StartsAsDefault(Ty t, IOperation at, string what)
    {
        if (DefaultValues.Broken(t) is { } broken) Report("BS4003", at, what, broken);
        else if (t.HasParams) _body.Defaults.Add((t, at.Syntax));
    }

    /// <summary>`[NeedsDefault]` on a library method: it fills with defaults what it returns or changes.</summary>
    private void NeedsDefaults(IMethodSymbol m, IOperation at)
    {
        if (!m.HasAttribute("NeedsDefaultAttribute")) return;
        foreach (var t in m.ContainingType.TypeArguments.Concat(m.TypeArguments)) StartsAsDefault(t, at, $"what `{m.Name}` leaves empty");
    }

    /// <summary>`new S { P = 5 }` of a struct without a constructor of its own.</summary>
    private void StartsAsDefault(IObjectCreationOperation o, Ty ty)
    {
        var given = o.Initializer?.Initializers.OfType<ISimpleAssignmentOperation>().Select(a => a.Target switch
        {
            IFieldReferenceOperation f => Ty.FieldName(f.Field),
            IPropertyReferenceOperation p when Signature.BackingField(p.Property) is { } bf => Ty.FieldName(bf),
            _ => null,
        }).ToHashSet() ?? [];
        var absent = o.Type!.GetMembers().OfType<IFieldSymbol>().Where(f => !f.IsStatic).Select(f => (Name: Ty.FieldName(f), Type: DefaultValues.Absent(f.Type))).Where(f => f.Type != null).ToDictionary(f => f.Name, f => f.Type!);
        foreach (var f in ty.OwnFields)
            if (given.Contains(f.Name)) continue;
            else if (absent.TryGetValue(f.Name, out var a)) Report("BS4005", o, $"`{Shown(f.Name)}`", a.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat));
            else StartsAsDefault(f.Type, o, $"`{Shown(f.Name)}`");
    }

    private static string Shown(string field) => field.StartsWith("f_") || field.StartsWith("a_") ? field[2..] : field;

    /// <summary>Each constructor sets the members whose types have no default value, before anything can see the object.</summary>
    private void SetsMembers()
    {
        var type = Ty.Of(_method.ContainingType.OriginalDefinition);
        // An object that is always there has no default either. C# checks that it is set in the end; here, that nothing looks before.
        var absent = _method.ContainingType.OriginalDefinition.GetMembers().OfType<IFieldSymbol>().Where(f => !f.IsStatic && DefaultValues.Absent(f.Type) != null)
            .GroupBy(Ty.FieldName).ToDictionary(g => g.Key, g => DefaultValues.Absent(g.First().Type)!);
        var missing = type.OwnFields.Where(f => absent.ContainsKey(f.Name) || DefaultValues.Broken(f.Type) != null).ToList();
        if (missing.Count == 0) return;
        var all = (BigInteger.One << missing.Count) - 1;
        // Whoever creates the object sets the required ones. One more bit says that the constructor failed, so there is no object.
        bool sets = _method.HasAttribute("SetsRequiredMembersAttribute");
        var later = BigInteger.Zero;
        for (int i = 0; i < missing.Count; i++) if (!sets && Declared(missing[i].Name) is IFieldSymbol { IsRequired: true } or IPropertySymbol { IsRequired: true }) later |= BigInteger.One << i;
        var failed = all + 1;

        var set = new BigInteger?[_body.Blocks.Count];
        set[0] = 0;
        var work = new Queue<Block>([_body.Blocks[0]]);
        var told = new HashSet<string>();
        while (work.TryDequeue(out var block))
        {
            var now = set[block.Id]!.Value;
            foreach (var s in block.Stmts)
            {
                if (s is not SAssign a) continue;
                var call = a.Value as RCall;
                int first = call is null ? 0 : call.Args.Length - call.Method.Def.Parameters.Length, index = -1;
                var given = BigInteger.Zero;
                foreach (var o in Checker.Operands(a.Value))
                {
                    index++;
                    if (o.Place is not { } p || p.Local != _this || p.Static != null) continue;
                    if (call != null && index >= first && index < call.Args.Length && call.Method.Def.Parameters[index - first].RefKind == RefKind.Out && Member(p) is (var o1, false)) { given |= Bit(o1); continue; }
                    // A constructor of a base class knows only the members of that class, unless it hands the object to someone.
                    if (call?.Method.Def is { MethodKind: MethodKind.Constructor } super && index == 0 && Member(p) is null && !ShowsItself(super, [])) continue;
                    Seen(p, now);
                }
                foreach (var p in Checker.Reads(a.Value)) if (p.Local == _this && p.Static == null) Seen(p, now);
                now |= given;
                if (a.To is not { } to || to.Static != null) continue;
                if (to.Local == _this) now |= Member(to) switch { null => all, (var bit, false) => Bit(bit), _ => 0 };
                else if (to.Local == 0 && to.Projs is [{ Kind: ProjKind.Field, Name: "f_failed" }]) now |= failed;
            }
            if (block.Term is TReturn && (now & failed) == 0) Miss(all & ~now & ~later);
            foreach (var next in block.Successors)
            {
                var meet = set[next.Id] is { } before ? before & now : now;
                if (set[next.Id] == meet) continue;
                set[next.Id] = meet;
                work.Enqueue(next);
            }
        }

        BigInteger Bit(int i) => i < 0 ? 0 : BigInteger.One << i;
        void Seen(Place p, BigInteger now) => Miss((Member(p) is { } m ? Bit(m.Bit) : all) & ~now, true);
        void Miss(BigInteger which, bool seen = false)
        {
            for (int i = 0; i < missing.Count; i++)
                if (!(which >> i).IsEven && told.Add(missing[i].Name))
                {
                    var at = Declared(missing[i].Name) is { IsImplicitlyDeclared: false } own ? own.Locations[0] : _method.Locations[0];
                    var name = $"`{Declared(missing[i].Name)?.Name ?? Shown(missing[i].Name)}`";
                    if (absent.TryGetValue(missing[i].Name, out var a)) { if (seen) _diags.Add(Diag.Create("BS4006", at, name, _method.ContainingType.Name)); }
                    else _diags.Add(Diag.Create("BS4003", at, name, DefaultValues.Broken(missing[i].Type)!));
                }
        }
        // The member that a place of the object goes through (-1: one that may start empty), and whether the place is inside it.
        (int Bit, bool Inside)? Member(Place p)
        {
            int i = 0;
            while (i < p.Projs.Length && p.Projs[i].Kind == ProjKind.Deref) i++;
            if (i >= p.Projs.Length || p.Projs[i].Kind != ProjKind.Field) return null;
            return (missing.FindIndex(f => f.Name == p.Projs[i].Name), i + 1 < p.Projs.Length);
        }
        ISymbol? Declared(string name) => type.Def!.GetMembers().Where(m => m is IFieldSymbol f && Ty.FieldName(f) == name || m is IPropertySymbol p && Signature.BackingField(p) is { } bf && Ty.FieldName(bf) == name).OrderBy(m => m.IsImplicitlyDeclared).FirstOrDefault();
    }

    /// <summary>The constructor uses the object for more than its own members: it may reach a method that a derived class overrides.</summary>
    private static bool ShowsItself(IMethodSymbol ctor, HashSet<IMethodSymbol> seen)
    {
        ctor = ctor.OriginalDefinition;
        if (ctor.MethodKind == MethodKind.Constructor && IsTrivialBase(ctor) || !seen.Add(ctor)) return false;
        if (SymbolFacts.Syntax(ctor) is not { } syntax) return ctor.ContainingType.BaseType is { } up && up.InstanceConstructors.FirstOrDefault(c => c.Parameters.IsEmpty) is { } b && ShowsItself(b, seen);
        if (syntax is TypeDeclarationSyntax { BaseList: { } bases })
            return bases.Types.OfType<PrimaryConstructorBaseTypeSyntax>().FirstOrDefault() is { } pb && Model(pb).GetSymbolInfo(pb).Symbol is IMethodSymbol to && ShowsItself(to, seen);
        if (Model(syntax).GetOperation(syntax) is not { } op) return false;
        return op.DescendantsAndSelf().OfType<IInstanceReferenceOperation>().Any(i => i.ReferenceKind == InstanceReferenceKind.ContainingTypeInstance && i.Parent switch
        {
            IFieldReferenceOperation => false,
            IPropertyReferenceOperation p => p.Property.IsVirtual || p.Property.IsOverride || p.Property.IsAbstract || Signature.BackingField(p.Property) is null,
            IInvocationOperation { TargetMethod: { MethodKind: MethodKind.Constructor } next } => ShowsItself(next, seen),
            // A method that nobody overrides sees what its own class has, unless it hands the object on.
            IInvocationOperation { TargetMethod: { IsVirtual: false, IsOverride: false, IsAbstract: false } next } call when call.Instance == i && next.DeclaringSyntaxReferences.Length > 0 => ShowsItself(next, seen),
            _ => true,
        });
    }
}
