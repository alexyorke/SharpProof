using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

namespace SharpProof.HmInference;

public static partial class Inference
{
    private sealed partial class Session
    {
        private bool skipWrappedNullableProbe;
        // A generic [MaybeNull] read can store a default value even when the
        // original value-type instantiation has no nullable flow state. Discover
        // the storage annotation before inferring the body, just as for a default
        // literal. The ordinary call binding still relates the source to the slot.
        private HmType? IndirectNullableStoredValue(ExpressionSyntax source, ITypeSymbol target)
        {
            if (source is null)
            { throw new ArgumentNullException(nameof(source)); }
            if (target is null)
            { throw new ArgumentNullException(nameof(target)); }
            while (source is ParenthesizedExpressionSyntax parentheses)
            { source = parentheses.Expression; }
            if (target is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T }
                || !model.ClassifyConversion(source, target).IsIdentity)
            { return null; }
            ITypeSymbol? declaredType;
            var attributes = new List<AttributeData>();
            IEnumerable<IArgumentOperation>? arguments = null;
            Dictionary<int, HmType>? argumentValues = null;
            IInvocationOperation? relationalCall = null;
            var preferNotNull = false;
            switch (model.GetOperation(source, cancellationToken))
            {
                case IInvocationOperation invocation:
                    declaredType = invocation.TargetMethod.OriginalDefinition.ReturnType;
                    attributes.AddRange(invocation.TargetMethod.GetReturnTypeAttributes());
                    arguments = invocation.Arguments;
                    relationalCall = invocation;
                    var guaranteed = new Dictionary<int, HmType>();
                    foreach (var argument in invocation.Arguments)
                    {
                        if (argument.Parameter is not { } parameter)
                        { continue; }
                        var created = argument.Value;
                        if (created is IConversionOperation conversion && !conversion.Conversion.IsUserDefined
                            && (conversion.Conversion.IsReference || conversion.Conversion.IsIdentity))
                        { created = conversion.Operand; }
                        if ((created is IObjectCreationOperation or IArrayCreationOperation)
                            && created.Type is { IsReferenceType: true } type)
                        { guaranteed[parameter.Ordinal] = CSharpTypes.Rigid(type); }
                        else if (created.ConstantValue.HasValue && created.ConstantValue.Value is not null
                            && created.Type is { } constantType)
                        { guaranteed[parameter.Ordinal] = CSharpTypes.Rigid(constantType); }
                    }
                    if (guaranteed.Count != 0)
                    { argumentValues = guaranteed; }
                    break;
                case IPropertyReferenceOperation property:
                    declaredType = property.Property.OriginalDefinition.Type;
                    preferNotNull = true;
                    var propertyFlowContract = false;
                    foreach (var attribute in property.Property.GetAttributes())
                    {
                        if (attribute is null)
                        { throw new InvalidOperationException("Unexpected null property attribute."); }
                        var name = attribute.AttributeClass?.ToDisplayString();
                        if (name == "System.Diagnostics.CodeAnalysis.NotNullIfNotNullAttribute")
                        { continue; }
                        propertyFlowContract |= name is "System.Diagnostics.CodeAnalysis.MaybeNullAttribute"
                            or "System.Diagnostics.CodeAnalysis.NotNullAttribute";
                        attributes.Add(attribute);
                    }
                    // A source property's flow contract takes precedence over
                    // attributes on its getter return, matching normal reads.
                    if (!propertyFlowContract && property.Property.GetMethod is { } getter)
                    { attributes.AddRange(getter.GetReturnTypeAttributes()); }
                    break;
                case IFieldReferenceOperation field:
                    declaredType = field.Field.OriginalDefinition.Type;
                    attributes.AddRange(field.Field.GetAttributes());
                    break;
                default:
                    return null;
            }
            if (declaredType is not ITypeParameterSymbol
                { HasValueTypeConstraint: false, HasUnmanagedTypeConstraint: false })
            { return null; }
            var value = CSharpTypes.Erase(target);
            if (relationalCall is not null)
            {
                // Reuse already bound argument shapes for relational return
                // contracts. A return T guarded by the same T input can remain
                // a bare variable; an annotated input still carries its mark.
                var mapped = new Dictionary<int, HmType>();
                if (argumentValues is not null)
                {
                    foreach (var entry in argumentValues)
                    { mapped.Add(entry.Key, entry.Value); }
                }
                foreach (var attribute in attributes)
                {
                    if (attribute is null)
                    { throw new InvalidOperationException("Unexpected null return attribute."); }
                    if (attribute.AttributeClass?.ToDisplayString() != "System.Diagnostics.CodeAnalysis.NotNullIfNotNullAttribute"
                        || attribute.ConstructorArguments.Length != 1
                        || attribute.ConstructorArguments[0].Value is not string guardName)
                    { continue; }
                    foreach (var argument in relationalCall.Arguments)
                    {
                        var syntax = argument.Syntax as ArgumentSyntax
                            ?? argument.Syntax.Ancestors().OfType<ArgumentSyntax>().FirstOrDefault();
                        if (argument.Parameter is not { } parameter || parameter.Name != guardName
                            || syntax is null)
                        { continue; }
                        var expression = StorageExpression(syntax.Expression);
                        if (expression is PostfixUnaryExpressionSyntax suppression
                            && suppression.IsKind(SyntaxKind.SuppressNullableWarningExpression))
                        { expression = StorageExpression(suppression.Operand); }
                        if (expression is not IdentifierNameSyntax identifier
                            || model.GetSymbolInfo(identifier, cancellationToken).Symbol is not { } symbol
                            || !environment.TryGetValue(symbol, out var actual)
                            || defaultStores?.ContainsKey(symbol) == true)
                        { continue; }
                        if (nullableReadFlow.TryGetValue(identifier.Span, out var flow)
                            && flow == NullableFlowState.MaybeNull
                            && model.GetTypeInfo(identifier, cancellationToken).Type is { } readType)
                        { actual = ApplyMaybeNullContract(readType, actual); }
                        mapped[parameter.Ordinal] = actual;
                        if (SymbolEqualityComparer.Default.Equals(parameter.OriginalDefinition.Type, declaredType))
                        { value = actual; }
                    }
                }
                if (mapped.Count != 0)
                { argumentValues = mapped; }
            }
            if (declaredType.NullableAnnotation == NullableAnnotation.Annotated)
            { value = ApplyMaybeNullContract(target, value); }
            value = ApplyNullabilityContract(target, value, attributes, forStorage: false,
                arguments: arguments, argumentValues: argumentValues, preferNotNull: preferNotNull,
                allowBareRelational: true);
            return HasDefaultValueAnnotation(value) ? value : WrappedNullableStoredValue(source, target);
        }

