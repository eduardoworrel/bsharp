// B#: what was learned about null is forgotten when something else may have changed the value.
#nullable enable
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using Microsoft.CodeAnalysis.CSharp.Symbols;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Microsoft.CodeAnalysis.CSharp
{
    internal sealed partial class NullableWalker
    {
        private HashSet<Symbol>? _written;

        /// <summary>Variables that an inner function changes, and the `this` parameter if one changes the object.</summary>
        private HashSet<Symbol> WrittenByInnerFunctions
        {
            get
            {
                if (_written is null)
                {
                    var finder = new InnerWrites(MethodThisParameter);
                    finder.Visit(methodMainNode);
                    _written = finder.Found;
                }
                return _written;
            }
        }

        /// <summary>After a call: a `mut` method may have changed any member of its object, and an inner function what it captured.</summary>
        private void ForgetAfter(BoundExpression? receiver, MethodSymbol method, ImmutableArray<BoundExpression> arguments)
        {
            if (!State.Reachable || IsConditionalState) return;
            if (receiver != null && !method.IsStatic && IsMut(method)) ForgetMembers(receiver);
            if (WrittenByInnerFunctions.Count == 0 || method.IsStatic && method.MethodKind != MethodKind.LocalFunction && arguments.All(a => a.Type is null || a.Type.SpecialType != SpecialType.None)) return;
            foreach (var symbol in WrittenByInnerFunctions)
            {
                int slot = GetOrCreateSlot(symbol, createIfMissing: false);
                if (slot <= 0) continue;
                // `var` does not say whether null may come. An inner function cannot put one there.
                if (symbol is not ParameterSymbol { IsThis: true } and not SourceLocalSymbol { IsVar: true }) SetStateAndTrackForFinally(ref State, slot, GetDefaultState(ref State, slot));
                InheritDefaultState(GetTypeOrReturnType(symbol), slot);
            }
        }

        private void ForgetMembers(BoundExpression changed)
        {
            if (!State.Reachable || IsConditionalState || changed.Type is null) return;
            int slot = MakeSlot(changed);
            if (slot > 0) InheritDefaultState(changed.Type, slot);
        }

        /// <summary>`mut T? r = ref x`: from here on, what is written to `r` is in `x`.</summary>
        private void ForgetLent(BoundExpression lent, TypeWithAnnotations destination)
        {
            if (!State.Reachable || IsConditionalState || lent.Type is null) return;
            int slot = MakeSlot(lent);
            if (slot <= 0) return;
            if (destination.NullableAnnotation.IsAnnotated()) SetStateAndTrackForFinally(ref State, slot, NullableFlowState.MaybeNull);
            InheritDefaultState(lent.Type, slot);
        }

        private bool NullForOuterVar(BoundExpression left, TypeWithState value)
            => value.MayBeNull && left is BoundLocal { LocalSymbol: SourceLocalSymbol { IsVar: true } local } && CurrentSymbol is MethodSymbol { MethodKind: MethodKind.LocalFunction or MethodKind.AnonymousFunction } inner
                && !ReferenceEquals(local.ContainingSymbol, inner) && local.Type.IsReferenceType;

        private static bool IsMut(MethodSymbol method) => method.MethodKind == MethodKind.PropertySet && method.AssociatedSymbol is SourcePropertySymbolBase { IsAutoProperty: false } || method.OriginalDefinition.DeclaringSyntaxReferences.Any(static r =>
        {
            var syntax = r.GetSyntax();
            return syntax is AccessorDeclarationSyntax a && a.Modifiers.Any(m => m.Text == "mut")
                || (syntax as MemberDeclarationSyntax ?? syntax.FirstAncestorOrSelf<BasePropertyDeclarationSyntax>())?.Modifiers.Any(m => m.Text == "mut") == true;
        });

        private sealed class InnerWrites(ParameterSymbol? self) : BoundTreeWalkerWithStackGuardWithoutRecursionOnTheLeftOfBinaryOperator
        {
            public readonly HashSet<Symbol> Found = [];
            private Symbol? _function;

            public override BoundNode? VisitLambda(BoundLambda node) => Inside(node.Symbol, node.Body);

            public override BoundNode? VisitUnboundLambda(UnboundLambda node) => VisitLambda(node.BindForErrorRecovery());

            public override BoundNode? VisitLocalFunctionStatement(BoundLocalFunctionStatement node)
            {
                Inside(node.Symbol, node.BlockBody);
                return Inside(node.Symbol, node.ExpressionBody);
            }

            private BoundNode? Inside(Symbol function, BoundNode? body)
            {
                var outer = _function;
                _function = function;
                Visit(body);
                _function = outer;
                return null;
            }

            private void Writes(BoundExpression? place)
            {
                if (_function is null) return;
                while (true)
                {
                    switch (place)
                    {
                        case BoundFieldAccess f: place = f.ReceiverOpt; continue;
                        case BoundPropertyAccess p: place = p.ReceiverOpt; continue;
                        case BoundIndexerAccess i: place = i.ReceiverOpt; continue;
                        case BoundArrayAccess a: place = a.Expression; continue;
                        case BoundConversion c: place = c.Operand; continue;
                        case BoundLocal l when !ReferenceEquals(l.LocalSymbol.ContainingSymbol, _function): Found.Add(l.LocalSymbol); return;
                        case BoundParameter p when !ReferenceEquals(p.ParameterSymbol.ContainingSymbol, _function): Found.Add(p.ParameterSymbol); return;
                        case BoundThisReference or BoundBaseReference when self != null: Found.Add(self); return;
                        case BoundTupleExpression t: foreach (var part in t.Arguments) Writes(part); return;
                        default: return;
                    }
                }
            }

            private void Passed(ImmutableArray<BoundExpression> arguments, ImmutableArray<RefKind> kinds)
            {
                if (kinds.IsDefault) return;
                for (int i = 0; i < kinds.Length && i < arguments.Length; i++) if (kinds[i] is RefKind.Ref or RefKind.Out) Writes(arguments[i]);
            }

            public override BoundNode? VisitCall(BoundCall node)
            {
                if (node.ReceiverOpt != null && !node.Method.IsStatic && IsMut(node.Method)) Writes(node.ReceiverOpt);
                Passed(node.Arguments, node.ArgumentRefKindsOpt);
                return base.VisitCall(node);
            }

            public override BoundNode? VisitObjectCreationExpression(BoundObjectCreationExpression node)
            {
                Passed(node.Arguments, node.ArgumentRefKindsOpt);
                return base.VisitObjectCreationExpression(node);
            }

            public override BoundNode? VisitAssignmentOperator(BoundAssignmentOperator node)
            {
                Writes(node.Left);
                if (node.IsRef) Writes(node.Right);
                return base.VisitAssignmentOperator(node);
            }

            public override BoundNode? VisitLocalDeclaration(BoundLocalDeclaration node)
            {
                if (node.LocalSymbol.RefKind == RefKind.Ref) Writes(node.InitializerOpt);
                return base.VisitLocalDeclaration(node);
            }

            public override BoundNode? VisitDeconstructionAssignmentOperator(BoundDeconstructionAssignmentOperator node)
            {
                Writes(node.Left);
                return base.VisitDeconstructionAssignmentOperator(node);
            }

            public override BoundNode? VisitCompoundAssignmentOperator(BoundCompoundAssignmentOperator node)
            {
                Writes(node.Left);
                return base.VisitCompoundAssignmentOperator(node);
            }

            public override BoundNode? VisitNullCoalescingAssignmentOperator(BoundNullCoalescingAssignmentOperator node)
            {
                Writes(node.LeftOperand);
                return base.VisitNullCoalescingAssignmentOperator(node);
            }
        }
    }
}
