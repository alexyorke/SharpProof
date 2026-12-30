namespace SharpProof.Frontend;

internal sealed partial class RoslynTotalProgramLowerer
{
    // A nested read-only cache may have initialized its outer type while
    // evaluating the factory arguments. Require the outer storage read on
    // every normal path through the factory before the cache can be observed.
    private bool ReadsOuterStorageThroughCache(IPropertySymbol property)
    {
        var owner = property.ContainingType;
        if (_context.Compilation is not { } compilation || owner.IsGenericType ||
            _calls?.CanTakeLeadingInitializer(owner) != true ||
            property is not { IsStatic: true, RefKind: RefKind.None, GetMethod: { DeclaringSyntaxReferences.Length: 1 } getter } ||
            CSharpOperationSemantics.ReturnedExpression(getter.DeclaringSyntaxReferences[0].GetSyntax(_cancellationToken)) is not { } returned ||
            !compilation.ContainsSyntaxTree(returned.SyntaxTree))
        { return false; }
        var model = Host.CompilationModelProvider.GetSemanticModel(compilation, returned.SyntaxTree);
        if (model.GetOperation(returned, _cancellationToken) is not IPropertyReferenceOperation { Property: var cache } ||
            !SymbolEqualityComparer.Default.Equals(cache.ContainingType.ContainingType, owner) ||
            !cache.ContainingType.IsStatic || _calls.CanTakeLeadingInitializer(cache.ContainingType) != true ||
            !IsReadOnlyStorage(cache) || cache.DeclaringSyntaxReferences.Length != 1 ||
            cache.DeclaringSyntaxReferences[0].GetSyntax(_cancellationToken) is not Microsoft.CodeAnalysis.CSharp.Syntax.PropertyDeclarationSyntax
            {
                Initializer: { } initializer
            } || !compilation.ContainsSyntaxTree(initializer.SyntaxTree))
        { return false; }

        model = Host.CompilationModelProvider.GetSemanticModel(compilation, initializer.SyntaxTree);
        if (model.GetOperation(initializer, _cancellationToken) is not IPropertyInitializerOperation
            {
                Value: IInvocationOperation { TargetMethod: var factory } creation
            } ||
            !SymbolEqualityComparer.Default.Equals(factory.ContainingType, owner) ||
            factory is not { IsStatic: true, IsAsync: false, IsGenericMethod: false, MethodKind: MethodKind.Ordinary,
                DeclaringSyntaxReferences.Length: 1 } || CSharpOperationSemantics.HasSynchronizedEntry(factory) ||
            _emission?.IsElided(creation) != false ||
            factory.DeclaringSyntaxReferences[0].GetSyntax(_cancellationToken) is not Microsoft.CodeAnalysis.CSharp.Syntax.MethodDeclarationSyntax
            {
                ExpressionBody.Expression: { } expression
            } || !compilation.ContainsSyntaxTree(expression.SyntaxTree))
        { return false; }

        model = Host.CompilationModelProvider.GetSemanticModel(compilation, expression.SyntaxTree);
        return model.GetOperation(expression, _cancellationToken) is IInvocationOperation call &&
            _emission?.IsElided(call) == false && call.Arguments.Any(argument =>
                argument.Parameter?.RefKind == RefKind.None && argument.InConversion.IsIdentity &&
                argument.Value is IPropertyReferenceOperation { Property: var storage } &&
                SymbolEqualityComparer.Default.Equals(storage.ContainingType, owner) && IsReadOnlyStorage(storage));

        static bool IsReadOnlyStorage(IPropertySymbol property) =>
            CSharpOperationSemantics.StaticGetOnlyAutoPropertyField(property) is { IsReadOnly: true } field &&
            CSharpOperationSemantics.IsStaticFieldReadAfterInitialization(field);
    }

