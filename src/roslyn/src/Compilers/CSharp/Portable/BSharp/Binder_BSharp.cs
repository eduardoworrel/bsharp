// B#: pontos em que a ligação de nomes difere do C#.
#nullable enable
using System.Collections.Immutable;
using Microsoft.CodeAnalysis.CSharp.Symbols;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Roslyn.Utilities;

namespace Microsoft.CodeAnalysis.CSharp
{
    internal partial class Binder
    {
        /// <summary>`view T` se comporta como T para acesso a membros, índices e padrões.</summary>
        private protected BoundExpression UnwrapView(BoundExpression value, BindingDiagnosticBag diagnostics)
        {
            if (value.Kind == BoundKind.TypeExpression || !value.Type.IsView())
                return value;

            var target = ((NamedTypeSymbol)value.Type!).TypeArgumentsWithAnnotationsNoUseSiteDiagnostics[0].Type;
            var useSiteInfo = GetNewCompoundUseSiteInfo(diagnostics);
            var conversion = Conversions.ClassifyConversionFromExpression(value, target, isChecked: false, ref useSiteInfo);
            diagnostics.Add(value.Syntax, useSiteInfo);
            return conversion.Exists ? CreateConversion(value, conversion, target, diagnostics) : value;
        }

        /// <summary>Forma.Circulo(2.0): construção de um caso de enum sem `new`.</summary>
        private bool TryBindSumTypeCase(InvocationExpressionSyntax node, BindingDiagnosticBag diagnostics, out BoundExpression result)
        {
            result = null!;
            if (!node.IsBSharp() || !IsTypeLikeName(node.Expression))
                return false;

            var type = BindNamespaceOrTypeSymbol(node.Expression, BindingDiagnosticBag.Discarded);
            if (!type.IsType || !((TypeSymbol)type.Symbol).IsSumTypeCase())
                return false;

            var arguments = AnalyzedArguments.GetInstance();
            BindArgumentsAndNames(node.ArgumentList, diagnostics, arguments, allowArglist: false);
            result = BindClassCreationExpression(node, type.Symbol.Name, node.Expression, (NamedTypeSymbol)type.Symbol, arguments, diagnostics);
            arguments.Free();
            return true;
        }

        private static bool IsTypeLikeName(ExpressionSyntax e) => e switch
        {
            MemberAccessExpressionSyntax { RawKind: (int)SyntaxKind.SimpleMemberAccessExpression } m => m.Name is IdentifierNameSyntax { Identifier.Width: > 0 } && IsTypeLikeName(m.Expression),
            SimpleNameSyntax s => s.Identifier.ValueText is { Length: > 0 } t && !char.IsLower(t[0]),
            _ => false,
        };

        /// <summary>Forma.Vazio usado como valor constrói o caso sem carga.</summary>
        private BoundExpression BindSumTypeUnitCase(BoundExpression expr, BindingDiagnosticBag diagnostics)
        {
            if (expr is not BoundTypeExpression { Type: NamedTypeSymbol type } || !type.IsSumTypeCase())
                return expr;

            foreach (var ctor in type.InstanceConstructors)
            {
                if (ctor.ParameterCount == 0)
                {
                    var arguments = AnalyzedArguments.GetInstance();
                    var result = BindClassCreationExpression(expr.Syntax, type.Name, expr.Syntax, type, arguments, diagnostics);
                    arguments.Free();
                    return result;
                }
            }

            return expr;
        }
    }

    /// <summary>Torna os casos de um enum visíveis por nome simples dentro de um padrão.</summary>
    internal sealed class SumTypePatternBinder : Binder
    {
        internal readonly NamedTypeSymbol SumType;

        internal SumTypePatternBinder(NamedTypeSymbol sumType, Binder next) : base(next) => SumType = sumType;

        internal override void LookupSymbolsInSingleBinder(LookupResult result, string name, int arity, ConsList<TypeSymbol> basesBeingResolved, LookupOptions options, Binder originalBinder, bool diagnose, ref CompoundUseSiteInfo<AssemblySymbol> useSiteInfo)
        {
            foreach (var t in SumType.GetTypeMembers(name))
            {
                if (t.IsSumTypeCase() && t.Arity == arity)
                    result.MergeEqual(originalBinder.CheckViability(t, arity, options, null, diagnose, ref useSiteInfo));
            }
        }
    }
}
