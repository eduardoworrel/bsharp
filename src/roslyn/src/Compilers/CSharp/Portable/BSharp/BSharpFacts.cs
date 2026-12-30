// B#: consultas sobre a forma sintática que o BSharpTokenRewriter produz.
#nullable enable
using System.Linq;
using Microsoft.CodeAnalysis.CSharp.Symbols;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Microsoft.CodeAnalysis.CSharp
{
    internal static class BSharpFacts
    {
        internal static bool IsEffectClause(this TypeParameterConstraintClauseSyntax clause) => clause.WhereKeyword.Text is "needs" or "fails";

        /// <summary>Primeira cláusula que é mesmo uma restrição genérica (needs/fails não são).</summary>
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

        /// <summary>Caso de um enum com carga: record aninhado cuja palavra-chave foi inserida pelo reescritor.</summary>
        internal static bool IsSumTypeCase(this TypeSymbol? type) => type is NamedTypeSymbol { IsRecord: true, ContainingType: { } outer }
            && outer.IsSumType()
            && type.OriginalDefinition.DeclaringSyntaxReferences.Any(static r => r.GetSyntax() is RecordDeclarationSyntax { Keyword.Text: "" });

        private static bool IsSystemType(TypeSymbol? type, string name, int arity) => type is NamedTypeSymbol n && n.Arity == arity && n.Name == name
            && n.ContainingType is null && n.ContainingNamespace is { Name: "System", ContainingNamespace.IsGlobalNamespace: true };

        internal static bool IsView(this TypeSymbol? type) => IsSystemType(type, "View", 1);

        /// <summary>T de Option&lt;T&gt; e Result&lt;T, E&gt;, os tipos que `??` desembrulha.</summary>
        internal static TypeSymbol? CarrierValueType(this TypeSymbol? type) => IsSystemType(type, "Option", 1) || IsSystemType(type, "Result", 2)
            ? ((NamedTypeSymbol)type!).TypeArgumentsWithAnnotationsNoUseSiteDiagnostics[0].Type : null;
    }
}