    // A beforefieldinit constructor may run before any earlier observation.
    // Only consider a straight-line prefix ending at a mandatory field read.
    private void PlanFieldInitialization(ControlFlowGraph graph, IrBlockId entry)
    {
        if (_calls?.UnknownInitializerCalls != true || !_expressions.AllowOpaqueCalls || !IsRootBody() ||
            _context.Target is not { MethodKind: MethodKind.Ordinary, IsAsync: false, RefKind: RefKind.None } ||
            CSharpOperationSemantics.HasSynchronizedEntry(_context.Target) || _initializedCallOwner != null ||
            graph.Blocks[0].FallThroughSuccessor is not { FinallyRegions.IsEmpty: true, Destination: { Predecessors.Length: 1 } first } ||
            !IsUnprotectedRegion(first.EnclosingRegion))
        { return; }

        HashSet<IOperation>? observations = null;
        var valuePrefix = false;
        for (var i = 0; i <= first.Operations.Length; i++)
        {
            SpendRegion();
            var operation = i == first.Operations.Length ? first.BranchValue : first.Operations[i];
            if (operation == null)
            { break; }
            if (operation is IExpressionStatementOperation statement)
            { operation = statement.Operation; }
            if (_context.IsSpecificationOperation(operation))
            { continue; }
            if (operation is ISimpleAssignmentOperation
                {
                    IsRef: false, Target: ILocalReferenceOperation { Local.RefKind: RefKind.None }
                } assignment)
            { operation = assignment.Value; }
            if (IsEntryInput(operation))
            { continue; }

            if (operation is IObjectCreationOperation { Type: { TypeKind: TypeKind.Struct, IsReadOnly: true } } creation &&
                (observations == null || valuePrefix))
            {
                var preceding = observations ?? [];
                if (i == first.Operations.Length)
                {
                    PlanValueArguments(creation, preceding, entry);
                    return;
                }
                if (!IsValuePrefix(creation, preceding, 0))
                { return; }
                observations = preceding;
                valuePrefix = true;
                continue;
            }
            if (valuePrefix)
            { return; }
            if (SingleObservation(operation))
            { (observations ??= []).Add(operation); continue; }
            // In a left-associative chain, the first observation and the read
            // can both occur in the innermost binary expression.
            while (operation is IBinaryOperation
                {
                    OperatorMethod: null, OperatorKind: not (BinaryOperatorKind.ConditionalAnd or BinaryOperatorKind.ConditionalOr)
                } binary)
            {
                SpendRegion();
                if (SingleObservation(binary.LeftOperand))
                {
                    (observations ??= []).Add(binary.LeftOperand);
                    operation = binary.RightOperand;
                    break;
                }
                if (binary.LeftOperand is not IBinaryOperation || IsEntryInput(binary.LeftOperand))
                { break; }
                operation = binary.LeftOperand;
            }
            if (observations != null && LeadingInitialization(operation) is IMemberReferenceOperation read &&
                read != _expressions.LeadingInitialization)
            { _expressions.PlanFieldInitialization(read, observations, entry); }
            break;
        }
    }

    private IMethodSymbol? _valuePrefixHelper;

    private bool PlanValueArguments(IObjectCreationOperation creation, HashSet<IOperation> observations, IrBlockId entry)
    {
        foreach (var argument in creation.Arguments)
        {
            if (argument.Parameter?.RefKind != RefKind.None || !argument.InConversion.IsIdentity)
            { return false; }
            if (argument.Value is IPropertyReferenceOperation
                {
                    Property: { IsStatic: true, ContainingType.TypeKind: TypeKind.Class },
                    Arguments.IsEmpty: true
                } property && property != _expressions.LeadingInitialization)
            {
                _expressions.PlanFieldInitialization(property, observations, entry, _valuePrefixHelper);
                return true;
            }
            if (!IsValuePrefix(argument.Value, observations, 0))
            { return false; }
        }
        return false;
    }

