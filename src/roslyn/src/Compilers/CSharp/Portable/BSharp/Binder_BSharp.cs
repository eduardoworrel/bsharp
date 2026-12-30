// B#: places where name binding differs from C#.
#nullable enable
using System.Collections.Immutable;
using Microsoft.CodeAnalysis.CSharp.Symbols;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Roslyn.Utilities;

namespace Microsoft.CodeAnalysis.CSharp
{
    internal partial class Binder
    {
        /// <summary>`view T` behaves like T for member access, indexing and patterns.</summary>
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

        private static bool IsPropagation(BoundExpression? receiver) => receiver is BoundCall { WasCompilerGenerated: true, Method: { Name: "Propagate", IsExtern: true } };

        private bool CanPropagate(BoundExpression receiver, out BoundExpression result, BindingDiagnosticBag diagnostics)
        {
            result = receiver;
            if (!receiver.Syntax.IsBSharp() || !receiver.Type.IsResultOrOption()) return false;
            result = MakeInvocationExpression(receiver.Syntax, receiver, "Propagate", ImmutableArray<BoundExpression>.Empty, diagnostics).MakeCompilerGenerated();
            return true;
        }

        /// <summary>Shape.Circle(2.0): builds an enum case without `new`.</summary>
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
            result = AsSumType(result, diagnostics);
            arguments.Free();
            return true;
        }

        /// <summary>A case built by name has the type of its enum, so `var s = Shape.Empty` can later hold any case.</summary>
        private BoundExpression AsSumType(BoundExpression value, BindingDiagnosticBag diagnostics)
        {
            if (value.HasAnyErrors || value.Type is not NamedTypeSymbol { ContainingType: { } sum }) return value;
            var useSiteInfo = GetNewCompoundUseSiteInfo(diagnostics);
            var conversion = Conversions.ClassifyConversionFromExpression(value, sum, isChecked: false, ref useSiteInfo);
            diagnostics.Add(value.Syntax, useSiteInfo);
            if (!conversion.Exists) return value;
            // Marked as written, or the nullable analysis would infer type arguments from the case.
            return CreateConversion(value.Syntax, value, conversion, isCast: true, new ConversionGroup(conversion, TypeWithAnnotations.Create(sum)), InConversionGroupFlags.Unspecified, sum, diagnostics);
        }

        /// <summary>`==` between two values of an enum with payload or of a type with `@derive(Eq)` compares contents; `@derive(Ord)` gives `<` and the others.</summary>
        private BoundExpression? BindStructuralEquality(BinaryExpressionSyntax node, BinaryOperatorKind kind, BoundExpression left, BoundExpression right, BindingDiagnosticBag diagnostics)
        {
            bool equality = kind is BinaryOperatorKind.Equal or BinaryOperatorKind.NotEqual;
            if (!equality && kind is not (BinaryOperatorKind.LessThan or BinaryOperatorKind.LessThanOrEqual or BinaryOperatorKind.GreaterThan or BinaryOperatorKind.GreaterThanOrEqual)) return null;
            left = UnwrapView(left, diagnostics);
            right = UnwrapView(right, diagnostics);
            if (left.Type is not NamedTypeSymbol type || !TypeSymbol.Equals(type, right.Type, TypeCompareKind.AllIgnoreOptions)) return null;
            if (equality ? !type.IsSumType() && !type.Derives("Eq") : !type.Derives("Ord")) return null;
            return new BoundBinaryOperator(node, kind | BinaryOperatorKind.Object, ConstantValue.NotAvailable, methodOpt: null, constrainedToTypeOpt: null, LookupResultKind.Viable, left, right, GetSpecialType(SpecialType.System_Boolean, diagnostics, node));
        }

        private static bool IsTypeLikeName(ExpressionSyntax e) => e switch
        {
            MemberAccessExpressionSyntax { RawKind: (int)SyntaxKind.SimpleMemberAccessExpression } m => m.Name is IdentifierNameSyntax { Identifier.Width: > 0 } && IsTypeLikeName(m.Expression),
            SimpleNameSyntax s => s.Identifier.ValueText is { Length: > 0 } t && !char.IsLower(t[0]),
            _ => false,
        };

        /// <summary>Shape.Empty used as a value builds the case without payload.</summary>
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
                    return AsSumType(result, diagnostics);
                }
            }

            return expr;
        }
    }

    /// <summary>Makes the cases of an enum visible by simple name inside a pattern.</summary>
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
