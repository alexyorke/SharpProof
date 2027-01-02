using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

namespace SharpProof.HmInference;

public static partial class Inference
{
    private sealed partial class Session
    {
        private static ExpressionSyntax StorageExpression(ExpressionSyntax expression)
        {
            if (expression is null)
            { throw new ArgumentNullException(nameof(expression)); }
            while (expression is ParenthesizedExpressionSyntax parentheses)
            { expression = parentheses.Expression; }
            return expression;
        }

        private static IEnumerable<(ExpressionSyntax Target, ExpressionSyntax Value)> StorageComponents(ExpressionSyntax target, ExpressionSyntax value)
        {
            if (target is null)
            { throw new ArgumentNullException(nameof(target)); }
            if (value is null)
            { throw new ArgumentNullException(nameof(value)); }
            target = StorageExpression(target);
            if (target is not TupleExpressionSyntax targets)
            { yield return (target, value); yield break; }
            foreach (var alternative in StoredAlternatives(value))
            {
                if (StorageExpression(alternative) is not TupleExpressionSyntax values || values.Arguments.Count != targets.Arguments.Count)
                { continue; }
                for (var i = 0; i < targets.Arguments.Count; i++)
                {
                    foreach (var component in StorageComponents(targets.Arguments[i].Expression, values.Arguments[i].Expression))
                    { yield return component; }
                }
            }
        }

        private static IEnumerable<(ExpressionSyntax Value, bool Exact)> StoreValueLocations(ExpressionSyntax target, AssignmentExpressionSyntax assignment)
        {
            if (target is null)
            { throw new ArgumentNullException(nameof(target)); }
            if (assignment is null)
            { throw new ArgumentNullException(nameof(assignment)); }
            target = StorageExpression(target);
            var found = false;
            foreach (var component in StorageComponents(assignment.Left, assignment.Right))
            {
                if (component.Target.Span != target.Span)
                { continue; }
                found = true;
                yield return (component.Value, false);
                foreach (var owner in component.Value.Ancestors())
                {
                    if (!assignment.Right.Span.Contains(owner.Span))
                    { break; }
                    if (owner is ConditionalExpressionSyntax or SwitchExpressionSyntax)
                    { yield return ((ExpressionSyntax)owner, true); }
                }
            }
            if (!found)
            { yield return (assignment.Right, true); }
        }

        private ITypeSymbol DeconstructionSourceType(AssignmentExpressionSyntax assignment)
        {
            if (assignment is null)
            { throw new ArgumentNullException(nameof(assignment)); }
            var info = model.GetTypeInfo(assignment.Right, cancellationToken);
            return info.Type ?? info.ConvertedType ?? (model.GetOperation(assignment, cancellationToken) as IDeconstructionAssignmentOperation)?.Value.Type
                ?? throw new InferenceException("Unresolved deconstruction source.");
        }

        private HmType DeconstructionValue(ExpressionSyntax expression, ITypeSymbol original)
        {
            if (expression is null)
            { throw new ArgumentNullException(nameof(expression)); }
            if (original is null)
            { throw new ArgumentNullException(nameof(original)); }
            var unwrapped = StorageExpression(expression);
            if (unwrapped is TupleExpressionSyntax tuple && original is INamedTypeSymbol { IsTupleType: true } type && tuple.Arguments.Count == type.TupleElements.Length)
            {
                var values = new HmType[tuple.Arguments.Count];
                for (var i = 0; i < values.Length; i++)
                { values[i] = DeconstructionValue(tuple.Arguments[i].Expression, type.TupleElements[i].Type); }
                return new("Tuple", values);
            }
            return StoredValueShape(expression, original) ?? Returned(expression, original);
        }

        private static HmType? ProjectDeconstructionReceiver(ITypeSymbol original, HmType value, INamedTypeSymbol target)
        {
            if (original is null)
            { throw new ArgumentNullException(nameof(original)); }
            if (value is null)
            { throw new ArgumentNullException(nameof(value)); }
            if (target is null)
            { throw new ArgumentNullException(nameof(target)); }
            if (original is not INamedTypeSymbol source)
            { return null; }
            value = value.Root;
            while (value.Name is CSharpTypes.NullableReference or CSharpTypes.NullableParameter)
            { value = value.Arguments[0].Root; }
            if (value.IsVariable && !source.IsGenericType)
            { HmType.Unify(value, CSharpTypes.Rigid(source.WithNullableAnnotation(NullableAnnotation.NotAnnotated))); }
            var mapping = new Dictionary<ITypeParameterSymbol, HmType>(SymbolEqualityComparer.Default);
            if (!CSharpTypes.MapNamedArguments(source, value, mapping))
            { HmType.Unify(value, CSharpTypes.Rigid(source.WithNullableAnnotation(NullableAnnotation.NotAnnotated))); CSharpTypes.MapNamedArguments(source, value, mapping); }
            INamedTypeSymbol? ancestor = source.OriginalDefinition;
            while (ancestor is not null && !SymbolEqualityComparer.Default.Equals(ancestor.OriginalDefinition, target.OriginalDefinition))
            { ancestor = ancestor.BaseType; }
            if (ancestor is null)
            {
                foreach (var implemented in source.OriginalDefinition.AllInterfaces)
                {
                    if (SymbolEqualityComparer.Default.Equals(implemented.OriginalDefinition, target.OriginalDefinition))
                    { ancestor = implemented; break; }
                }
            }
            return ancestor is null ? null : CSharpTypes.Rigid(ancestor, mapping);
        }

