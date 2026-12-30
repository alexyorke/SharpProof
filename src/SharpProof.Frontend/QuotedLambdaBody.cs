using Microsoft.CodeAnalysis.CSharp.Syntax;
using SharpProof.Frontend.Host;

namespace SharpProof.Frontend;

// Inspect a quoted projection independently from the method building the tree.
// The owner emits an expression-tree operation. No part of the projection is
// invoked at construction, even when its input would be null or it would throw.
internal static class QuotedLambdaBody
{
    internal static IConversionOperation? Conversion(SemanticModel model,
        AnonymousFunctionExpressionSyntax lambda, CancellationToken cancellationToken)
    {
        if (lambda.Parent == null || model.GetOperation(lambda, cancellationToken) is not IAnonymousFunctionOperation function ||
            function.Parent is not IConversionOperation conversion)
        { return null; }
        var expressionType = model.Compilation.GetTypeByMetadataName("System.Linq.Expressions.Expression`1");
        if (expressionType == null || Body(function, expressionType) is not { } value)
        { return null; }
        // A nested lambda is independently analyzable only when it has its own
        // expression conversion. The enclosing projection constructs that quote.
        var pending = new Stack<(IOperation? Operation, IMethodSymbol Scope)>();
        var sourceBodies = new Dictionary<IMethodSymbol, bool>(SymbolEqualityComparer.Default);
        pending.Push((value, function.Symbol));
        while (pending.Count != 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (operation, scope) = pending.Pop();
            if (operation == null)
            {
                sourceBodies[scope] = true;
                continue;
            }
            if (operation is IAnonymousFunctionOperation nested)
            {
                if (Body(nested, expressionType) is not { } nestedValue)
                { return null; }
                pending.Push((nestedValue, nested.Symbol));
                continue;
            }
            if (operation is not (ILiteralOperation { Type: null, ConstantValue: { HasValue: true, Value: null } } or
                IArgumentOperation
                {
                    Parent: IInvocationOperation or IObjectCreationOperation or IPropertyReferenceOperation,
                    ArgumentKind: ArgumentKind.Explicit or ArgumentKind.DefaultValue or ArgumentKind.ParamArray,
                    Parameter.RefKind: RefKind.None
                } or IArrayInitializerOperation { Parent: IArrayCreationOperation } or IMemberInitializerOperation
                {
                    Parent: IObjectOrCollectionInitializerOperation,
                    InitializedMember: IFieldReferenceOperation or IPropertyReferenceOperation,
                    InitializedMember.Type.IsReferenceType: true
                }) &&
                !(scope.MethodKind is MethodKind.Ordinary or MethodKind.PropertyGet && operation is
                    IBlockOperation or IReturnOperation { ReturnedValue: not null } or
                    IConditionalOperation { IsRef: false, Type: null } or
                    IVariableDeclarationGroupOperation or IVariableDeclarationOperation or
                    IVariableDeclaratorOperation { Symbol.RefKind: RefKind.None, Initializer: not null } or
                    IVariableInitializerOperation))
            {
                var rootVoid = scope.ReturnsVoid && operation.Parent is IExpressionStatementOperation &&
                    operation.Type?.SpecialType == SpecialType.System_Void;
                if (!rootVoid && !SupportedType(operation.Type) || !IsProjection(operation, scope, IncludeSourceBody))
                { return null; }
            }
            if (operation is not INameOfOperation)
            {
                foreach (var child in operation.ChildOperations)
                { pending.Push((child, scope)); }
            }
        }
        return conversion;

        bool IncludeSourceBody(IMethodSymbol target)
        {
            // Check the callee in its own scope. Its parameters are bound by
            // normal source-call lowering when the projection is invoked.
            var method = target.OriginalDefinition;
            if (sourceBodies.TryGetValue(method, out var complete))
            { return complete; }
            if (method.IsAbstract || method.IsVirtual || method.IsOverride || method.IsExtern || method.IsAsync ||
                method.ReturnsVoid || method.Parameters.Any(static parameter => parameter.RefKind != RefKind.None ||
                    !SupportedType(parameter.Type)) || method.DeclaringSyntaxReferences.Length != 1)
            { return false; }
            var reference = method.DeclaringSyntaxReferences[0];
            if (!model.Compilation.ContainsSyntaxTree(reference.SyntaxTree) ||
                reference.GetSyntax(cancellationToken) is not { } declaration || !SourceBodyGraphs.IsBodyDeclaration(declaration))
            { return false; }
            var body = CompilationModelProvider.GetSemanticModel(model.Compilation, reference.SyntaxTree)
                .GetOperation(declaration, cancellationToken);
            var block = body is IMethodBodyOperation methodBody ? methodBody.BlockBody ?? methodBody.ExpressionBody : body as IBlockOperation;
            if (block == null)
            { return false; }
            // Mark completion after the body. A call back into an unfinished
            // method is recursive, while another use of a checked method is safe.
            sourceBodies.Add(method, false);
            pending.Push((null, method));
            pending.Push((block, method));
            return true;
        }
    }

