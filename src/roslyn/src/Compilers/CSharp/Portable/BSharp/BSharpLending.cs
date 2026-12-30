// B#: what a lambda gives when its return type is being inferred. `p => p.Name` lends the name, so a query over it holds `view string`.
#nullable enable
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis.CSharp.Symbols;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Microsoft.CodeAnalysis.CSharp
{
    internal static class BSharpLending
    {
        internal static TypeWithAnnotations InferredReturn(BoundLambda lambda, TypeWithAnnotations type, NamedTypeSymbol target)
        {
            if (!type.HasType || !lambda.Syntax.IsBSharp() || !HasOwner(type.Type)) return type;
            var returns = new Returns(lambda).Found;
            if (returns.Count == 0 || !returns.Any(e => e.Type is { } t && !t.IsView() && Lends(e, lambda.Symbol, target.DelegateInvokeMethod!))) return type;
            var view = lambda.Symbol.DeclaringCompilation?.GetTypeByMetadataName("System.View`1");
            return view is null ? type : type.LentAs(view);
        }

        /// <summary>Types that `view` makes a difference for and that never are copied by themselves.</summary>
        private static bool HasOwner(TypeSymbol type) => !type.IsView() && (type.SpecialType == SpecialType.System_String || type.TypeKind is TypeKind.Array or TypeKind.Class or TypeKind.Interface) && type.SpecialType != SpecialType.System_Object;

        private sealed class Returns : BoundTreeWalkerWithStackGuardWithoutRecursionOnTheLeftOfBinaryOperator
        {
            internal readonly List<BoundExpression> Found = new();
            internal Returns(BoundLambda lambda) => Visit(lambda.Body);
            public override BoundNode? VisitLambda(BoundLambda node) => null;
            public override BoundNode? VisitUnboundLambda(UnboundLambda node) => null;
            public override BoundNode? VisitLocalFunctionStatement(BoundLocalFunctionStatement node) => null;
            public override BoundNode? VisitReturnStatement(BoundReturnStatement node)
            {
                if (node.ExpressionOpt is { } e) Found.Add(e);
                return null;
            }
        }

        private static bool Lends(BoundExpression? e, MethodSymbol lambda, MethodSymbol? target)
        {
            switch (e)
            {
                case null: return false;
                case BoundConversion c: return c.Operand.Type.IsView() || (c.Conversion.IsIdentity || c.Conversion.IsReference) && Lends(c.Operand, lambda, target);
                case { Type: { } t } when t.IsView(): return true;
                case BoundParameter p:
                    if (!ReferenceEquals(p.ParameterSymbol.ContainingSymbol, lambda)) return true;
                    return target is null || p.ParameterSymbol.Ordinal >= target.ParameterCount || !TakesOwnership(target.Parameters[p.ParameterSymbol.Ordinal]);
                case BoundThisReference: return true;
                case BoundFieldAccess f: return f.FieldSymbol.IsStatic || Lends(f.ReceiverOpt, lambda, target);
                case BoundPropertyAccess p: return Lends(p.PropertySymbol, 0) && (p.PropertySymbol.IsStatic || Lends(p.ReceiverOpt, lambda, target));
                case BoundIndexerAccess i: return Lends(i.Indexer, 0) && Lends(i.ReceiverOpt, lambda, target);
                case BoundArrayAccess a: return Lends(a.Expression, lambda, target);
                case BoundConditionalOperator c: return Lends(c.Consequence, lambda, target) && Lends(c.Alternative, lambda, target);
                case BoundCall c: return c.Method.RefKind != RefKind.None && Lends(c.ReceiverOpt, lambda, target);
                default: return false;
            }
        }

        private static bool TakesOwnership(ParameterSymbol p) => p.OriginalDefinition.GetAttributes().Any(static a => a.AttributeClass?.Name == "moveAttribute");

        /// <summary>
        /// The property gives something its object holds. A property that computes gives a new value. This looks only at how the getter is written;
        /// the lowering makes sure of it later, and a borrow of something new is an error there.
        /// </summary>
        private static bool Lends(PropertySymbol property, int depth)
        {
            if (depth > 16) return false;
            property = property.OriginalDefinition;
            while (property.OverriddenProperty is { } over) property = over.OriginalDefinition;
            if (property.RefKind != RefKind.None || property.Type.IsView()) return true;
            if (property.GetAttributes().Any(static a => a.AttributeClass?.Name == "OwnedAttribute")) return false;
            if (property.IsAbstract || property.IsExtern) return true;
            if (property.DeclaringSyntaxReferences.IsEmpty) return true;
            switch (property.DeclaringSyntaxReferences[0].GetSyntax())
            {
                case PropertyDeclarationSyntax { ExpressionBody.Expression: var e }: return Holds(e, property.ContainingType, depth);
                case IndexerDeclarationSyntax { ExpressionBody.Expression: var e }: return Holds(e, property.ContainingType, depth);
                case BasePropertyDeclarationSyntax { AccessorList.Accessors: var all }:
                    var get = all.FirstOrDefault(static a => a.IsKind(SyntaxKind.GetAccessorDeclaration));
                    if (get is null || get.Body is null && get.ExpressionBody is null) return true;
                    if (get.ExpressionBody is { Expression: var body }) return Holds(body, property.ContainingType, depth);
                    var returns = get.Body!.DescendantNodes(static n => n is not (AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax)).OfType<ReturnStatementSyntax>().ToList();
                    return returns.Count > 0 && returns.All(r => r.Expression is { } e && Holds(e, property.ContainingType, depth));
                default: return true;
            }
        }

        private static bool Holds(ExpressionSyntax e, NamedTypeSymbol type, int depth) => e switch
        {
            LiteralExpressionSyntax or ThisExpressionSyntax => true,
            ParenthesizedExpressionSyntax p => Holds(p.Expression, type, depth),
            PostfixUnaryExpressionSyntax { RawKind: (int)SyntaxKind.SuppressNullableWarningExpression } s => Holds(s.Operand, type, depth),
            ElementAccessExpressionSyntax a => Holds(a.Expression, type, depth),
            ConditionalExpressionSyntax c => Holds(c.WhenTrue, type, depth) && Holds(c.WhenFalse, type, depth),
            IdentifierNameSyntax or MemberAccessExpressionSyntax => Member(e, type, depth) is not null,
            _ => false,
        };

        /// <summary>The type of `a.b.c` when each part is a field or a property that lends.</summary>
        private static TypeSymbol? Member(ExpressionSyntax e, TypeSymbol type, int depth)
        {
            if (e is MemberAccessExpressionSyntax m)
            {
                if (m.Expression is ThisExpressionSyntax) return Member(m.Name, type, depth);
                return Member(m.Expression, type, depth) is { } inner ? Member(m.Name, inner, depth) : null;
            }
            if (e is not IdentifierNameSyntax { Identifier.ValueText: var name }) return null;
            if (type.IsView()) type = ((NamedTypeSymbol)type).TypeArgumentsWithAnnotationsNoUseSiteDiagnostics[0].Type;
            for (TypeSymbol? t = type; t is not null; t = t.BaseTypeNoUseSiteDiagnostics)
                foreach (var member in t.GetMembers(name))
                    switch (member)
                    {
                        case FieldSymbol f: return f.Type;
                        case PropertySymbol p: return Lends(p, depth + 1) ? p.Type : null;
                    }
            // A parameter of a primary constructor is a field of its object.
            return type is SourceMemberContainerTypeSymbol s && s.InstanceConstructors.Any(c => c.Parameters.Any(p => p.Name == name)) ? s.InstanceConstructors.SelectMany(static c => c.Parameters).First(p => p.Name == name).Type : null;
        }
    }
}