        private static void UnifyDeconstructionReceiver(HmType expected, HmType value)
        {
            if (expected is null)
            { throw new ArgumentNullException(nameof(expected)); }
            if (value is null)
            { throw new ArgumentNullException(nameof(value)); }
            expected = expected.Root;
            value = value.Root;
            if (expected.Name == CSharpTypes.NullableReference && value.Name != CSharpTypes.NullableReference)
            { expected = expected.Arguments[0]; }
            else if (value.Name == CSharpTypes.NullableReference && expected.Name != CSharpTypes.NullableReference)
            { value = value.Arguments[0]; }
            HmType.Unify(expected, value);
        }

        private HmType[] DeconstructMethodOutputs(IMethodSymbol selected, ITypeSymbol original, HmType value, int count)
        {
            if (selected is null)
            { throw new ArgumentNullException(nameof(selected)); }
            if (original is null)
            { throw new ArgumentNullException(nameof(original)); }
            if (value is null)
            { throw new ArgumentNullException(nameof(value)); }
            var definition = selected.OriginalDefinition;
            var offset = selected.IsStatic ? 1 : 0;
            if (definition.Parameters.Length != count + offset)
            { throw new InferenceException("Custom Deconstruct arity mismatch."); }
            var mapping = selected.IsStatic ? new Dictionary<ITypeParameterSymbol, HmType>(SymbolEqualityComparer.Default)
                : PatternOwnerMapping(selected.ContainingType, value, original);
            foreach (var parameter in definition.TypeParameters)
            { mapping[parameter] = HmType.Variable(); }
            if (selected.IsStatic)
            { BindConvertedArgument(original, selected.Parameters[0].Type, value, CSharpTypes.Rigid(definition.Parameters[0].Type, mapping), allowUserDefined: false); }
            var values = new HmType[count];
            for (var i = 0; i < count; i++)
            {
                if (definition.Parameters[i + offset].RefKind != RefKind.Out)
                { throw new InferenceException("Deconstruct outputs must be out parameters."); }
                values[i] = CSharpTypes.Rigid(definition.Parameters[i + offset].Type, mapping);
            }
            foreach (var parameter in definition.TypeParameters)
            { ImportConstraints(parameter, mapping[parameter], mapping, selected.TypeArguments[parameter.Ordinal]); }
            return values;
        }

        private (HmType[] Values, ITypeSymbol[] Types, DeconstructionInfo[] Steps) DeconstructionParts(HmType value, ITypeSymbol original, DeconstructionInfo info, int count)
        {
            if (value is null)
            { throw new ArgumentNullException(nameof(value)); }
            if (original is null)
            { throw new ArgumentNullException(nameof(original)); }
            if (count < 0)
            { throw new ArgumentOutOfRangeException(nameof(count)); }
            HmType[] values;
            var types = new ITypeSymbol[count];
            if (original is INamedTypeSymbol { IsTupleType: true } tuple)
            {
                if (tuple.TupleElements.Length != count)
                { throw new InferenceException("Tuple deconstruction arity mismatch."); }
                values = new HmType[count];
                for (var i = 0; i < count; i++)
                { values[i] = HmType.Variable(); types[i] = tuple.TupleElements[i].Type; }
                HmType.Unify(value, new("Tuple", values));
            }
            else
            {
                var selected = info.Method ?? throw new InferenceException("Unresolved custom Deconstruct method.");
                values = DeconstructMethodOutputs(selected, original, value, count);
                var offset = selected.IsStatic ? 1 : 0;
                for (var i = 0; i < count; i++)
                { types[i] = selected.Parameters[i + offset].Type; }
            }
            var steps = info.Nested.IsDefaultOrEmpty ? new DeconstructionInfo[count] : info.Nested.ToArray();
            if (steps.Length != count)
            { throw new InferenceException("Nested deconstruction arity mismatch."); }
            return (values, types, steps);
        }

        private static SyntaxNode[] DeconstructionSites(SyntaxNode root)
        {
            if (root is null)
            { throw new ArgumentNullException(nameof(root)); }
            return root.DescendantNodes().Where(node =>
                node is AssignmentExpressionSyntax { Left: TupleExpressionSyntax or DeclarationExpressionSyntax }
                or ForEachVariableStatementSyntax /* SPINT001: all values valid - Descendant syntax nodes are nonnull. */).ToArray();
        }

