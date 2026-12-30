// B#: queries over the syntactic shape produced by BSharpTokenRewriter.
#nullable enable
using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis.CSharp.Symbols;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Microsoft.CodeAnalysis.CSharp
{
    internal static class BSharpFacts
    {
        internal static bool IsEffectClause(this TypeParameterConstraintClauseSyntax clause) => clause.WhereKeyword.Text is "needs" or "fails";

        /// <summary>First clause that is a real generic constraint (needs/fails are not).</summary>
        internal static bool HasRealConstraint(this SyntaxList<TypeParameterConstraintClauseSyntax> clauses, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out TypeParameterConstraintClauseSyntax? first)
        {
            foreach (var c in clauses)
            {
                if (!c.IsEffectClause()) { first = c; return true; }
            }

            first = null;
            return false;
        }

        internal static bool IsBSharp(this SyntaxNode node) => node.SyntaxTree.Options is CSharpParseOptions o && Syntax.InternalSyntax.BSharpTokenRewriter.IsEnabled(o);

        internal static bool IsService(this TypeSymbol? type) => type is NamedTypeSymbol { TypeKind: TypeKind.Interface } n
            && n.OriginalDefinition.DeclaringSyntaxReferences.Any(static r => r.GetSyntax() is InterfaceDeclarationSyntax { Keyword.Text: "service" });

        internal static bool IsSumType(this TypeSymbol? type) => type is NamedTypeSymbol { TypeKind: TypeKind.Struct } n
            && n.OriginalDefinition.DeclaringSyntaxReferences.Any(static r => r.GetSyntax() is UnionDeclarationSyntax { Keyword.Text: "enum" });

        /// <summary>Case of an enum with payload: nested record whose keyword was inserted by the rewriter.</summary>
        internal static bool IsSumTypeCase(this TypeSymbol? type) => type is NamedTypeSymbol { IsRecord: true, ContainingType: { } outer }
            && outer.IsSumType()
            && type.OriginalDefinition.DeclaringSyntaxReferences.Any(static r => r.GetSyntax() is RecordDeclarationSyntax { Keyword.Text: "" });

        private static bool IsSystemType(TypeSymbol? type, string name, int arity) => type is NamedTypeSymbol n && n.Arity == arity && n.Name == name
            && n.ContainingType is null && n.ContainingNamespace is { Name: "System", ContainingNamespace.IsGlobalNamespace: true };

        /// <summary>The type carries `@derive(trait)`.</summary>
        internal static bool Derives(this NamedTypeSymbol type, string trait) => type.OriginalDefinition.DeclaringSyntaxReferences.Any(r => r.GetSyntax() is MemberDeclarationSyntax m
            && m.AttributeLists.Any(l => l.Attributes.Any(a => a.Name is IdentifierNameSyntax { Identifier.ValueText: "deriveAttribute" }
                && a.ArgumentList?.Arguments.Any(x => x.Expression is TypeOfExpressionSyntax { Type: var t } && (t is QualifiedNameSyntax q ? q.Right : t) is IdentifierNameSyntax { Identifier.ValueText: var n } && n == trait) == true)));

        internal static bool IsResultOrOption(this TypeSymbol? type) => IsSystemType(type, "Result", 2) || IsSystemType(type, "Option", 1);
        /// <summary>`Seq&lt;T&gt;`, what an iterator returns.</summary>
        internal static bool IsSequence(this TypeSymbol? type) => type is NamedTypeSymbol { Name: "Seq", Arity: 1, ContainingType: null } n
            && n.ContainingNamespace is { Name: "Generic", ContainingNamespace: { Name: "Collections", ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true } } };

        /// <summary>The .NET type, where the other type of that name comes from a namespace that every file opens beyond `System` and the collections.</summary>
        internal static Symbol? PreferDotnet(this ImmutableArray<Symbol> found)
        {
            if (found.Length != 2) return null;
            string a = found[0].ContainingNamespace?.ToDisplayString() ?? "", b = found[1].ContainingNamespace?.ToDisplayString() ?? "";
            return a == "Dotnet." + b && Yields(b) ? found[0] : b == "Dotnet." + a && Yields(a) ? found[1] : null;
            static bool Yields(string ns) => ns is "System.IO" or "System.Linq" or "System.Threading" or "System.Threading.Tasks";
        }

        internal static bool IsView(this TypeSymbol? type) => IsSystemType(type, "View", 1);

        /// <summary>`view T` adds nothing to these types: they already borrow, or copying them costs the same.</summary>
        internal static bool IsPlainView(this TypeSymbol type) => type.IsView() || type.TypeKind == TypeKind.Enum
            || type.SpecialType is >= SpecialType.System_Boolean and <= SpecialType.System_Double and not SpecialType.System_Decimal
            || type.RefinedType() is { } inner && inner.IsPlainView();

        /// <summary>`int` of `type Port = int where ...`; null for other types.</summary>
        internal static TypeSymbol? RefinedType(this TypeSymbol type)
        {
            if (type is not NamedTypeSymbol { TypeKind: TypeKind.Struct, Arity: 0 } n || n.DeclaringSyntaxReferences is not [var r, ..]) return null;
            if (r.GetSyntax() is not StructDeclarationSyntax { Keyword.Text: "type" }) return null;
            foreach (var m in n.GetMembers()) if (m is FieldSymbol { IsStatic: false } f) return f.Type;
            return null;
        }

        /// <summary>The type of an item that a collection lends.</summary>
        internal static TypeWithAnnotations LentAs(this TypeWithAnnotations item, NamedTypeSymbol view)
            => item.Type.IsPlainView() ? item : TypeWithAnnotations.Create(view.Construct(ImmutableArray.Create(item)));

        /// <summary>T of Option&lt;T&gt; and Result&lt;T, E&gt;, the types that `??` unwraps.</summary>
        internal static TypeSymbol? CarrierValueType(this TypeSymbol? type) => IsSystemType(type, "Option", 1) || IsSystemType(type, "Result", 2)
            ? ((NamedTypeSymbol)type!).TypeArgumentsWithAnnotationsNoUseSiteDiagnostics[0].Type : null;
    }
}