        // A nullable-producing call can flow through a generic wrapper whose
        // own return has no annotation (for example Pass(Maybe(fill))). Bind
        // that call with the ordinary argument binder in an isolated session
        // before the ref alias fixes its storage type to the original int.
        private HmType? WrappedNullableStoredValue(ExpressionSyntax source, ITypeSymbol target)
        {
            if (source is null)
            { throw new ArgumentNullException(nameof(source)); }
            if (target is null)
            { throw new ArgumentNullException(nameof(target)); }
            if (skipWrappedNullableProbe || source is not InvocationExpressionSyntax || currentMethod is null)
            { return null; }
            var parameters = currentMethod.Parameters.Select(parameter =>
            {
                if (parameter is null)
                { throw new ArgumentNullException(nameof(parameter)); }
                return CSharpTypes.Erase(parameter.Type);
            }).ToArray();
            var probe = new Session(model, cancellationToken, nullableCollectionInputs: nullableCollectionInputs,
                nullableInvocationResults: nullableInvocationResults, nullableReceiverInputs: nullableReceiverInputs,
                valueReceiverInputs: valueReceiverInputs)
            {
                currentMethod = currentMethod,
                currentFunction = HmType.Function(parameters, CSharpTypes.Erase(currentMethod.ReturnType)),
                skipWrappedNullableProbe = true,
                defaultStores = new(SymbolEqualityComparer.Default)
            };
            probe.SetAsyncReturn(currentMethod);
            for (var i = 0; i < parameters.Length; i++)
            {
                var parameter = currentMethod.Parameters[i];
                var input = ApplyInputNullability(parameter, parameters[i]);
                if (!ReferenceEquals(input.Root, parameters[i].Root)
                    && (parameter.Type.IsReferenceType || parameter.Type is ITypeParameterSymbol))
                { input = probe.ApplyMaybeNullContract(parameter.Type, input); }
                probe.environment.Add(parameter, input);
            }
            try
            {
                var resolving = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
                bool HasNullableRefOutput(SyntaxNode evaluated)
                {
                    if (evaluated is null)
                    { throw new ArgumentNullException(nameof(evaluated)); }
                    return evaluated.DescendantNodesAndSelf().OfType<ArgumentSyntax>().Any(argument =>
                    {
                        if (argument is null)
                        { throw new ArgumentNullException(nameof(argument)); }
                        return model.GetOperation(argument, cancellationToken) is IArgumentOperation operation
                            && operation.Parameter?.RefKind == RefKind.Ref
                            && operation.Parameter.GetAttributes().Any(attribute => attribute is not null
                                && attribute.AttributeClass?.ToDisplayString() == "System.Diagnostics.CodeAnalysis.MaybeNullAttribute")
                            && model.GetSymbolInfo(StorageExpression(argument.Expression), cancellationToken).Symbol is { } storage
                            && probe.environment.ContainsKey(storage);
                    });
                }
                void MarkNullableRefOutputs(SyntaxNode evaluated)
                {
                    if (evaluated is null)
                    { throw new ArgumentNullException(nameof(evaluated)); }
                    foreach (var argument in evaluated.DescendantNodesAndSelf().OfType<ArgumentSyntax>())
                    {
                        if (model.GetOperation(argument, cancellationToken) is not IArgumentOperation
                            { Parameter: { RefKind: RefKind.Ref } parameter }
                            || !parameter.GetAttributes().Any(attribute => attribute is not null
                                && attribute.AttributeClass?.ToDisplayString() == "System.Diagnostics.CodeAnalysis.MaybeNullAttribute")
                            || model.GetSymbolInfo(StorageExpression(argument.Expression), cancellationToken).Symbol is not { } storage
                            || !probe.environment.TryGetValue(storage, out var previous))
                        { continue; }
                        var declared = storage switch
                        {
                            ILocalSymbol local => local.Type,
                            IParameterSymbol input => input.Type,
                            _ => null
                        };
                        if (declared is null)
                        { continue; }
                        probe.environment[storage] = probe.ApplyMaybeNullContract(declared, previous);
                    }
                }
                HmType SnapshotExpression(ExpressionSyntax expression, int readAt)
                {
                    if (expression is null)
                    { throw new ArgumentNullException(nameof(expression)); }
                    if (readAt < 0)
                    { throw new ArgumentOutOfRangeException(nameof(readAt)); }
                    // A copied value keeps its assignment-time shape. Rebuild
                    // inputs at this expression's position, then restore any
                    // later local snapshot needed by the outer expression.
                    var saved = probe.environment.Where(entry => entry.Key is ILocalSymbol).ToArray();
                    foreach (var entry in saved)
                    { probe.environment.Remove(entry.Key); }
                    try
                    {
                        BindLocalInputs(expression, readAt);
                        return probe.Expression(expression);
                    }
                    finally
                    {
                        foreach (var local in probe.environment.Keys.OfType<ILocalSymbol>().ToArray())
                        { probe.environment.Remove(local); }
                        foreach (var entry in saved)
                        { probe.environment.Add(entry.Key, entry.Value); }
                    }
                }
                void BindLocalInputs(SyntaxNode expression, int readAt)
                {
                    if (expression is null)
                    { throw new ArgumentNullException(nameof(expression)); }
                    if (readAt < 0)
                    { throw new ArgumentOutOfRangeException(nameof(readAt)); }
                    foreach (var identifier in expression.DescendantNodesAndSelf().OfType<IdentifierNameSyntax>())
                    {
                        if (model.GetSymbolInfo(identifier, cancellationToken).Symbol is not ILocalSymbol local
                            || probe.environment.ContainsKey(local))
                        { continue; }
                        if (!resolving.Add(local))
                        { throw new InferenceException("Cyclic indirect wrapper input."); }
                        if (local.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax(cancellationToken)
                            is not VariableDeclaratorSyntax { Initializer: not null, Parent: VariableDeclarationSyntax declaration } variable)
                        { throw new InferenceException("Indirect wrapper input has no supported initializer."); }
                        var initializer = variable.Initializer.Value;
                        HmType initial;
                        if (!declaration.Type.IsVar)
                        { initial = CSharpTypes.Rigid(local.Type); }
                        else if (initializer is AnonymousFunctionExpressionSyntax)
                        {
                            // A callback reads captures when it is invoked.
                            // Retain effects already observed before this read.
                            BindLocalInputs(initializer, readAt);
                            initial = probe.Expression(initializer);
                        }
                        else
                        { initial = SnapshotExpression(initializer, initializer.SpanStart); }
                        probe.environment.Add(local, initial);
                        // Reconstruct only a straight-line snapshot. The normal
                        // expression binder handles each right-hand side; a
                        // branch/ref use is left to the body flow rather than
                        // replaying a stale nullable initializer.
                        var declarationStatement = variable.Ancestors().OfType<LocalDeclarationStatementSyntax>().FirstOrDefault();
                        var callStatement = declarationStatement?.Parent is BlockSyntax ownerBlock
                            ? ownerBlock.Statements.FirstOrDefault(statement =>
                            {
                                if (statement is null)
                                { throw new ArgumentNullException(nameof(statement)); }
                                return statement.Span.Contains(readAt);
                            }) : null;
                        if (declarationStatement?.Parent is not BlockSyntax block
                            || !ReferenceEquals(callStatement?.Parent, block))
                        { throw new InferenceException("Indirect wrapper local crosses a control-flow boundary."); }
                        var aliases = new HashSet<ISymbol>(SymbolEqualityComparer.Default) { local };
                        ExpressionSyntax BranchAssignment(StatementSyntax branch)
                        {
                            if (branch is null)
                            { throw new ArgumentNullException(nameof(branch)); }
                            if (branch is BlockSyntax { Statements.Count: 1 } nested)
                            { branch = nested.Statements[0]; }
                            if (branch is not ExpressionStatementSyntax
                                { Expression: AssignmentExpressionSyntax assignment }
                                || !assignment.IsKind(SyntaxKind.SimpleAssignmentExpression)
                                || !SymbolEqualityComparer.Default.Equals(
                                    model.GetSymbolInfo(StorageExpression(assignment.Left), cancellationToken).Symbol, local))
                            { throw new InferenceException("Indirect wrapper branch has unsupported write."); }
                            return assignment.Right;
                        }
                        foreach (var statement in block.Statements)
                        {
                            if (statement.SpanStart <= declarationStatement.SpanStart
                                || statement.SpanStart >= callStatement.SpanStart)
                            { continue; }
                            if (statement is LocalFunctionStatementSyntax)
                            { continue; }
                            var usesLocal = statement.DescendantNodesAndSelf().OfType<IdentifierNameSyntax>().Any(identifier =>
                            {
                                if (identifier is null)
                                { throw new ArgumentNullException(nameof(identifier)); }
                                return model.GetSymbolInfo(identifier, cancellationToken).Symbol is { } used
                                    && aliases.Contains(used);
                            });
                            if (statement is ExpressionStatementSyntax { Expression: InvocationExpressionSyntax localCall }
                                && model.GetSymbolInfo(localCall, cancellationToken).Symbol is IMethodSymbol
                                { MethodKind: MethodKind.LocalFunction } localMethod
                                && localMethod.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax(cancellationToken)
                                    is LocalFunctionStatementSyntax function
                                && function.ParameterList.Parameters.Count == 0
                                && function.Body is { Statements.Count: 1 } functionBody
                                && functionBody.Statements[0] is ExpressionStatementSyntax
                                { Expression: AssignmentExpressionSyntax localWrite }
                                && localWrite.IsKind(SyntaxKind.SimpleAssignmentExpression)
                                && SymbolEqualityComparer.Default.Equals(
                                    model.GetSymbolInfo(StorageExpression(localWrite.Left), cancellationToken).Symbol, local))
                            {
                                BindLocalInputs(localWrite.Right, localWrite.Right.SpanStart);
                                probe.environment[local] = probe.Expression(localWrite.Right);
                                continue;
                            }
                            if (!usesLocal && statement is ExpressionStatementSyntax expressionStatement
                                && (expressionStatement.Expression is InvocationExpressionSyntax
                                    || expressionStatement.Expression is AssignmentExpressionSyntax
                                    { Right: InvocationExpressionSyntax })
                                && HasNullableRefOutput(expressionStatement.Expression))
                            {
                                _ = probe.Expression(expressionStatement.Expression);
                                MarkNullableRefOutputs(expressionStatement.Expression);
                                continue;
                            }
                            if (!usesLocal)
                            { continue; }
                            if (statement is LocalDeclarationStatementSyntax { Declaration: { Variables.Count: 1 } referenceDeclaration }
                                && referenceDeclaration.Type is RefTypeSyntax
                                && referenceDeclaration.Variables[0].Initializer?.Value is RefExpressionSyntax reference
                                && model.GetSymbolInfo(StorageExpression(reference.Expression), cancellationToken).Symbol is { } owner
                                && aliases.Contains(owner)
                                && model.GetDeclaredSymbol(referenceDeclaration.Variables[0], cancellationToken) is ILocalSymbol alias)
                            {
                                probe.Declare(referenceDeclaration);
                                aliases.Add(alias);
                                continue;
                            }
                            if (statement is LocalDeclarationStatementSyntax { Declaration: { Variables.Count: 1 } copiedDeclaration }
                                && copiedDeclaration.Variables[0].Initializer?.Value is IdentifierNameSyntax copiedInput
                                && model.GetSymbolInfo(copiedInput, cancellationToken).Symbol is { } copiedOwner
                                && aliases.Contains(copiedOwner))
                            {
                                // A value copy preserves this owner's current
                                // shape and cannot write back to the owner.
                                // Bind the copy at its initializer position if
                                // it is read by the destination expression.
                                continue;
                            }
                            if (statement is LocalDeclarationStatementSyntax { Declaration: { Variables.Count: 1 } callbackDeclaration }
                                && callbackDeclaration.Variables[0].Initializer?.Value is AnonymousFunctionExpressionSyntax
                                && model.GetDeclaredSymbol(callbackDeclaration.Variables[0], cancellationToken) is ILocalSymbol callback
                                && !block.DescendantNodes().OfType<IdentifierNameSyntax>().Any(identifier =>
                                {
                                    if (identifier is null)
                                    { throw new ArgumentNullException(nameof(identifier)); }
                                    return identifier.SpanStart > statement.Span.End && identifier.SpanStart < source.SpanStart
                                        && SymbolEqualityComparer.Default.Equals(model.GetSymbolInfo(identifier, cancellationToken).Symbol, callback);
                                }))
                            {
                                // The lambda is formed but used only at the
                                // destination call. Bind it after reaching
                                // assignments so its captured read sees the
                                // value at invocation, not at creation.
                                continue;
                            }
                            if (statement is IfStatementSyntax conditional && aliases.Count == 1)
                            {
                                BindLocalInputs(conditional.Condition, conditional.Condition.SpanStart);
                                probe.BooleanCondition(conditional.Condition);
                                MarkNullableRefOutputs(conditional.Condition);
                                var before = probe.environment[local];
                                var branchEnvironment = probe.environment.ToArray();
                                var branchAssignments = probe.defaultAssignedStorages.ToArray();
                                void RestoreBranch()
                                {
                                    probe.environment.Clear();
                                    foreach (var entry in branchEnvironment)
                                    { probe.environment.Add(entry.Key, entry.Value); }
                                    probe.defaultAssignedStorages.Clear();
                                    probe.defaultAssignedStorages.UnionWith(branchAssignments);
                                }
                                HmType BranchValue(ExpressionSyntax expression)
                                {
                                    if (expression is null)
                                    { throw new ArgumentNullException(nameof(expression)); }
                                    RestoreBranch();
                                    BindLocalInputs(expression, expression.SpanStart);
                                    return probe.Expression(expression);
                                }
                                var yes = BranchAssignment(conditional.Statement);
                                var yesValue = BranchValue(yes);
                                var noValue = before;
                                if (conditional.Else is { } alternative)
                                {
                                    var no = BranchAssignment(alternative.Statement);
                                    noValue = BranchValue(no);
                                }
                                RestoreBranch();
                                probe.environment[local] = probe.MergeDefaultValues(yesValue, noValue);
                                continue;
                            }
                            if (statement is not ExpressionStatementSyntax
                                { Expression: AssignmentExpressionSyntax assignment }
                                || !assignment.IsKind(SyntaxKind.SimpleAssignmentExpression)
                                || model.GetSymbolInfo(StorageExpression(assignment.Left), cancellationToken).Symbol is not { } assigned
                                || !aliases.Contains(assigned) || assignment.Right is RefExpressionSyntax)
                            { throw new InferenceException("Indirect wrapper local has unsupported intervening flow."); }
                            BindLocalInputs(assignment.Right, assignment.Right.SpanStart);
                            if (SymbolEqualityComparer.Default.Equals(assigned, local))
                            { probe.environment[local] = probe.Expression(assignment.Right); }
                            else
                            { _ = probe.Expression(assignment); }
                        }
                        resolving.Remove(local);
                    }
                }
                if (source is InvocationExpressionSyntax outerCall)
                {
                    var deferred = outerCall.ArgumentList.Arguments.FirstOrDefault(argument =>
                    {
                        if (argument is null)
                        { throw new ArgumentNullException(nameof(argument)); }
                        return argument.Expression.DescendantNodesAndSelf().OfType<InvocationExpressionSyntax>().Any(call =>
                        {
                            if (call is null)
                            { throw new ArgumentNullException(nameof(call)); }
                            return model.GetSymbolInfo(call, cancellationToken).Symbol is IMethodSymbol called
                                && called.MethodKind == MethodKind.DelegateInvoke
                                && call.Expression is IdentifierNameSyntax callbackName
                                && model.GetSymbolInfo(callbackName, cancellationToken).Symbol is ILocalSymbol callback
                                && callback.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax(cancellationToken)
                                    is VariableDeclaratorSyntax { Initializer.Value: AnonymousFunctionExpressionSyntax };
                        });
                    });
                    if (deferred is not null)
                    {
                        foreach (var argument in outerCall.ArgumentList.Arguments)
                        {
                            if (ReferenceEquals(argument, deferred))
                            { break; }
                            BindLocalInputs(argument.Expression, argument.Expression.SpanStart);
                            MarkNullableRefOutputs(argument.Expression);
                        }
                    }
                }
                BindLocalInputs(source, source.SpanStart);
                var inferred = probe.Expression(source).Root;
                HmType? Transfer(HmType slot, HmType value, ITypeSymbol declared)
                {
                    if (slot is null)
                    { throw new ArgumentNullException(nameof(slot)); }
                    if (value is null)
                    { throw new ArgumentNullException(nameof(value)); }
                    if (declared is null)
                    { throw new ArgumentNullException(nameof(declared)); }
                    slot = slot.Root;
                    value = value.Root;
                    if (value.Name is CSharpTypes.NullableParameter or CSharpTypes.NullableReference
                        && probe.HasDefaultValueAnnotation(value))
                    {
                        var marked = ApplyMaybeNullContract(declared, slot);
                        return HasDefaultValueAnnotation(marked) ? marked : null;
                    }
                    if (slot.Name == CSharpTypes.NullableReference && value.Name != slot.Name)
                    {
                        // The discovery result carries newly found nullable
                        // leaves. The storage contract already carries its
                        // own outer reference annotation, if any.
                        return Transfer(slot.Arguments[0], value, declared);
                    }
                    if (slot.Name == CSharpTypes.NullableParameter && slot.Name != value.Name)
                    {
                        return Transfer(slot.Arguments[0], value, declared) is { } inside
                            ? slot.WithArguments(inside) : null;
                    }
                    if (slot.Name != value.Name || slot.Arguments.Length != value.Arguments.Length)
                    { return null; }
                    var children = slot.Arguments.ToArray();
                    var any = false;
                    for (var i = 0; i < children.Length; i++)
                    {
                        var childType = declared switch
                        {
                            IArrayTypeSymbol array when i == 0 => array.ElementType,
                            INamedTypeSymbol { IsTupleType: true } tuple when i < tuple.TupleElements.Length => tuple.TupleElements[i].Type,
                            INamedTypeSymbol nested when slot.NestedTypeName is not null && i == 0 => nested.ContainingType,
                            INamedTypeSymbol nested when slot.NestedTypeName is not null && i > 0 && i - 1 < nested.TypeArguments.Length => nested.TypeArguments[i - 1],
                            INamedTypeSymbol named when i < named.TypeArguments.Length => named.TypeArguments[i],
                            _ => null
                        };
                        if (childType is null || Transfer(children[i], value.Arguments[i], childType) is not { } marked)
                        { continue; }
                        children[i] = marked;
                        any = true;
                    }
                    return any ? slot.WithArguments(children) : null;
                }
                var translated = Transfer(CSharpTypes.Erase(target), inferred, target);
                return translated;
            }
            catch (InferenceException)
            { return null; }
        }

    }
}