        private static DeconstructionInfo DeconstructionBinding(SemanticModel semantic, SyntaxNode node)
        {
            if (semantic is null)
            { throw new ArgumentNullException(nameof(semantic)); }
            if (node is null)
            { throw new ArgumentNullException(nameof(node)); }
            return node switch
            {
                AssignmentExpressionSyntax assignment => AssignmentDeconstructionBinding(semantic, assignment),
                ForEachVariableStatementSyntax loop => semantic.GetDeconstructionInfo(loop),
                _ => throw new InferenceException("Invalid deconstruction binding site.")
            };
        }

        private static DeconstructionInfo AssignmentDeconstructionBinding(SemanticModel semantic, AssignmentExpressionSyntax assignment)
        {
            if (semantic is null)
            { throw new ArgumentNullException(nameof(semantic)); }
            if (assignment is null)
            { throw new ArgumentNullException(nameof(assignment)); }
            var info = semantic.GetDeconstructionInfo(assignment);
            if (info.Method is not null || !info.Nested.IsDefaultOrEmpty)
            { return info; }
            // Value-context tuple conversions can hide deconstruction metadata. Bind the
            // same assignment as a statement at its original scope using the public API.
            var statement = SyntaxFactory.ExpressionStatement(assignment.WithoutTrivia());
            if (!semantic.IsSpeculativeSemanticModel && semantic.TryGetSpeculativeSemanticModel(assignment.SpanStart, statement, out var speculative))
            { return speculative.GetDeconstructionInfo((AssignmentExpressionSyntax)statement.Expression); }
            return info;
        }

        private bool PreservesDeconstructionBindings(SyntaxNode before, SyntaxNode after, SemanticModel beforeModel, SemanticModel afterModel, MethodDeclarationSyntax changedMethod, SyntaxTree changedTree)
        {
            if (before is null)
            { throw new ArgumentNullException(nameof(before)); }
            if (after is null)
            { throw new ArgumentNullException(nameof(after)); }
            if (beforeModel is null)
            { throw new ArgumentNullException(nameof(beforeModel)); }
            if (afterModel is null)
            { throw new ArgumentNullException(nameof(afterModel)); }
            if (changedMethod is null)
            { throw new ArgumentNullException(nameof(changedMethod)); }
            if (changedTree is null)
            { throw new ArgumentNullException(nameof(changedTree)); }
            var originals = DeconstructionSites(before);
            var candidates = DeconstructionSites(after);
            return originals.Length == candidates.Length && originals.Select((_, i /* SPINT001: all values valid - Index addresses the equally sized candidate array. */) =>
                SameDeconstructionBinding(DeconstructionBinding(beforeModel, originals[i]), DeconstructionBinding(afterModel, candidates[i]), changedMethod, changedTree))
                .All(static matched /* SPINT001: all values valid - Every matched flag is a valid comparison outcome. */ => matched);
        }

        private bool SameDeconstructionBinding(DeconstructionInfo before, DeconstructionInfo after, MethodDeclarationSyntax changedMethod, SyntaxTree changedTree)
        {
            if (changedMethod is null)
            { throw new ArgumentNullException(nameof(changedMethod)); }
            if (changedTree is null)
            { throw new ArgumentNullException(nameof(changedTree)); }
            if (before.Method is not null && after.Method is not null && SameMethodDefinition(before.Method, currentMethod)
                && ImplementationMethod(after.Method).DeclaringSyntaxReferences.Any(reference =>
                {
                    if (reference is null)
                    { throw new ArgumentNullException(nameof(reference)); }
                    return reference.SyntaxTree == changedTree && reference.Span.Start == changedMethod.SpanStart;
                }))
            {
                if (!SameCallSignature(before.Method, after.Method))
                { return false; }
            }
            else if (ProtocolMember(before.Method) != ProtocolMember(after.Method))
            { return false; }
            if (before.Conversion.HasValue != after.Conversion.HasValue)
            { return false; }
            if (before.Conversion.HasValue && !SameProtocolConversion(before.Conversion.Value, after.Conversion!.Value))
            {
                // Generalizing an element type reclassifies its conversion to a
                // supertype target (typically object) as boxing. An implicit,
                // operator-free widening conversion preserves the assigned value.
                var original = before.Conversion.Value;
                var changed = after.Conversion.Value;
                if (!(changed.IsImplicit && changed.MethodSymbol is null && !changed.IsNumeric && !changed.IsUnboxing
                    && !changed.IsNullable && !changed.IsInlineArray && (original.IsIdentity || original.IsReference)))
                { return false; }
            }
            if (before.Nested.IsDefault || after.Nested.IsDefault)
            { return before.Nested.IsDefault && after.Nested.IsDefault; }
            if (before.Nested.Length != after.Nested.Length)
            { return false; }
            return before.Nested.Select((_, i /* SPINT001: all values valid - Index addresses the equally sized nested array. */) =>
                SameDeconstructionBinding(before.Nested[i], after.Nested[i], changedMethod, changedTree))
                .All(static matched /* SPINT001: all values valid - Every matched flag is a valid comparison outcome. */ => matched);
        }
    }
}