    private static IOperation? Body(IAnonymousFunctionOperation function, INamedTypeSymbol expressionType)
    {
        if (function.Parent is not IConversionOperation
            {
                Type: INamedTypeSymbol expression, OperatorMethod: null
            } ||
            expression.Locations.Any(static location => location.IsInSource) ||
            !SymbolEqualityComparer.Default.Equals(expression.OriginalDefinition, expressionType) ||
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
        return value;
    }

    private static bool SupportedType(ITypeSymbol? type)
    {
        return type is { IsRefLikeType: false } && CSharpOperationSemantics.IsValueDomain(type);
    }

    private static bool IsProjection(IOperation operation, IMethodSymbol function, Func<IMethodSymbol, bool> includeSourceBody)
    {
        return operation switch
        {
            ILiteralOperation { ConstantValue.HasValue: true } => true,
            // BindStableInputs checks storage in the enclosing method before
            // an independent body can read it. Quoting a value never reads it.
            IParameterReferenceOperation { Parameter.RefKind: RefKind.None } reference => InScope(reference.Parameter, function),
            ILocalReferenceOperation { Local.RefKind: RefKind.None } local => InScope(local.Local, function),
            // Bind the object at invocation and read the member from its current
            // storage. The field or property still has to pass its own checks.
            IInstanceReferenceOperation
            {
                ReferenceKind: InstanceReferenceKind.ContainingTypeInstance,
                Type.TypeKind: TypeKind.Class,
                Parent: IFieldReferenceOperation or IPropertyReferenceOperation
            } instance => instance.Syntax is not BaseExpressionSyntax,
            IFieldReferenceOperation { Instance: not null, Field.IsStatic: false } field =>
                CSharpOperationSemantics.IsSupportedFieldRead(field.Field) ||
                CSharpOperationSemantics.UnmodeledStructReadReceiver(field) != null,
            IFieldReferenceOperation { Instance: null, Field.IsStatic: true } staticField =>
                staticField.Field.HasConstantValue ||
                staticField.Field.Locations.Any(static location => location.IsInMetadata) &&
                    CSharpOperationSemantics.IsStaticFieldReadAfterInitialization(staticField.Field),
            IPropertyReferenceOperation { Instance: not null, Property.IsStatic: false } property =>
                property.Arguments.IsEmpty && (CSharpOperationSemantics.GetterField(property.Property) != null ||
                    CSharpOperationSemantics.IsLength(property) || property.Property.ContainingType.IsAnonymousType ||
                    CSharpOperationSemantics.UnmodeledStructReadReceiver(property) != null) ||
                property.Property.GetMethod is { RefKind: RefKind.None } getter &&
                    (getter.Locations.Any(static location => location.IsInMetadata) ||
                        property.Property.IsIndexer && !CSharpOperationSemantics.HasSynchronizedEntry(getter) && includeSourceBody(getter)),
            IPropertyReferenceOperation { Instance: null, Property.IsStatic: true, Arguments.IsEmpty: true } staticProperty =>
                staticProperty.Property.GetMethod is { RefKind: RefKind.None } getter &&
                getter.Locations.Any(static location => location.IsInMetadata),
            IAnonymousObjectCreationOperation => true,
            IObjectCreationOperation { Constructor: { } constructor } =>
                constructor.IsImplicitlyDeclared || constructor.Locations.Any(static location => location.IsInMetadata),
            IInvocationOperation { TargetMethod: { MethodKind: MethodKind.Ordinary, RefKind: RefKind.None } method } =>
                method.Locations.Any(static location => location.IsInMetadata) || includeSourceBody(method),
            IObjectOrCollectionInitializerOperation { Parent: IObjectCreationOperation or IMemberInitializerOperation } => true,
            ISimpleAssignmentOperation { IsRef: false, Parent: IAnonymousObjectCreationOperation or IObjectOrCollectionInitializerOperation } => true,
            IInvocationOperation
            {
                Instance: not null,
                TargetMethod: { MethodKind: MethodKind.DelegateInvoke, ContainingType.TypeKind: TypeKind.Delegate, RefKind: RefKind.None } invoke
            } => invoke.Parameters.All(static parameter => parameter.RefKind == RefKind.None && SupportedType(parameter.Type)),
            IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ImplicitReceiver } => true,
            IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance } instance =>
                function.MethodKind is MethodKind.Ordinary or MethodKind.PropertyGet && !function.IsStatic ||
                function.ContainingType.TypeKind == TypeKind.Class && IsSourceCallReceiver(instance),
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

    private static bool IsSourceCallReceiver(IOperation receiver)
    {
        // Follow only the alternatives that supply the receiver. Conditions
        // and arguments are checked independently as projection expressions.
        while (receiver.Parent is ICoalesceOperation or IConditionalOperation { IsRef: false })
        {
            if (receiver.Parent is IConditionalOperation conditional && conditional.Condition == receiver)
            { return false; }
            receiver = receiver.Parent;
        }
        return receiver.Parent is IInvocationOperation { TargetMethod: { IsStatic: false } target } invocation &&
            invocation.Instance == receiver && target.Locations.Any(static location => location.IsInSource);
    }

    private static bool InScope(ISymbol variable, IMethodSymbol function)
    {
        for (var scope = function; scope != null; scope = scope.ContainingSymbol as IMethodSymbol)
        {
            if (SymbolEqualityComparer.Default.Equals(variable.ContainingSymbol, scope))
            { return true; }
            if (scope.MethodKind != MethodKind.AnonymousFunction)
            { break; }
        }
        return false;
    }
}