    private bool IsValuePrefix(IOperation value, HashSet<IOperation> observations, int depth)
    {
        if (depth > 8)
        { return false; }
        if (IsEntryInput(value))
        { return true; }
        if (value is IFieldReferenceOperation
            {
                Field: { IsStatic: false, IsReadOnly: true, RefKind: RefKind.None, ContainingType.IsValueType: true },
                Instance: { } receiver
            })
        {
            // Even a readonly field may be read through a struct receiver
            // backed by caller storage. Preserve that observation.
            return IsValuePrefix(receiver, observations, depth + 1) && observations.Add(value);
        }
        if (value is IPropertyReferenceOperation { Instance: { } instance, Arguments.IsEmpty: true } property &&
            CSharpOperationSemantics.GetterField(property.Property) is { IsStatic: false, IsReadOnly: true, ContainingType.IsValueType: true })
        { return IsValuePrefix(instance, observations, depth + 1) && observations.Add(value); }
        if (value is not IObjectCreationOperation
            {
                Initializer: null, Type: INamedTypeSymbol { TypeKind: TypeKind.Struct, IsReadOnly: true, StaticConstructors.IsEmpty: true } type,
                Constructor: { DeclaringSyntaxReferences.Length: 1 } constructor
            } creation || _context.Compilation is not { } compilation ||
            !SymbolEqualityComparer.Default.Equals(type.ContainingAssembly, compilation.Assembly) ||
            !CSharpOperationSemantics.IsModeledStruct(type) || CSharpOperationSemantics.HasSynchronizedEntry(constructor) ||
            CSharpOperationSemantics.HasInstanceMemberInitializer(type, _cancellationToken) ||
            creation.Arguments.Any(argument => argument.Parameter?.RefKind != RefKind.None || !argument.InConversion.IsIdentity ||
                !IsValuePrefix(argument.Value, observations, depth + 1)))
        { return false; }

        var syntax = constructor.DeclaringSyntaxReferences[0].GetSyntax(_cancellationToken);
        var model = Host.CompilationModelProvider.GetSemanticModel(compilation, syntax.SyntaxTree);
        if (model.GetOperation(syntax, _cancellationToken) is not IConstructorBodyOperation { Initializer: null, BlockBody: { } body })
        { return false; }
        foreach (var operation in body.Operations)
        {
            if (operation is IExpressionStatementOperation { Operation: IInvocationOperation call } &&
                _emission?.IsInvocationElided(call) == true)
            { continue; }
            if (operation is not IExpressionStatementOperation
                {
                    Operation: ISimpleAssignmentOperation
                    {
                        IsRef: false, Target: IFieldReferenceOperation
                        {
                            Field: { IsStatic: false, IsReadOnly: true, RefKind: RefKind.None },
                            Instance: IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance }
                        },
                        Value: var assigned
                    }
                })
            { return false; }
            if (IsEntryInput(assigned))
            { continue; }

            // A field initialized by one helper can still be a single
            // observation. Verify that lowering actually retains it as an
            // opaque call before admitting the later property read.
            if (_valuePrefixHelper != null || assigned is not IInvocationOperation
                {
                    Instance: null, TargetMethod: { IsStatic: true, MethodKind: MethodKind.Ordinary, RefKind: RefKind.None } helper
                } invocation || FirstObservedInput(invocation) != null ||
                _calls?.HasNoPreconditions(_context, helper) != true)
            { return false; }
            _valuePrefixHelper = helper;
            observations.Add(creation);
        }
        return true;
    }

    private bool SingleObservation(IOperation operation)
    {
        return operation switch
        {
            IArrayElementReferenceOperation element when IsEntryInput(element.ArrayReference) =>
                element.Indices.All(static index => IsEntryInput(index)),
            IFieldReferenceOperation field when CSharpOperationSemantics.IsSupportedFieldRead(field.Field) =>
                field.Instance == null || IsEntryInput(field.Instance),
            IPropertyReferenceOperation { Property.IsStatic: true, Property.GetMethod: { } getter, Arguments.IsEmpty: true } =>
                getter.DeclaringSyntaxReferences.IsEmpty && getter.RefKind == RefKind.None,
            IInvocationOperation { TargetMethod: { IsStatic: true, MethodKind: MethodKind.Ordinary } method } invocation =>
                method.DeclaringSyntaxReferences.IsEmpty && method.RefKind == RefKind.None &&
                _emission?.IsInvocationElided(invocation) == false && FirstObservedInput(invocation) == null,
            _ => false
        };
    }
}
