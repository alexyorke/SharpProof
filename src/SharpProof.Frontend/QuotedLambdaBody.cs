using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace SharpProof.Frontend;

// Inspect a quoted projection independently from the method building the tree.
// The owner emits an expression-tree operation. No part of the projection is
// invoked at construction, even when its input would be null or it would throw.
internal static class QuotedLambdaBody
{
    internal static IConversionOperation? Conversion(SemanticModel model,
        AnonymousFunctionExpressionSyntax lambda, CancellationToken cancellationToken)
    {
        if (lambda.Parent == null || SourceBodyGraphs.IsInExpressionTree(lambda.Parent, model, cancellationToken) ||
            model.GetOperation(lambda, cancellationToken) is not IAnonymousFunctionOperation
            {
                Parent: IConversionOperation { Type: INamedTypeSymbol expression, OperatorMethod: null } conversion,
                Body.Operations.Length: 1
            } function || function.Body.Operations[0] is not IReturnOperation { ReturnedValue: { } value } ||
            expression.Locations.Any(static location => location.IsInSource) ||
            !SymbolEqualityComparer.Default.Equals(expression.OriginalDefinition, model.Compilation.GetTypeByMetadataName("System.Linq.Expressions.Expression`1")) ||
            expression.TypeArguments.Length != 1 || expression.TypeArguments[0] is not INamedTypeSymbol { DelegateInvokeMethod: { } invoke } ||
            invoke.RefKind != RefKind.None || !SupportedType(invoke.ReturnType) ||
            !SymbolEqualityComparer.Default.Equals(invoke.ReturnType, function.Symbol.ReturnType) ||
            invoke.Parameters.Length != function.Symbol.Parameters.Length)
        { return null; }
        for (var i = 0; i < invoke.Parameters.Length; i++)
        {
            var parameter = invoke.Parameters[i];
            var input = function.Symbol.Parameters[i];
            if (parameter.RefKind != RefKind.None || input.RefKind != RefKind.None || !SupportedType(parameter.Type) ||
                !SymbolEqualityComparer.Default.Equals(parameter.Type, input.Type))
            { return null; }
        }
        foreach (var operation in value.DescendantsAndSelf())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (operation is ILiteralOperation { Type: null, ConstantValue: { HasValue: true, Value: null } } ||
                operation is IArgumentOperation { Parent: IInvocationOperation, ArgumentKind: ArgumentKind.Explicit, Parameter.RefKind: RefKind.None })
            { continue; }
            if (!SupportedType(operation.Type) || !IsProjection(operation, function.Symbol))
            { return null; }
        }
        return conversion;
    }

    private static bool SupportedType(ITypeSymbol? type)
    {
        return type is { IsRefLikeType: false } && CSharpOperationSemantics.IsValueDomain(type);
    }

    private static bool IsProjection(IOperation operation, IMethodSymbol function)
    {
        return operation switch
        {
            ILiteralOperation { ConstantValue.HasValue: true } => true,
            // BindStableInputs checks storage in the enclosing method before
            // an independent body can read it. Quoting a value never reads it.
            IParameterReferenceOperation { Parameter.RefKind: RefKind.None } reference =>
                SymbolEqualityComparer.Default.Equals(reference.Parameter.ContainingSymbol, function) ||
                SymbolEqualityComparer.Default.Equals(reference.Parameter.ContainingSymbol, function.ContainingSymbol),
            ILocalReferenceOperation { Local.RefKind: RefKind.None } local =>
                SymbolEqualityComparer.Default.Equals(local.Local.ContainingSymbol, function.ContainingSymbol),
            IFieldReferenceOperation { Instance: not null, Field.IsStatic: false } field => CSharpOperationSemantics.IsSupportedFieldRead(field.Field),
            IPropertyReferenceOperation { Instance: not null, Property.IsStatic: false, Arguments.IsEmpty: true } property =>
                CSharpOperationSemantics.GetterField(property.Property) != null || CSharpOperationSemantics.IsLength(property) ||
                property.Property.ContainingType.IsAnonymousType ||
                property.Property.GetMethod is { RefKind: RefKind.None } getter && getter.Locations.Any(static location => location.IsInMetadata),
            IAnonymousObjectCreationOperation => true,
            IObjectCreationOperation { Constructor: { } constructor, Arguments.IsEmpty: true } =>
                constructor.IsImplicitlyDeclared || constructor.Locations.Any(static location => location.IsInMetadata),
            IInvocationOperation { TargetMethod: { MethodKind: MethodKind.Ordinary, RefKind: RefKind.None } method } =>
                method.Locations.Any(static location => location.IsInMetadata),
            IObjectOrCollectionInitializerOperation { Parent: IObjectCreationOperation } => true,
            ISimpleAssignmentOperation { IsRef: false, Parent: IAnonymousObjectCreationOperation or IObjectOrCollectionInitializerOperation } => true,
            IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ImplicitReceiver } => true,
            IConditionalOperation { IsRef: false, WhenFalse: not null } => true,
            IConversionOperation { OperatorMethod: null, Conversion: { Exists: true, IsUserDefined: false } } => true,
            IBinaryOperation { IsLifted: false } binary =>
                (binary.OperatorMethod == null || binary.OperatorMethod.Locations.Any(static location => location.IsInMetadata)) &&
                CSharpOperationSemantics.TryGetBinary(binary.OperatorKind, out _),
            IUnaryOperation { OperatorMethod: null, IsLifted: false } unary => CSharpOperationSemantics.TryGetUnary(unary.OperatorKind, out _),
            _ => false
        };
    }
}
