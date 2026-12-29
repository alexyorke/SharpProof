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
                Parent: IConversionOperation { Type: INamedTypeSymbol expression, OperatorMethod: null } conversion
            } function ||
            expression.Locations.Any(static location => location.IsInSource) ||
            !SymbolEqualityComparer.Default.Equals(expression.OriginalDefinition, model.Compilation.GetTypeByMetadataName("System.Linq.Expressions.Expression`1")) ||
            expression.TypeArguments.Length != 1 || expression.TypeArguments[0] is not INamedTypeSymbol { DelegateInvokeMethod: { } invoke } ||
            invoke.RefKind != RefKind.None || invoke.ReturnsVoid != function.Symbol.ReturnsVoid ||
            !invoke.ReturnsVoid && (!SupportedType(invoke.ReturnType) ||
                !SymbolEqualityComparer.Default.Equals(invoke.ReturnType, function.Symbol.ReturnType)) ||
            invoke.Parameters.Length != function.Symbol.Parameters.Length)
        { return null; }
        var operations = function.Body.Operations;
        IOperation? value = null;
        if (!invoke.ReturnsVoid)
        {
            if (operations.Length == 1 && operations[0] is IReturnOperation { ReturnedValue: { } returned })
            { value = returned; }
        }
        else if (operations.Length == 1 && operations[0] is IExpressionStatementOperation { Operation: { } single })
        { value = single; }
        else if (operations.Length == 2 && operations[0] is IExpressionStatementOperation { Operation: { } statement } &&
            operations[1] is IReturnOperation { ReturnedValue: null })
        { value = statement; }
        if (value == null)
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
            if (IsInsideNameOf(operation, value) ||
                operation is ILiteralOperation { Type: null, ConstantValue: { HasValue: true, Value: null } } ||
                operation is IArgumentOperation
                {
                    Parent: IInvocationOperation or IObjectCreationOperation or IPropertyReferenceOperation,
                    ArgumentKind: ArgumentKind.Explicit or ArgumentKind.DefaultValue or ArgumentKind.ParamArray,
                    Parameter.RefKind: RefKind.None
                } ||
                operation is IArrayInitializerOperation { Parent: IArrayCreationOperation })
            { continue; }
            var rootVoid = invoke.ReturnsVoid && ReferenceEquals(operation, value) &&
                operation.Type?.SpecialType == SpecialType.System_Void;
            if (!rootVoid && !SupportedType(operation.Type) || !IsProjection(operation, function.Symbol))
            { return null; }
        }
        return conversion;

        static bool IsInsideNameOf(IOperation current, IOperation root)
        {
            for (var parent = current.Parent; parent != null && !ReferenceEquals(parent, root); parent = parent.Parent)
            {
                if (parent is INameOfOperation)
                { return true; }
            }
            return ReferenceEquals(current.Parent, root) && root is INameOfOperation;
        }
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
            IFieldReferenceOperation { Instance: not null, Field.IsStatic: false } field =>
                CSharpOperationSemantics.IsSupportedFieldRead(field.Field),
            IFieldReferenceOperation { Instance: null, Field.IsStatic: true } staticField =>
                staticField.Field.HasConstantValue ||
                staticField.Field.Locations.Any(static location => location.IsInMetadata) &&
                    CSharpOperationSemantics.IsStaticFieldReadAfterInitialization(staticField.Field),
            IPropertyReferenceOperation { Instance: not null, Property.IsStatic: false } property =>
                property.Arguments.IsEmpty && (CSharpOperationSemantics.GetterField(property.Property) != null ||
                    CSharpOperationSemantics.IsLength(property) || property.Property.ContainingType.IsAnonymousType) ||
                property.Property.GetMethod is { RefKind: RefKind.None } getter &&
                    getter.Locations.Any(static location => location.IsInMetadata),
            IPropertyReferenceOperation { Instance: null, Property.IsStatic: true, Arguments.IsEmpty: true } staticProperty =>
                staticProperty.Property.GetMethod is { RefKind: RefKind.None } getter &&
                getter.Locations.Any(static location => location.IsInMetadata),
            IAnonymousObjectCreationOperation => true,
            IObjectCreationOperation { Constructor: { } constructor } =>
                constructor.IsImplicitlyDeclared || constructor.Locations.Any(static location => location.IsInMetadata),
            IInvocationOperation { TargetMethod: { MethodKind: MethodKind.Ordinary, RefKind: RefKind.None } method } =>
                method.Locations.Any(static location => location.IsInMetadata),
            IObjectOrCollectionInitializerOperation { Parent: IObjectCreationOperation } => true,
            ISimpleAssignmentOperation { IsRef: false, Parent: IAnonymousObjectCreationOperation or IObjectOrCollectionInitializerOperation } => true,
            IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ImplicitReceiver } => true,
            IConditionalOperation { IsRef: false, WhenFalse: not null } => true,
            ICoalesceOperation { ValueConversion.IsUserDefined: false } => true,
            IDefaultValueOperation => true,
            ITypeOfOperation => true,
            IIsTypeOperation => true,
            INameOfOperation => true,
            IArrayCreationOperation { DimensionSizes.Length: 1 } => true,
            IArrayElementReferenceOperation => true,
            IConversionOperation { OperatorMethod: null, Conversion: { Exists: true, IsUserDefined: false } } => true,
            IConversionOperation { OperatorMethod: { } op } => op.Locations.Any(static location => location.IsInMetadata),
            IBinaryOperation binary =>
                (!binary.IsLifted || binary.OperatorKind is BinaryOperatorKind.Equals or BinaryOperatorKind.NotEquals) &&
                (binary.OperatorMethod == null || binary.OperatorMethod.Locations.Any(static location => location.IsInMetadata)) &&
                CSharpOperationSemantics.TryGetBinary(binary.OperatorKind, out _),
            IUnaryOperation { IsLifted: false } unary =>
                (unary.OperatorMethod == null || unary.OperatorMethod.Locations.Any(static location => location.IsInMetadata)) &&
                CSharpOperationSemantics.TryGetUnary(unary.OperatorKind, out _),
            _ => false
        };
    }
}
