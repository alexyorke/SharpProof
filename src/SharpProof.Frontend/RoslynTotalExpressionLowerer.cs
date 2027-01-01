using System.Runtime.CompilerServices;

namespace SharpProof.Frontend;

internal readonly struct TotalBodyValue(IrTerm value, IrBlockId continuation,
    FrontendSubsetClassification classification, ImmutableArray<IrTerm> concatenationOperands = default)
{
    internal IrTerm Value { get; } = (value ?? throw new System.ArgumentNullException(nameof(value)));
    internal IrBlockId Continuation { get; } = (continuation.IsDefault ? throw new System.ArgumentOutOfRangeException(nameof(continuation)) : continuation);
    internal FrontendSubsetClassification Classification { get; } = classification;
    internal ImmutableArray<IrTerm> ConcatenationOperands { get; } = concatenationOperands;
}

internal sealed partial class RoslynTotalExpressionLowerer(TotalLoweringContext context,
    IrProgramBuilder? builder = null, IrBlockId exceptionalExit = default)
{
    private readonly TotalLoweringContext _context = ArgumentNullGuard.NotNull(context, nameof(context));
    private readonly IrFactory _factory = context.Factory;
    private readonly IrProgramBuilder? _builder = builder;
    private readonly IrBlockId _exceptionalExit = exceptionalExit;
    internal Func<IInvocationOperation, TotalParameterState, GuardedExpression?>? Intrinsic { get; init; }
    internal Func<IrExceptionKind, OperationId, IrBlockId>? ExceptionTarget { get; init; }
    internal Action? Spend { get; init; }
    internal TotalSourceCallSession? Calls { get; init; }

    internal Func<ITypeSymbol, (IMethodSymbol Method, TotalScalarCallModel Model)?>? PrepareEmptyArray { get; init; }
    internal Func<IInvocationOperation, IrBlockId, int, TotalBodyValue?>? SourceCall { get; init; }
    internal Func<INamedTypeSymbol, bool>? TypeInitializationFree { get; init; }
    internal Func<INamedTypeSymbol, IMethodSymbol?>? UnknownStaticInitializer { get; init; }
    internal IOperation? LeadingInitialization { get; set; }
    internal ImmutableArray<IOperation> GuardedInitializations { get; init; } = [];
    internal bool IsLeadingInitialization(IOperation operation)
    {
        return operation == LeadingInitialization || GuardedInitializations.Contains(operation);
    }

    internal IFieldSymbol? UnorderedInitializerReceiver { get; set; }
    private INamedTypeSymbol? _initializedAtEntry;
    internal INamedTypeSymbol? InitializedAtEntry
    {
        get => _initializedAtEntry;
        set => _initializedAtEntry = value;
    }
    internal bool IsDeferredInitialization(IOperation operation)
    { return _deferredRead is { } deferred && deferred.Read == operation; }
    private IrTerm? _implicitReceiver;
    internal bool AdmitsArrayWidening { get; init; } = true;

    internal Func<bool>? RootBody { get; init; }

    internal Func<bool>? InConstructionInitializer { get; init; }

    internal Func<bool>? InRootConstructionInitializer { get; init; }

    internal Func<IMethodSymbol, bool>? SourceCollectionConstruction { get; init; }

    internal Func<IMethodSymbol, INamedTypeSymbol, bool>? SourceCollectionBuilder { get; init; }

    private bool CanWidenArray(IConversionOperation upcast)
    {
        var enumerator = upcast.Parent is IInvocationOperation { IsImplicit: true, TargetMethod.Name: "GetEnumerator" };
        if (AdmitsArrayWidening)
        { return !enumerator || _context.AdmitsUnknownInitializerCalls; }
        if (!(_context.AdmitsAnonymousFunction && _context.Target.MethodKind == MethodKind.AnonymousFunction &&
            RootBody?.Invoke() == true && InConstructionInitializer?.Invoke() != true))
        { return false; }
        if (upcast.Operand is IParameterReferenceOperation)
        { return AllowOpaqueCalls || !enumerator; }
        return upcast.Operand is IArrayCreationOperation creation &&
            (enumerator
                ? upcast.Type?.SpecialType == SpecialType.System_Collections_IEnumerable &&
                    creation.Syntax.Parent is Microsoft.CodeAnalysis.CSharp.Syntax.ForEachStatementSyntax &&
                    creation.Type is IArrayTypeSymbol array && CSharpOperationSemantics.IsScalar(array.ElementType) &&
                    CSharpOperationSemantics.IsSupportedElementwiseArrayInitializer(creation)
                : upcast.Type is INamedTypeSymbol target && IsDirectArrayReturn(creation, target));
    }

    private static bool IsDirectArrayReturn(IArrayCreationOperation creation, INamedTypeSymbol target)
    {
        creation = RepositoryParameterGuard.NotNull(creation, nameof(creation));
        target = RepositoryParameterGuard.NotNull(target, nameof(target));
        if (creation.Syntax.Parent is not (Microsoft.CodeAnalysis.CSharp.Syntax.LambdaExpressionSyntax or
            Microsoft.CodeAnalysis.CSharp.Syntax.ReturnStatementSyntax))
        { return false; }
        if (target.OriginalDefinition.SpecialType == SpecialType.System_Collections_Generic_IEnumerable_T &&
            CSharpOperationSemantics.IsSupportedElementwiseArrayInitializer(creation))
        { return true; }
        return (target.OriginalDefinition.SpecialType == SpecialType.System_Collections_Generic_IEnumerable_T ||
                target.OriginalDefinition.SpecialType == SpecialType.System_Collections_Generic_IReadOnlyList_T &&
                    target.TypeArguments[0].SpecialType == SpecialType.System_String) &&
            creation.Type is IArrayTypeSymbol { ElementType.TypeKind: TypeKind.Class or TypeKind.Interface } array &&
            SymbolEqualityComparer.Default.Equals(array.ElementType, target.TypeArguments[0]) &&
            CSharpOperationSemantics.IsSupportedReferenceArrayInitializer(creation);
    }

    private bool IsDirectJaggedReturn(IConversionOperation conversion)
    {
        return AllowOpaqueCalls && RootBody?.Invoke() == true && InConstructionInitializer?.Invoke() != true &&
            conversion is
            {
                IsTryCast: false, OperatorMethod: null, Conversion: { IsReference: true, IsImplicit: true },
                Type: INamedTypeSymbol target,
                Operand: IArrayCreationOperation
                {
                    Type: IArrayTypeSymbol array, DimensionSizes.Length: 1,
                    Initializer: { } initializer
                } creation
            } && CSharpOperationSemantics.IsJaggedVector(array) &&
            SymbolEqualityComparer.Default.Equals(conversion.Type, _context.Target.ReturnType) &&
            (AdmitsArrayWidening && target.SpecialType == SpecialType.System_Collections_IEnumerable &&
                creation.Syntax.Parent is Microsoft.CodeAnalysis.CSharp.Syntax.ReturnStatementSyntax or
                    Microsoft.CodeAnalysis.CSharp.Syntax.ArrowExpressionClauseSyntax ||
                _context.AdmitsAnonymousFunction && _context.Target.MethodKind == MethodKind.AnonymousFunction &&
                target.OriginalDefinition.SpecialType == SpecialType.System_Collections_Generic_IEnumerable_T &&
                array.ElementType is IArrayTypeSymbol { ElementType.SpecialType: SpecialType.System_Byte } &&
                SymbolEqualityComparer.Default.Equals(target.TypeArguments[0], array.ElementType) &&
                creation.Syntax.Parent is Microsoft.CodeAnalysis.CSharp.Syntax.LambdaExpressionSyntax or
                    Microsoft.CodeAnalysis.CSharp.Syntax.ReturnStatementSyntax) &&
            creation.DimensionSizes[0].ConstantValue is { HasValue: true, Value: int length } &&
            length == initializer.ElementValues.Length && initializer.ElementValues.All(element =>
                SymbolEqualityComparer.Default.Equals(element.Type, array.ElementType));
    }

    private bool AdmitReferenceArray(IOperation array)
    {
        var sourceResult = _context.Target.IsStatic && _context.Target.MethodKind == MethodKind.Ordinary &&
            _context.IsJaggedResult(array.Type);
        if (RootBody?.Invoke() == false && !sourceResult || InConstructionInitializer?.Invoke() == true ||
            CSharpOperationSemantics.IsAdmittedArray(array.Type) && !_context.SupportsArray(array))
        { return false; }
        var parent = array.Parent;
        while (parent is IConversionOperation)
        { parent = parent.Parent; }
        return parent is not IArgumentOperation;
    }

    internal Func<IOperation, IMethodSymbol, ImmutableArray<IOperation>, IrBlockId, int, TotalBodyValue?>? SourceOperator { get; init; }
    internal Func<IOperation, IMethodSymbol, IOperation, Func<IrTerm, IrBlockId, TotalBodyValue>, IrBlockId, int, TotalBodyValue?>? SourceConvertedOperator { get; init; }

    internal Func<IFieldSymbol, InitializedValue?>? InitializedStatic { get; init; }

    internal Func<IFieldSymbol, bool>? ImmutableStatic { get; init; }

    internal Func<IPropertyReferenceOperation, IrBlockId, int, TotalBodyValue?>? SourceGetter { get; init; }
    internal Func<IObjectCreationOperation, IrBlockId, int, TotalBodyValue?>? SourceConstruction { get; init; }
    internal Func<IOperation, IPropertyReferenceOperation, IOperation, IrBlockId, int, TotalBodyValue?>? SourceSetter { get; init; }

    internal bool FreshReceiver { get; init; }

    internal bool AllowObjectWidening { get; init; }
    internal bool AllowOpaqueCalls { get; init; }
    internal bool CompactIr { get; init; }
    internal bool ShadowCallSkeleton { get; init; }
    internal RootParameterClosurePlan? RootClosure { get; init; }
    internal IrTerm? RootClosureFrame { get; init; }
    internal ImmutableArray<IrMemberId> RootClosureFields { get; init; } = [];

    internal bool ApproximateElementReads { get; init; }
    internal bool PinElementReads { get; init; }
    internal Func<IMethodSymbol, bool>? DelegateBinding { get; init; }

    internal Func<IMethodSymbol, IrOpaqueCallEffects?>? OpaqueEffects { get; init; }

    internal Func<IMethodSymbol, TotalLoweringContext?>? MetadataCallee { get; init; }
    internal Func<IMethodSymbol, TotalLoweringContext, bool>? HasNoPreconditions { get; init; }
    internal Func<ImmutableArray<IArgumentOperation>, ImmutableArray<(int Ordinal, IrVarId? Local)>?>? OutArgumentStorage { get; init; }
    internal Func<IInvocationOperation, (IOperation? Variable, bool Unchanged)>? ReceiverAfterArguments { get; init; }
    internal Action<IOperation, TotalLoweringContext, ImmutableArray<IrTerm>, IrBlockId>? MetadataPreconditions { get; init; }

    private IPropertyReferenceOperation? StoredProperty(ISimpleAssignmentOperation assignment)
    { return assignment.Target as IPropertyReferenceOperation ?? _context.CapturedProperty(assignment.Target); }

    // A direct field reference, or the field its flow capture was recorded from.
    // Mirrors TotalLoweringContext.ResolvedArrayElement for field places.
    private IFieldReferenceOperation? DirectOrCapturedField(IOperation target)
    { return target as IFieldReferenceOperation ?? _context.CapturedField(target); }

    private bool IsThisInstance(IOperation? instance)
    {
        return (instance is IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance } ||
                instance is IFlowCaptureReferenceOperation capture && _context.IsThisCapture(capture.Id)) &&
            !_context.Target.IsStatic;
    }

    // A containing type whose instances carry modeled storage: a reference
    // type, or a modeled struct whose fields are slots of the value.
    private static bool HasStorageOwnerType(ITypeSymbol type)
    { return type.IsReferenceType || CSharpOperationSemantics.IsModeledStruct(type); }

    internal bool IsImplicitThis(IOperation? instance)
    {
        return IsThisInstance(instance) && HasStorageOwnerType(_context.Target.ContainingType);
    }

    internal bool IsUnmodeledStructThis(IOperation? instance)
    {
        return IsThisInstance(instance) &&
            _context.Target.ContainingType.TypeKind == TypeKind.Struct &&
            !CSharpOperationSemantics.IsModeledStruct(_context.Target.ContainingType);
    }

    private GuardedExpression? FieldClause(IOperation operation, IrMemberId member, IOperation owner, TotalParameterState state, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(member.IsDefault, nameof(member));
        if (IsImplicitThis(owner))
        {
            return _context.ReceiverValue(state) is { } self
                ? new(StructGuardedRead(owner.Type, member, self), _factory.Boolean(true), FrontendSubsetClassification.Exact)
                : null;
        }
        var receiver = LowerClause(owner, state, depth + 1);
        if (CSharpOperationSemantics.IsReadableStructStorage(owner.Type))
        {
            return receiver.Classification.IsExact
                ? new(StructGuardedRead(owner.Type, member, receiver.Value), receiver.SafeCondition, receiver.Classification)
                : Failed(operation, receiver.Classification.Abstention);
        }
        return receiver.Classification.IsExact
            ? new(_factory.PureOpaque(member, AsObject(receiver.Value)),
                And(receiver.SafeCondition, Not(_factory.Binary(IrBinaryOperator.Equal, receiver.Value, _factory.Null(receiver.Value.Type)))),
                receiver.Classification)
            : Failed(operation, receiver.Classification.Abstention);
    }

    internal IrBlockId CheckReceiver(IOperation operation, IrTerm receiver, IrBlockId block)
    {
        operation = RepositoryParameterGuard.NotNull(operation, nameof(operation));
        receiver = RepositoryParameterGuard.NotNull(receiver, nameof(receiver));
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        var rule = CSharpOperationSemantics.FieldRead(_factory, _factory.Boolean(true), receiver);
        return CompactIr || IsChainReceiver(operation) ? ApplyFaults(operation, rule.Throws, block) : ApplyRule(operation, rule, block).Continuation;
    }

    internal GuardedExpression LowerClause(IOperation operation,
        TotalParameterState state = TotalParameterState.Current, int depth = 0)
    {
        if (depth < 256 && NullableClause(operation, state, depth) is { } nullableClause)
        { return nullableClause; }
        if (depth < 256 && operation is IPropertyReferenceOperation stackProperty &&
            StackClause(stackProperty, state, depth) is { } stackClause)
        { return stackClause; }
        if (depth < 256 && operation is IPropertyReferenceOperation queueProperty &&
            QueueClause(queueProperty, state, depth) is { } queueClause)
        { return queueClause; }
        if (depth < 256 && operation is IPropertyReferenceOperation listProperty &&
            ListClause(listProperty, state, depth) is { } listClause)
        { return listClause; }
        if (depth < 256 && operation is IPropertyReferenceOperation or IInvocationOperation &&
            HashSetClause(operation, state, depth) is { } hashSetClause)
        { return hashSetClause; }
        if (depth < 256 && operation is IPropertyReferenceOperation or IInvocationOperation &&
            DictionaryClause(operation, state, depth) is { } dictionaryClause)
        { return dictionaryClause; }
        if (depth < 256 && operation is IPropertyReferenceOperation interfaceProperty &&
            ArrayCollectionClause(interfaceProperty, state, depth) is { } arrayProperty)
        { return arrayProperty; }
        var rejected = Reject(operation, depth);
        if (rejected != FrontendAbstention.None)
        {
            return Failed(operation, rejected);
        }
        if (TryLeaf(operation, state, out var leaf))
        {
            return Exact(leaf!);
        }
        switch (operation)
        {
            case IParenthesizedOperation parenthesized:
                return LowerClause(parenthesized.Operand, state, depth + 1);
            case IInvocationOperation invocation:
                return Intrinsic?.Invoke(invocation, state) ?? ReferenceEqualsClause(invocation, state, depth) ?? IntegerComparisonClause(invocation, state, depth) ?? StringEqualsClause(invocation, state, depth) ??
                    Failed(operation, FrontendAbstention.UnsupportedInvocationShape);
            case IConditionalOperation { WhenFalse: { } whenFalse } conditional:
                {
                    var condition = LowerClause(conditional.Condition, state, depth + 1);
                    var whenTrue = LowerClause(conditional.WhenTrue, state, depth + 1);
                    var otherwise = LowerClause(whenFalse, state, depth + 1);
                    var classification = First([condition.Classification, whenTrue.Classification, otherwise.Classification]);
                    if (!classification.IsExact)
                    {
                        return Failed(operation, classification.Abstention);
                    }
                    return new(_factory.Conditional(condition.Value, whenTrue.Value, otherwise.Value),
                        And(condition.SafeCondition, _factory.Conditional(condition.Value, whenTrue.SafeCondition, otherwise.SafeCondition)),
                        classification);
                }
            case IConversionOperation conversion:
                return Compose(operation, [LowerClause(conversion.Operand, state, depth + 1)]);
            case IPropertyReferenceOperation { Instance: { } owner, Arguments.Length: 0 } property when
                CSharpOperationSemantics.GetterField(property.Property, CSharpOperationSemantics.IsBaseAccess(owner)) is { } backing &&
                FieldMember(backing) is { } member && FieldClause(operation, member, owner, state, depth) is { } propertyRead:
                return propertyRead;
            case IPropertyReferenceOperation { Instance: { } receiver }:
                return Compose(operation, [LowerClause(receiver, state, depth + 1)]);
            case IFieldReferenceOperation { Instance: { } owner } fieldReference when FieldMember(fieldReference.Field) is { } member &&
                FieldClause(operation, member, owner, state, depth) is { } read:
                return read;
            case IArrayElementReferenceOperation { Indices.Length: 1 } access:
                return Compose(operation, [LowerClause(access.ArrayReference, state, depth + 1), LowerClause(access.Indices[0], state, depth + 1)]);
            case IUnaryOperation unary:
                return Compose(operation, [LowerClause(unary.Operand, state, depth + 1)]);
            case IBinaryOperation concatenation when CSharpOperationSemantics.IsStringConcatenation(concatenation):
                {
                    var left = LowerClause(concatenation.LeftOperand, state, depth + 1);
                    var right = LowerClause(concatenation.RightOperand, state, depth + 1);
                    var classification = First([left.Classification, right.Classification]);
                    if (!classification.IsExact)
                    { return Failed(operation, classification.Abstention); }
                    var concatenated = concatenation.LeftOperand.ConstantValue is { HasValue: true, Value: null or "" }
                        ? CoalesceEmptyString(right.Value)
                        : concatenation.RightOperand.ConstantValue is { HasValue: true, Value: null or "" }
                            ? CoalesceEmptyString(left.Value)
                            : CSharpOperationSemantics.StringConcat(_factory, left.Value, right.Value).Value;
                    return new(concatenated, And(left.SafeCondition, right.SafeCondition), classification);
                }
            case IBinaryOperation binary:
                {
                    var operands = CSharpOperationSemantics.EqualityOperands(binary);
                    var left = LowerClause(operands.Left, state, depth + 1);
                    if (left.Classification.IsExact && binary.OperatorMethod == null &&
                        binary.Type?.SpecialType == SpecialType.System_Boolean &&
                        left.Value is IrBooleanTerm known &&
                        (binary.OperatorKind == BinaryOperatorKind.ConditionalAnd && !known.Value ||
                            binary.OperatorKind == BinaryOperatorKind.ConditionalOr && known.Value))
                    { return left; }
                    var right = LowerClause(operands.Right, state, depth + 1);
                    var result = Compose(operation, [left, right]);
                    if (result.Classification.IsExact && binary.OperatorKind is BinaryOperatorKind.ConditionalAnd or BinaryOperatorKind.ConditionalOr)
                    {
                        var taken = binary.OperatorKind == BinaryOperatorKind.ConditionalAnd ? left.Value : Not(left.Value);
                        var safe = And(left.SafeCondition, Or(Not(taken), right.SafeCondition));
                        if (binary.OperatorMethod == null && binary.Type?.SpecialType == SpecialType.System_Boolean &&
                            right.Value is IrBooleanTerm rightKnown &&
                            (binary.OperatorKind == BinaryOperatorKind.ConditionalAnd && !rightKnown.Value ||
                                binary.OperatorKind == BinaryOperatorKind.ConditionalOr && rightKnown.Value))
                        { return new(right.Value, safe, result.Classification); }
                        return new(result.Value, safe, result.Classification);
                    }
                    return result;
                }
            default:
                return Failed(operation, FrontendAbstention.UnsupportedOperationKind);
        }
    }

    internal TotalBodyValue PinStoreReceiver(IOperation receiver, IrBlockId block)
    {
        receiver = RepositoryParameterGuard.NotNull(receiver, nameof(receiver));
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        _context.ReleaseOperand(receiver);
        var lowered = LowerReceiverValue(receiver, block, 0);
        if (!lowered.Classification.IsExact)
        { return lowered; }
        var pinned = Pin(receiver, lowered.Value, lowered.Continuation);
        _context.PinOperand(receiver, pinned);
        return new(pinned, lowered.Continuation, FrontendSubsetClassification.Exact);
    }

    internal TotalBodyValue PinArrayElementTarget(IArrayElementReferenceOperation element, IrBlockId block, bool readOriginal = false)
    {
        element = RepositoryParameterGuard.NotNull(element, nameof(element));
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        var location = PinStoreReceiver(element.ArrayReference, block);
        foreach (var index in element.Indices)
        {
            if (!location.Classification.IsExact)
            { return location; }
            location = PinStoreReceiver(index, location.Continuation);
        }
        return readOriginal && location.Classification.IsExact ? PinStoreReceiver(element, location.Continuation) : location;
    }

    internal TotalBodyValue LowerBodyValue(IOperation operation, IrBlockId block, int depth = 0)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        Spend?.Invoke();
        if (_context.PinnedOperand(operation) is { } pinnedOperand)
        { return new(pinnedOperand, block, FrontendSubsetClassification.Exact); }
        if (operation is IFlowCaptureReferenceOperation { Type: null } branch &&
            _handlerConditions?.TryGetValue(branch.Id, out var condition) == true)
        { return new(_factory.Variable(condition), block, FrontendSubsetClassification.Exact); }
        if (RoslynVersionCompatibility.CheckDispatch(operation, _context.Compilation) == CompilerSupport.Unsupported)
        { return Approximate(operation, block, FrontendAbstention.UnsupportedInvocationShape); }
        if (_deferredRead is { } deferred)
        {
            if (deferred.Observations.Remove(operation))
            {
                block = InitializeDeferredRead(block, optional: true);
                if (operation is IObjectCreationOperation constructor)
                { _pendingConstructor = constructor; }
            }
            else if (IsDeferredInitialization(operation) && operation is not IMemberReferenceOperation)
            {
                if (!IsConsumedDeferredInitialization(operation))
                { return Approximate(operation, block, FrontendAbstention.UnsupportedOperationKind); }
                block = CompleteDeferredRead(block, deferred.Initializer.ContainingType);
            }
        }

        // Receivers are evaluated before arguments. Walk a chain of calls on reference
        // values in that order without keeping a lowering frame for every call.
        // Keep recursion (and the depth guard) for arguments and addressable receivers.
        if (depth < 255 && operation is IInvocationOperation invocation && PreviousCall(invocation) is { } previous)
        { return LowerCallChain(invocation, previous, block, depth); }
        return LowerSingleValue(operation, block, depth);
    }

    private IInvocationOperation? PreviousCall(IInvocationOperation call)
    {
        return call.Instance is IInvocationOperation receiver && IsChainReceiver(receiver) && _context.PinnedOperand(receiver) == null
            ? receiver : null;
    }

    private static bool IsChainReceiver(IOperation operation)
    {
        return operation is IInvocationOperation
        {
            Type.IsReferenceType: true, TargetMethod.RefKind: RefKind.None,
            Parent: IInvocationOperation { TargetMethod: { MethodKind: MethodKind.Ordinary, IsStatic: false } } parent
        } && parent.Instance == operation;
    }

    private TotalBodyValue LowerCallChain(IInvocationOperation outer, IInvocationOperation current, IrBlockId block, int depth)
    {
        while (PreviousCall(current) is { } previous)
        {
            Spend?.Invoke();
            if (RoslynVersionCompatibility.CheckDispatch(current, _context.Compilation) == CompilerSupport.Unsupported)
            { return Approximate(outer, block, FrontendAbstention.UnsupportedInvocationShape); }
            current = previous;
        }
        var value = LowerBodyValue(current, block, depth);
        while (current != outer)
        {
            if (!value.Classification.IsExact)
            { return Approximate(outer, value.Continuation, value.Classification.Abstention); }
            var next = (IInvocationOperation)current.Parent!;
            _context.PinOperand(current, value.Value);
            try
            {
                value = LowerSingleValue(next, value.Continuation, depth);
            }
            finally
            { _context.ReleaseOperand(current); }
            current = next;
        }
        return value;
    }

    private TotalBodyValue LowerSingleValue(IOperation operation, IrBlockId block, int depth)
    {
        return TryLowerCreationAndCollection(operation, block, depth)
            ?? TryLowerConversionAndCall(operation, block, depth)
            ?? TryLowerPropertyAndElement(operation, block, depth)
            ?? PointerValue(operation, block, depth)
            ?? TryLowerStorageAndOperator(operation, block, depth)
            ?? LowerOrdinaryValue(operation, block, depth);
    }

    private TotalBodyValue? TryLowerCreationAndCollection(IOperation operation, IrBlockId block, int depth)
    {
        if (depth < 256 && operation is ITranslatedQueryOperation translatedQuery)
        { return LowerBodyValue(translatedQuery.Operation, block, depth + 1); }
        if (depth < 256 && ElementAliasBody(operation, block, depth) is { } aliased)
        { return aliased; }
        if (depth < 256 && NullableBody(operation, block, depth) is { } nullableValue)
        { return nullableValue; }
        if (depth < 256 && RuntimeTypeBody(operation, block, depth) is { } runtimeTyped)
        { return runtimeTyped; }
        if (depth < 256 && operation is IPropertyReferenceOperation { Instance: { } text, Arguments.Length: 1 } chars &&
            CSharpOperationSemantics.IsStringCharsIndexer(chars.Property) && chars.Arguments[0].Value.Type?.SpecialType == SpecialType.System_Int32)
        { return StringIndex(chars, text, chars.Arguments[0].Value, block, depth); }
        if (depth < 256 && operation is IConversionOperation
            { OperatorMethod: null, IsTryCast: false, Operand: ICollectionExpressionOperation converted } collectionConversion &&
            !collectionConversion.Conversion.IsUserDefined && SymbolEqualityComparer.Default.Equals(collectionConversion.Type, converted.Type) &&
            (CSharpOperationSemantics.EmptyCollectionElement(converted) != null ||
                CSharpOperationSemantics.IsSupportedConstantArrayCollection(converted) ||
                CSharpOperationSemantics.IsSupportedElementwiseArrayCollection(converted) ||
                CSharpOperationSemantics.IsSupportedReferenceArrayCollection(converted) && AdmitReferenceArray(collectionConversion) ||
                AdmittedUnknownCollection(converted) != null))
        { return LowerBodyValue(converted, block, depth + 1); }
        if (depth < 256 && operation is ICollectionExpressionOperation emptyCollection &&
            EmptyCollection(emptyCollection, block) is { } emptied)
        { return emptied; }
        if (depth < 256 && operation is ICollectionExpressionOperation collection &&
            CSharpOperationSemantics.IsSupportedConstantArrayCollection(collection))
        {
            var initial = collection.Elements.Select(element =>
                CSharpOperationSemantics.Literal(_factory, element.Type, element.ConstantValue.Value)).ToImmutableArray();
            var allocatedType = _context.Type(collection.Type);
            var allocatedTarget = _context.Temporary(allocatedType);
            _builder!.Allocate(block, _context.Site(collection), allocatedType, allocatedTarget, _factory.Integer(initial.Length), initial);
            return new(_factory.Variable(allocatedTarget), block, FrontendSubsetClassification.Exact);
        }
        if (depth < 256 && operation is IArrayCreationOperation arrayCreation &&
            (CSharpOperationSemantics.IsSupportedArrayCreation(arrayCreation) ||
                arrayCreation is { Initializer: null, DimensionSizes.Length: 1, Type: IArrayTypeSymbol { IsSZArray: true } } &&
                CSharpOperationSemantics.IsSupportedArrayDimensionType(arrayCreation.DimensionSizes[0].Type) &&
                _context.SupportsArray(arrayCreation)))
        { return LowerArrayCreation(operation, arrayCreation, block, depth); }
        if (depth < 256 && operation is IArrayCreationOperation initializedMatrix &&
            CSharpOperationSemantics.IsSupportedRectangularArrayInitializer(initializedMatrix,
                allowOpaque: AllowOpaqueCalls && RootBody?.Invoke() != false && InConstructionInitializer?.Invoke() != true))
        { return LowerRectangularArrayInitializer(initializedMatrix, block, depth); }
        if (depth < 256 && operation is IArrayCreationOperation
            {
                Type: IArrayTypeSymbol { Rank: > 1 } matrix, Initializer: null
            } rectangular && rectangular.DimensionSizes.Length == matrix.Rank &&
            (CSharpOperationSemantics.IsReferenceDomain(matrix) || _context.AcceptsAdmittedArray(matrix)) &&
            CSharpOperationSemantics.TryGetRectangularArrayElementWidth(matrix.ElementType, out var bytesPerElement) &&
            rectangular.DimensionSizes.All(static size => CSharpOperationSemantics.IsSupportedArrayDimensionType(size.Type)))
        { return LowerRectangularArrayCreation(rectangular, block, depth, bytesPerElement); }
        if (depth < 256 && operation is IArrayCreationOperation elementwiseCreation &&
            CSharpOperationSemantics.IsSupportedElementwiseArrayInitializer(elementwiseCreation))
        {
            var dimension = LowerBodyValue(elementwiseCreation.DimensionSizes[0], block, depth + 1);
            return dimension.Classification.IsExact
                ? LowerElementwiseArray(operation, elementwiseCreation.Initializer!.ElementValues, dimension.Continuation, depth)
                : Approximate(operation, dimension.Continuation, dimension.Classification.Abstention);
        }
        if (depth < 256 && operation is ICollectionExpressionOperation elementwiseCollection &&
            (CSharpOperationSemantics.IsSupportedElementwiseArrayCollection(elementwiseCollection) ||
                CSharpOperationSemantics.IsSupportedReferenceArrayCollection(elementwiseCollection) && AdmitReferenceArray(elementwiseCollection)))
        { return LowerElementwiseArray(operation, elementwiseCollection.Elements, block, depth); }
        if (depth < 256 && operation is IArrayCreationOperation referenceCreation &&
            CSharpOperationSemantics.IsSupportedReferenceArrayInitializer(referenceCreation) && AdmitReferenceArray(referenceCreation))
        { return LowerReferenceArrayInitializer(referenceCreation, block, depth); }
        if (depth < 256 && operation is IArrayCreationOperation valueCreation && AdmittedValueArray(valueCreation))
        { return UnknownValueArray(valueCreation, block, depth); }
        if (depth < 256 && CSharpOperationSemantics.IsEmittedConcatenation(operation))
        { return LowerStringConcatenation(operation, block, depth); }
        if (depth < 256 && operation is IConversionOperation { Operand: IInterpolatedStringOperation formattable } boxedText &&
            Microsoft.CodeAnalysis.CSharp.CSharpExtensions.GetConversion(boxedText).IsInterpolatedString)
        { return LowerFormattableString(boxedText, formattable, block, depth); }
        if (depth < 256 && operation is IInterpolatedStringOperation interpolated)
        { return LowerInterpolatedString(interpolated, block, depth); }
        if (depth < 256 && operation is IObjectCreationOperation creation &&
            CSharpOperationSemantics.IsCoreObjectCreation(creation))
        { return AllocateValue(operation, block); }
        if (depth < 256 && operation is IAnonymousObjectCreationOperation anonymousCreation &&
            AnonymousObject(anonymousCreation, block, depth) is { } anonymousObject)
        { return anonymousObject; }
        if (depth < 256 && StackBody(operation, block, depth) is { } stack)
        { return Capture(operation, stack); }
        if (depth < 256 && QueueBody(operation, block, depth) is { } queue)
        { return Capture(operation, queue); }
        if (depth < 256 && ListBody(operation, block, depth) is { } list)
        { return Capture(operation, list); }
        if (depth < 256 && DictionaryBody(operation, block, depth) is { } dictionary)
        { return Capture(operation, dictionary); }
        if (depth < 256 && operation is IObjectCreationOperation stringCreation &&
            CSharpOperationSemantics.IsRepeatedCharacterStringCreation(stringCreation))
        { return LowerRepeatedCharacterString(operation, stringCreation, block, depth); }
        if (depth < 256 && HashSetBody(operation, block, depth) is { } hashSet)
        { return Capture(operation, hashSet); }
        if (depth < 256 && operation is ICollectionExpressionOperation otherCollection &&
            UnknownCollection(otherCollection, block, depth) is { } collected)
        { return collected; }
        if (depth < 256 && operation is IObjectCreationOperation forwardedCreation &&
            CSharpOperationSemantics.ForwardedCoreExceptionConstructor(forwardedCreation, _context.Compilation, default) is { } forwarded)
        { return LowerExceptionCreation(operation, forwardedCreation, block, depth, forwarded); }
        if (depth < 256 && operation is IObjectCreationOperation sourceCreation &&
            SourceConstruction?.Invoke(sourceCreation, block, depth) is { } constructed)
        { return constructed; }
        if (depth < 256 && AllowOpaqueCalls && operation is IObjectCreationOperation defaultStruct &&
            CSharpOperationSemantics.IsImplicitDefaultStructCreation(defaultStruct))
        {
            var value = _context.Temporary(_context.Type(defaultStruct.Type));
            _builder!.Havoc(block, _context.Site(operation), IrHavocKind.Variables, IrHavocOrigin.Approximation, value);
            return new(_factory.Variable(value), block, FrontendSubsetClassification.Exact);
        }
        if (depth < 256 && operation is IConversionOperation { Operand: IObjectCreationOperation typedCreation } typedConversion &&
            CSharpOperationSemantics.IsTargetTypedStructCreation(typedConversion))
        { return LowerBodyValue(typedCreation, block, depth + 1); }
        if (depth < 256 && operation is IObjectCreationOperation builderHandler &&
            LowerStringBuilderHandlerCreation(builderHandler, block, depth) is { } createdHandler)
        { return createdHandler; }
        if (depth < 256 && operation is IObjectCreationOperation opaqueCreation &&
            !CSharpOperationSemantics.IsCoreExceptionCreation(opaqueCreation) &&
            LowerOpaqueConstruction(opaqueCreation, block, depth) is { } opaquelyConstructed)
        { return opaquelyConstructed; }
        if (depth < 256 && AllowOpaqueCalls && InRootConstructionInitializer?.Invoke() == true &&
            operation is IObjectCreationOperation { Initializer: { Initializers.IsEmpty: false }, Type.IsReferenceType: true } initializedCreation &&
            !CSharpOperationSemantics.IsCoreExceptionCreation(initializedCreation) &&
            LowerOpaqueConstruction(initializedCreation, block, depth, ignoreInitializer: true) is { } createdForInitializer)
        {
            return createdForInitializer.Classification.IsExact
                ? LowerObjectInitializer(initializedCreation.Initializer!, createdForInitializer.Value, createdForInitializer.Continuation, depth)
                : createdForInitializer;
        }
        if (depth < 256 && operation is IObjectCreationOperation exceptionCreation &&
            CSharpOperationSemantics.IsCoreExceptionCreation(exceptionCreation))
        { return LowerExceptionCreation(operation, exceptionCreation, block, depth); }
        if (depth < 256 && operation is IDelegateCreationOperation delegateOperation &&
            TryLowerDelegateCreation(operation, delegateOperation, block, depth) is { } loweredDelegate)
        { return loweredDelegate; }
        if (depth < 256 && (AllowOpaqueCalls || ShadowCallSkeleton) && operation is IConversionOperation tree &&
            AnonymousFunctionCreation.Captures(tree, _context.Compilation, default) is { } treeCaptures)
        {
            // Only a tree that closes over storage can expose that storage.
            // Independent selectors need no inventory of the entire owner.
            if (treeCaptures)
            {
                var storage = _context.OwnerCapturedStorage(Spend, Calls);
                if (!_context.AdmitsCapturedStorageGate(storage, captures: true, ImmutableArray<ISymbol>.Empty, Spend))
                { return Approximate(operation, block, FrontendAbstention.UnsupportedOperationKind); }
            }
            return LowerExpressionTree(tree, block);
        }
        return null;
    }

    private TotalBodyValue? TryLowerConversionAndCall(IOperation operation, IrBlockId block, int depth)
    {
        if (depth < 256 && AllowOpaqueCalls && !ShadowCallSkeleton)
        {
            if (operation is IDynamicInvocationOperation dynamicCall)
            { return LowerDynamicInvocation(dynamicCall, block, depth); }
            if (operation is IFunctionPointerInvocationOperation pointerCall)
            { return LowerFunctionPointerInvocation(pointerCall, block, depth); }
            if (operation is IUnaryOperation
                {
                    OperatorKind: UnaryOperatorKind.Plus or UnaryOperatorKind.Minus or UnaryOperatorKind.Not or UnaryOperatorKind.BitwiseNegation,
                    OperatorMethod: null, IsLifted: false, Type.TypeKind: TypeKind.Dynamic, Operand.Type.TypeKind: TypeKind.Dynamic
                } dynamicUnary)
            { return DynamicBinding(operation, null, [dynamicUnary.Operand], null, block, depth, DynamicUnaryBoundary); }
            // Only eager operators evaluate both operands before the binder runs.
            if (operation is IBinaryOperation
                {
                    OperatorMethod: null, Type.TypeKind: TypeKind.Dynamic, IsLifted: false,
                    OperatorKind: not (BinaryOperatorKind.None or BinaryOperatorKind.ConditionalAnd or BinaryOperatorKind.ConditionalOr)
                } dynamicBinary)
            { return DynamicBinding(operation, null, [dynamicBinary.LeftOperand, dynamicBinary.RightOperand], null, block, depth, DynamicBinaryBoundary); }
            if (operation is IDynamicObjectCreationOperation construction)
            { return LowerDynamicConstruction(construction, block, depth); }
            if (operation is IDynamicMemberReferenceOperation or IDynamicIndexerAccessOperation or
                ISimpleAssignmentOperation { Target: IDynamicMemberReferenceOperation or IDynamicIndexerAccessOperation })
            { return DynamicAccess(operation, block, depth); }
            if (operation is IUnaryOperation
                {
                    OperatorKind: UnaryOperatorKind.True or UnaryOperatorKind.False, OperatorMethod: null,
                    Operand.Type.TypeKind: TypeKind.Dynamic, Type.SpecialType: SpecialType.System_Boolean
                } truth)
            { return DynamicBinding(truth, null, [truth.Operand], null, block, depth, DynamicTruthBoundary, truth.Type, pinArguments: false); }
        }
        if (depth < 256 && AllowOpaqueCalls && operation is IConversionOperation
            {
                IsTryCast: false, OperatorMethod: null, Operand.Type.TypeKind: TypeKind.Dynamic,
                Type: { IsRefLikeType: false } target
            } conversion && (CSharpOperationSemantics.IsValueDomain(target) || _context.IsAsyncJaggedResult(target)) &&
            Microsoft.CodeAnalysis.CSharp.CSharpExtensions.GetConversion(conversion).IsDynamic)
        {
            // The runtime binder may invoke user code, even for a cast to a primitive.
            return DynamicBinding(conversion, null, [conversion.Operand], null, block, depth, DynamicConversionBoundary, target, pinArguments: false);
        }
        if (depth < 256 && operation is IConversionOperation
            {
                IsImplicit: true, IsTryCast: false, OperatorMethod: null,
                Operand: ILiteralOperation { ConstantValue: { HasValue: true, Value: null } }
            } && _context.SupportsArray(operation))
        { return new(_factory.Null(_context.Type(operation.Type)), block, FrontendSubsetClassification.Exact); }
        if (depth < 256 && operation is IConversionOperation
            {
                IsTryCast: false, OperatorMethod: null,
                Conversion: { Exists: true, IsUserDefined: false }, Type.TypeKind: TypeKind.Dynamic,
                Operand: ILiteralOperation { ConstantValue: { HasValue: true, Value: null } } or IDefaultValueOperation
            })
        { return new(_factory.Null(_factory.ObjectType), block, FrontendSubsetClassification.Exact); }
        if (depth < 256 && (AllowObjectWidening || AllowOpaqueCalls) && operation is IConversionOperation
            {
                IsTryCast: false, OperatorMethod: null, Conversion.IsImplicit: true,
                Operand.Type.TypeKind: TypeKind.Class or TypeKind.Interface or TypeKind.Delegate or TypeKind.Array
            } widening &&
            (widening.Type?.SpecialType == SpecialType.System_Object && widening.Conversion.IsReference ||
                widening.Type?.TypeKind == TypeKind.Dynamic &&
                (widening.Conversion.IsReference || widening.Conversion.IsIdentity)))
        {
            var operand = LowerBodyValue(widening.Operand, block, depth + 1);
            return !operand.Classification.IsExact
                ? Approximate(operation, operand.Continuation, operand.Classification.Abstention)
                : !_factory.CanCast(_factory.ObjectType, operand.Value)
                    ? Approximate(operation, operand.Continuation, FrontendAbstention.UnsupportedType)
                    : new(_factory.Cast(_factory.ObjectType, operand.Value), operand.Continuation, operand.Classification);
        }
        if (depth < 256 && operation is IConversionOperation
            {
                IsTryCast: false, OperatorMethod: null, Conversion.IsIdentity: true, Type.SpecialType: SpecialType.System_Object,
                Operand: { Type.TypeKind: TypeKind.Dynamic } dynamicValue
            })
        { return LowerBodyValue(dynamicValue, block, depth + 1); }
        if (depth < 256 && (AllowObjectWidening || AllowOpaqueCalls) && operation is IConversionOperation upcast &&
            (IsDirectJaggedReturn(upcast) || CSharpOperationSemantics.ReferenceUpcast(upcast) != null &&
                (upcast.Operand.Type is not IArrayTypeSymbol || CanWidenArray(upcast))))
        {
            var operand = upcast.Operand is IArrayCreationOperation array && CSharpOperationSemantics.IsJaggedVector(array.Type)
                ? LowerReferenceArrayInitializer(array, block, depth + 1)
                : LowerBodyValue(upcast.Operand, block, depth + 1);
            if (!operand.Classification.IsExact)
            { return Approximate(operation, operand.Continuation, operand.Classification.Abstention); }
            var type = _context.Type(upcast.Type);
            var reference = _factory.GetTypeInfo(operand.Value.Type).Kind == IrTypeKind.Sequence
                ? _factory.Cast(_factory.ObjectType, operand.Value) : operand.Value;
            if (_factory.CanCast(type, reference))
            { _context.CertifySequenceUpcast(operand.Value.Type, type); }
            return !_factory.CanCast(type, reference)
                ? Approximate(operation, operand.Continuation, FrontendAbstention.UnsupportedType)
                : new(_factory.Cast(type, reference), operand.Continuation, operand.Classification);
        }
        if (depth < 256 && operation is IConversionOperation covariantArray &&
            LowerCovariantArrayUpcast(covariantArray, block, depth) is { } covariantResult)
        { return covariantResult; }
        if (depth < 256 && ForEachArrayElement(operation, block, depth) is { } loopElement)
        { return loopElement; }
        if (depth < 256 && CSharpOperationSemantics.ReferenceDowncast(operation) is { } downcast)
        {
            var operand = LowerBodyValue(downcast.Operand, block, depth + 1);
            if (!operand.Classification.IsExact)
            { return Approximate(operation, operand.Continuation, operand.Classification.Abstention); }
            IrTerm fits;
            var current = operand.Continuation;
            if (AsksObject(downcast.Operand, downcast.Operand.Type, downcast.Type))
            {
                if (!AllowOpaqueCalls)
                { return Approximate(operation, current, FrontendAbstention.UnsupportedOperationKind); }
                fits = AskedTest(operation, operand.Value, ref current);
            }
            else if (downcast.Type is { IsReferenceType: true } and not ITypeParameterSymbol && downcast.Type.TypeKind != TypeKind.Dynamic &&
                !RuntimeTypeRelationsIsOpen(downcast.Type))
            { fits = RuntimeTest(operand.Value, downcast.Type, RuntimeTypeRelations.TestKind.Reference); }
            else
            {
                var unknown = _context.Temporary(_factory.BooleanType);
                _builder!.Havoc(current, _context.Site(operation), IrHavocKind.Variables, IrHavocOrigin.Approximation, unknown);
                fits = _factory.Variable(unknown);
            }
            return ApplyRule(operation, CSharpOperationSemantics.ReferenceDowncast(_factory, _context.Type(downcast.Type), operand.Value,
                fits), current);
        }
        if (depth < 256 && operation is IConversionOperation extendedDowncast &&
            ReferenceDowncastBody(extendedDowncast, block, depth) is { } downcastValue)
        { return downcastValue; }
        if (depth < 256 && (AllowOpaqueCalls || ShadowCallSkeleton) && operation is IConversionOperation opaqueBoxing &&
            IsOpaqueBoxing(opaqueBoxing))
        { return LowerOpaqueBoxing(operation, opaqueBoxing, block, depth); }
        if (depth < 256 && operation is IConversionOperation spanned && StringSpanArgument(spanned, block, depth) is { } span)
        { return span; }
        if (depth < 256 && operation is IConversionOperation arraySpanned && ArrayOrSpanConversion(arraySpanned, block, depth) is { } arraySpan)
        { return arraySpan; }
        if (depth < 256 && operation.Kind == OperationKind.None &&
            (StackAllocation(operation, block, depth) ?? PointerRead(operation, block, depth)) is { } stackSpan)
        { return stackSpan; }
        if (depth < 256 && operation is IConversionOperation opaqueUnboxed && OpaqueUnboxing(opaqueUnboxed, block, depth) is { } unboxedStruct)
        { return unboxedStruct; }
        if (depth < 256 && operation is IConversionOperation generic && TypeParameterConversion(generic, block, depth) is { } genericValue)
        { return genericValue; }
        if (depth < 256 && operation is IConversionOperation opaqueIdentity && OpaqueIdentityConversion(opaqueIdentity, block, depth) is { } identityValue)
        { return identityValue; }
        if (depth < 256 && operation is IConversionOperation tupleConversion &&
            LowerTupleConversion(tupleConversion, block, depth) is { } convertedTuple)
        { return convertedTuple; }
        if (depth < 256 && operation is ITypeParameterObjectCreationOperation typeParamCreation &&
            TypeParameterCreation(typeParamCreation, block) is { } createdTypeParam)
        { return createdTypeParam; }
        if (operation is ISizeOfOperation { ConstantValue: { HasValue: true, Value: int constantSize } })
        { return Capture(operation, new(_factory.Integer(constantSize), block, FrontendSubsetClassification.Exact)); }
        if (AllowOpaqueCalls && operation is ISizeOfOperation { Type.SpecialType: SpecialType.System_Int32 } sizeOf)
        { return Capture(operation, new(SizeOf(sizeOf, block), block, FrontendSubsetClassification.Exact)); }
        if (AllowOpaqueCalls && operation is IUtf8StringOperation { Type: { } utf8Type } &&
            CSharpOperationSemantics.IsValueDomain(utf8Type))
        { return new(Unknown(operation, block, _context.Type(utf8Type)), block, FrontendSubsetClassification.Exact); }
        if (depth < 256 && operation is IRangeOperation rangeOperation && LowerRange(rangeOperation, block, depth) is { } rangeValue)
        { return rangeValue; }
        if (depth < 256 && operation is IUnaryOperation fromEndIndex && LowerFromEndIndex(fromEndIndex, block, depth) is { } indexValue)
        { return indexValue; }
        if (operation is ITypeOfOperation { Type: { } typeType } && CSharpOperationSemantics.IsReferenceDomain(typeType))
        {
            var loaded = _context.Temporary(_context.Type(typeType));
            _builder!.Havoc(block, _context.Site(operation), IrHavocKind.Variables, IrHavocOrigin.Approximation, loaded);
            return new(_factory.Variable(loaded), block, FrontendSubsetClassification.Exact);
        }
        if (depth < 256 && operation is IInvocationOperation synchronization &&
            CSharpOperationSemantics.IsMonitorAttempt(synchronization))
        {
            var receiver = LowerBodyValue(synchronization.Arguments[0].Value, block, depth + 1);
            if (receiver.Classification.IsExact)
            { _builder!.Lock(receiver.Continuation, _context.Site(operation), receiver.Value); }
            return new(_factory.Boolean(false), receiver.Continuation, receiver.Classification);
        }
        if (CSharpOperationSemantics.IsObjectConstructorCall(operation))
        { return new(_factory.Boolean(false), block, FrontendSubsetClassification.Exact); }
        if (depth < 256 && operation is IInvocationOperation { Instance: { } equalsReceiver, Arguments.Length: 1 } instanceEquals &&
            CSharpOperationSemantics.IsStringInstanceEqualsCall(instanceEquals.TargetMethod))
        {
            var receiver = LowerBodyValue(equalsReceiver, block, depth + 1);
            if (!receiver.Classification.IsExact)
            { return Approximate(operation, receiver.Continuation, receiver.Classification.Abstention); }
            var argument = LowerBodyValue(instanceEquals.Arguments[0].Value, receiver.Continuation, depth + 1);
            if (!argument.Classification.IsExact)
            { return Approximate(operation, argument.Continuation, argument.Classification.Abstention); }
            return ApplyRule(operation, CSharpOperationSemantics.StringInstanceEquals(_factory, receiver.Value, argument.Value), argument.Continuation);
        }
        if (depth < 256 && operation is IInvocationOperation clearing &&
            ArrayClearBody(clearing, block, depth) is { } cleared)
        { return cleared; }
        if (depth < 256 && operation is IInvocationOperation resizing &&
            ArrayResizeBody(resizing, block, depth) is { } resized)
        { return resized; }
        if (depth < 256 && AllowOpaqueCalls && operation is IInvocationOperation boxing &&
            RuntimeBoxBody(boxing, block, depth) is { } boxed)
        { return boxed; }
        if (depth < 256 && AllowOpaqueCalls && operation is IInvocationOperation interlockedOrUnsafe &&
            InterlockedOrUnsafeBody(interlockedOrUnsafe, block, depth) is { } loweredRefCall)
        { return loweredRefCall; }
        if (depth < 256 && operation is IInvocationOperation identity &&
            ReferenceEqualsBody(identity, block, depth) is { } referenceEquality)
        { return referenceEquality; }
        if (depth < 256 && operation is IInvocationOperation comparison &&
            IntegerComparisonBody(comparison, block, depth) is { } compared)
        { return compared; }
        if (depth < 256 && operation is IInvocationOperation conversionCall &&
            IntegralConvertBody(conversionCall, block, depth) is { } convertedCall)
        { return convertedCall; }
        if (depth < 256 && operation is IAwaitOperation awaitOperation &&
            LowerAwait(awaitOperation, block, depth) is { } awaitedValue)
        { return awaitedValue; }
        if (depth < 256 && operation is IInvocationOperation builderInterpolation &&
            LowerStringBuilderInterpolation(builderInterpolation, block, depth) is { } appended)
        { return appended; }
        if (depth < 256 && operation is IInvocationOperation invocation &&
            SourceCall?.Invoke(invocation, block, depth) is { } called)
        { return called; }
        if (depth < 256 && AllowOpaqueCalls && RootBody?.Invoke() != false && InConstructionInitializer?.Invoke() != true &&
            operation is IInvocationOperation split && CSharpOperationSemantics.ExpandedStringSeparators(split, _context.Compilation) is { } separators &&
            MetadataCallee?.Invoke(split.TargetMethod) == null)
        { return SplitWithSeparators(split, separators, block, depth); }
        if (depth < 256 && AllowOpaqueCalls &&
            operation is IInvocationOperation stringSpanCall &&
            CSharpOperationSemantics.ExpandedStringStaticSpanArgument(stringSpanCall, _context.Compilation) is { } expandedSpan &&
            MetadataCallee?.Invoke(stringSpanCall.TargetMethod) == null)
        { return LowerStringStaticSpanCall(stringSpanCall, expandedSpan.Argument, expandedSpan.Collection, block, depth); }
        if (depth < 256 && operation is IInvocationOperation opaqueInvocation &&
            OpaqueCall(operation, opaqueInvocation.TargetMethod, opaqueInvocation.Instance, opaqueInvocation.Arguments, block, depth) is { } invoked)
        { return invoked; }
        return null;
    }

    // The containing-type self test shared by the modeled/unmodeled struct
    // dispatch arms in TryLowerPropertyAndElement: this type is the declaring
    // type of the containing target, so the operation denotes the receiver itself.
    private bool IsContainingTypeSelf(ITypeSymbol? type)
    { return type != null && SymbolEqualityComparer.Default.Equals(type, _context.Target.ContainingType); }

    private TotalBodyValue? TryLowerPropertyAndElement(IOperation operation, IrBlockId block, int depth)
    {
        if (depth < 256 && operation is IPropertyReferenceOperation arrayRead &&
            ArrayCollectionBody(arrayRead, operation, null, block, depth) is { } arrayReadValue)
        { return arrayReadValue; }
        if (depth < 256 && operation is ISimpleAssignmentOperation
            { IsRef: false, Target: IPropertyReferenceOperation arrayTarget } arrayStore &&
            ArrayCollectionBody(arrayTarget, operation, arrayStore.Value, block, depth) is { } arrayStored)
        { return arrayStored; }
        if (depth < 256 && operation is IIncrementOrDecrementOperation { Target: IPropertyReferenceOperation arrayIncrement } &&
            ArrayCollectionBody(arrayIncrement, operation, null, block, depth) is { } arrayIncremented)
        { return arrayIncremented; }
        if (depth < 256 && operation is ICompoundAssignmentOperation { Target: IPropertyReferenceOperation arrayCompound } &&
            ArrayCollectionBody(arrayCompound, operation, null, block, depth) is { } arrayCompounded)
        { return arrayCompounded; }
        if (depth < 256 && operation is ISimpleAssignmentOperation or ICompoundAssignmentOperation or IIncrementOrDecrementOperation &&
            (PointerWriteStore(operation, block, depth) ?? StructMutation(operation, block, depth)) is { } structMutated)
        { return structMutated; }
        if (depth < 256 && UnmodeledStructConstructorStore(operation, block, depth) is { } unmodeledConstructed)
        { return unmodeledConstructed; }
        if (depth < 256 && (StructFieldStore(operation, block, depth) ?? FixedBufferStore(operation, block, depth)) is { } structStored)
        { return structStored; }
        if (depth < 256 && ArrayElementStructPlace(operation, block, depth) is { } elementPlaced)
        { return elementPlaced; }
        if (depth < 256 && operation is ISimpleAssignmentOperation { IsRef: false } setter && StoredProperty(setter) is { } setterProperty &&
            SourceSetter?.Invoke(setter, setterProperty, setter.Value, block, depth) is { } set)
        { return set; }
        if (depth < 256 && operation is ISimpleAssignmentOperation { IsRef: false } initStore &&
            StoredProperty(initStore) is { Arguments.Length: 0 } initProperty &&
            CSharpOperationSemantics.InitSetterField(initProperty.Property) is { } initField &&
            CSharpOperationSemantics.IsSupportedFieldWrite(BoundField(initField), _context.Target.ContainingAssembly, simpleAssignment: true, initializing: true))
        { return FieldWrite(initStore, initField, initProperty.Instance, block, depth); }
        if (depth < 256 && operation is ISimpleAssignmentOperation { IsRef: false } valueStore &&
            StoredProperty(valueStore) is { Arguments.Length: 0 } storedProperty &&
            AutoPropertyStoreField(storedProperty) is { } storedField)
        { return FieldWrite(valueStore, storedField, storedProperty.Instance, block, depth); }
        if (depth < 256 && operation is ISimpleAssignmentOperation { IsRef: false } opaqueStore &&
            StoredProperty(opaqueStore) is { Property.SetMethod: { } setMethod } opaqueTarget &&
            CSharpOperationSemantics.SetterField(opaqueTarget.Property) == null &&
            OpaqueCall(operation, setMethod, opaqueTarget.Instance, opaqueTarget.Arguments, block, depth, opaqueStore.Value) is { } setterCalled)
        { return setterCalled; }
        if (depth < 256 && InitializedStaticRead(operation, block) is { } initializedStatic)
        { return initializedStatic; }
        if (depth < 256 && ImmutableStaticRead(operation, block) is { } immutableStatic)
        { return immutableStatic; }
        if (depth < 256 && !ShadowCallSkeleton &&
            operation is IPropertyReferenceOperation { Property.IsStatic: true, Arguments.Length: 0 } initializedProperty &&
            (InitializedGetterField(initializedProperty) ?? ThreadStaticGetterField(initializedProperty)) is { } initializedBacking &&
            TryReadInitializedField(initializedProperty, initializedBacking, block, depth) is { } propertyValue)
        { return propertyValue; }
        if (depth < 256 && !ShadowCallSkeleton &&
            operation is IPropertyReferenceOperation { Arguments.Length: 0 } volatileProperty &&
            VolatileGetterField(volatileProperty) is { } volatileBacking &&
            VolatileFieldRead(volatileProperty, volatileBacking, block, depth) is { } volatileValue)
        { return volatileValue; }
        if (depth < 256 && operation is IPropertyReferenceOperation { Instance: IUtf8StringOperation literal } literalRead &&
            Utf8LiteralRead(literalRead, literal, block, depth) is { } utf8)
        { return utf8; }
        if (depth < 256 && AllowOpaqueCalls && CSharpOperationSemantics.UnmodeledStructReadReceiver(operation,
                !_context.UncheckedTypeInitialization ? _context.Target.ContainingType : null) is { } structValue)
        { return UnmodeledStructRead(operation, structValue, block, depth); }
        // Reading this by value copies the struct. When its layout is opaque,
        // keep the value unknown without inventing receiver storage or a call.
        if (depth < 256 && AllowOpaqueCalls && operation.Type is { } selfType && IsUnmodeledStructThis(operation) &&
            IsContainingTypeSelf(selfType) &&
            (_context.Target.MethodKind == MethodKind.Constructor
                ? CSharpOperationSemantics.IsUnmodeledSourceStruct(selfType)
                : CSharpOperationSemantics.HasUnmodeledContents(selfType)))
        { return UnknownStructValue(operation, block); }
        if (depth < 256 &&
            operation is IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance, Type: INamedTypeSymbol structSelf } &&
            !_context.Target.IsStatic && _context.Target.MethodKind == MethodKind.Constructor &&
            CSharpOperationSemantics.IsModeledStruct(_context.Target.ContainingType) &&
            IsContainingTypeSelf(structSelf) &&
            SnapshotStructReceiver(operation, structSelf, block) is { } structSnapshot)
        { return structSnapshot; }
        if (depth < 256 && operation is IPropertyReferenceOperation sourceProperty &&
            BodyGetterField(sourceProperty) == null &&
            SourceGetter?.Invoke(sourceProperty, block, depth) is { } gotten)
        { return gotten; }
        if (depth < 256 && operation is IPropertyReferenceOperation { Property.GetMethod: { } getter } opaqueProperty &&
            !CSharpOperationSemantics.IsLength(opaqueProperty) &&
            BodyGetterField(opaqueProperty) == null &&
            OpaqueCall(operation, getter, opaqueProperty.Instance, opaqueProperty.Arguments, block, depth) is { } read)
        {
            if (CSharpOperationSemantics.DefaultComparerElement(opaqueProperty) is { } comparerElement &&
                CSharpOperationSemantics.IsDefaultComparerValueDeclaration(getter))
            {
                var actual = _context.RuntimeType(opaqueProperty.Type!);
                var type = _context.Type(actual);
                var primitive = _context.RuntimeType(comparerElement);
                var name = IrOpaqueCallSite.DefaultComparerValuePrefix +
                    (CSharpOperationSemantics.IsComparisonIntegerType(primitive) ? primitive!.SpecialType.ToString() : "symbolic");
                var member = _factory.GetOrCreateMember(CompilerIdentityBridge.InternType(_factory, actual), type, name, type, true, []);
                var value = _factory.PureOpaque(member, null);
                return new(_factory.Cast(_context.Type(opaqueProperty.Type), value), read.Continuation, read.Classification);
            }
            return read;
        }
        if (depth < 256 && AllowOpaqueCalls && CSharpOperationSemantics.TupleLiteral(operation) is { } tuple)
        { return LowerTupleLiteral(tuple, block, depth); }
        if (depth < 256 && AllowOpaqueCalls && operation is IDeconstructionAssignmentOperation deconstruction && Deconstruction(deconstruction, block, depth) is { } deconstructed)
        { return deconstructed; }
        var isDefault = operation is IDefaultValueOperation ||
            !operation.ConstantValue.HasValue && IsDefaultLiteral(operation);
        if (depth < 256 && (operation.ConstantValue.HasValue || AllowOpaqueCalls && isDefault) &&
            CSharpOperationSemantics.IsOpaqueDomain(operation.Type) &&
            !CSharpOperationSemantics.IsPointerType(operation.Type) &&
            !(isDefault && _context.KnownScalarType(operation.Type) != null) &&
            !(isDefault && _context.SpecializesToNullDefault(operation.Type)) &&
            !(isDefault && CSharpOperationSemantics.IsModeledStruct(operation.Type)))
        {
            var constant = _context.Temporary(_context.Type(operation.Type));
            _builder!.Havoc(block, _context.Site(operation), IrHavocKind.Variables, IrHavocOrigin.Approximation, constant);
            return new(_factory.Variable(constant), block, FrontendSubsetClassification.Exact);
        }
        if (depth < 256 && SpanElement(operation, block, depth) is { } spanElement)
        { return spanElement; }
        if (depth < 256 && UnsafeRefMutation(operation, block, depth) is { } unsafeMutated)
        { return unsafeMutated; }
        if (depth < 256 && operation is IInlineArrayAccessOperation inline &&
            InlineArrayRead(inline, block, depth) is { } inlineElement)
        { return inlineElement; }
        if (depth < 256 && operation is IArrayElementReferenceOperation arrayIndex &&
            ArrayIndexRead(arrayIndex, block, depth) is { } arrayIndexed)
        { return arrayIndexed; }
        if (depth < 256 && operation is IArrayElementReferenceOperation arrayRange &&
            ArrayRangeSlice(arrayRange, block, depth) is { } arraySliced)
        { return arraySliced; }
        if (depth < 256 && operation is IArrayElementReferenceOperation element &&
            (IsWideVectorAccess(element) && IsValueUse(element) &&
                !(element.Parent is IFlowCaptureOperation capture &&
                    (_context.IsStoreTargetCapture(capture.Id) || _context.IsCompoundTargetCapture(capture.Id))) ||
            CSharpOperationSemantics.IsModeledElementAccess(element) &&
                (ApproximateElementReads || element.ArrayReference.Type is not IArrayTypeSymbol { IsSZArray: true } single ||
                    !CSharpOperationSemantics.IsScalar(single.ElementType))))
        { return ElementAccess(element, null, block, depth); }
        if (depth < 256 && _context.CapturedArrayElement(operation) is { } capturedElement)
        {
            return _context.PinnedOperand(capturedElement) is { } capturedValue
                ? new(capturedValue, block, FrontendSubsetClassification.Exact)
                : ElementAccess(capturedElement, null, block, depth);
        }
        if (depth < 256 && AllowOpaqueCalls && operation is ISimpleAssignmentOperation { IsRef: false } indexStore &&
            _context.ResolvedArrayElement(indexStore.Target) is { } indexedTarget &&
            ArrayIndexStore(indexStore, indexedTarget, block, depth) is { } indexStored)
        { return indexStored; }
        if (depth < 256 && AllowOpaqueCalls && operation is ISimpleAssignmentOperation { IsRef: false } store &&
            _context.ResolvedArrayElement(store.Target) is { } stored &&
            CSharpOperationSemantics.IsModeledElementAccess(stored))
        { return ElementAccess(stored, store, block, depth); }
        if (depth < 256 && AllowOpaqueCalls && operation is IIncrementOrDecrementOperation { Target: IArrayElementReferenceOperation incremented } &&
            CSharpOperationSemantics.IsModeledElementAccess(incremented) && incremented.Type?.IsValueType == true)
        { return ElementAccess(incremented, operation, block, depth); }
        if (depth < 256 && AllowOpaqueCalls && operation is ICompoundAssignmentOperation compoundStore &&
            _context.ResolvedArrayElement(compoundStore.Target) is { } compounded &&
            CSharpOperationSemantics.IsModeledElementAccess(compounded) &&
            (compounded.Type?.IsValueType == true || compounded.Type?.SpecialType == SpecialType.System_String))
        { return ElementAccess(compounded, operation, block, depth); }
        if (depth < 256 && AllowOpaqueCalls && RootBody?.Invoke() != false && InConstructionInitializer?.Invoke() != true &&
            operation is ICompoundAssignmentOperation { Target: IArrayElementReferenceOperation last } addition &&
            (CSharpOperationSemantics.IsStringAppend(addition) || addition is
            {
                OperatorKind: BinaryOperatorKind.Add, OperatorMethod: null, IsLifted: false,
                Type.SpecialType: SpecialType.System_Int32, Target.Type.SpecialType: SpecialType.System_Int32,
                Value.Type.SpecialType: SpecialType.System_Int32, InConversion.IsIdentity: true, OutConversion.IsIdentity: true
            }) && last.ArrayReference.Type is IArrayTypeSymbol
            {
                IsSZArray: true, ElementType.SpecialType: SpecialType.System_String or SpecialType.System_Int32
            } && last.Indices.Length == 1 && last.Indices[0] is IUnaryOperation
            {
                OperatorKind: UnaryOperatorKind.Hat, OperatorMethod: null,
                Operand.ConstantValue: { HasValue: true, Value: 1 }
            } lastIndex && CSharpOperationSemantics.IsBoundFrameworkType(lastIndex.Type, "System.Index", _context.Compilation ?? last.SemanticModel?.Compilation))
        { return ElementAccess(last, addition, block, depth, lastIndex: true); }
        return null;
    }

    // The modeled-struct place gate shared by the increment and compound
    // dispatch arms: a direct or captured field target on a mutable modeled
    // struct. The place walk itself lives in the StructValues partial.
    private TotalBodyValue? TryModeledStructPlaceMutation(IOperation operation, IrBlockId block, int depth)
    {
        var target = operation switch
        {
            IIncrementOrDecrementOperation increment => increment.Target,
            ICompoundAssignmentOperation compound => compound.Target,
            _ => null
        };
        if (target == null || DirectOrCapturedField(target) is not { } placeTarget ||
            !CSharpOperationSemantics.IsMutableModeledStruct(placeTarget.Field.ContainingType))
        { return null; }
        return ModeledStructPlaceMutation(operation, placeTarget, block, depth);
    }

    private TotalBodyValue? TryLowerStorageAndOperator(IOperation operation, IrBlockId block, int depth)
    {
        if (operation is IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ImplicitReceiver } &&
            _implicitReceiver is { } activeImplicitReceiver)
        { return new(activeImplicitReceiver, block, FrontendSubsetClassification.Exact); }
        if (depth < 256 && (_inClosedExtensionReceiver || InRootConstructionInitializer?.Invoke() == true) &&
            operation is ICoalesceOperation { ValueConversion.MethodSymbol: null } coalesce &&
            coalesce.Value.Type?.IsReferenceType == true && coalesce.WhenNull.Type?.IsReferenceType == true &&
            CSharpOperationSemantics.IsReferenceDomain(coalesce.Type))
        { return LowerCoalesceExpression(coalesce, block, depth); }
        if (operation is IFlowCaptureReferenceOperation thisReference && _context.IsThisCapture(thisReference.Id))
        {
            return _context.ThisValue() is { } self ? new(self, block, FrontendSubsetClassification.Exact)
                : Approximate(operation, block, FrontendAbstention.UnsupportedOperationKind);
        }
        if (depth < 256 && _context.CapturedField(operation) is { } capturedRead)
        {
            var owner = capturedRead.Field.ContainingType;
            if (!capturedRead.Field.IsStatic || ShadowCallSkeleton ||
                CSharpOperationSemantics.IsSupportedFieldRead(capturedRead.Field) ||
                FieldInitializationFree(capturedRead, owner) || IsInitializedOwnType(owner) ||
                IsInitializedAtEntry(owner))
            { return FieldRead(operation, capturedRead.Field, capturedRead.Instance, block, depth, captured: true); }
            var initializer = TakeUnknownOrLeadingInitializer(owner, capturedRead, includeGuarded: false);
            if (initializer != null)
            {
                var initialized = EmitOpaqueCall(operation, initializer, [], block, null, IrOpaqueCallEffects.All);
                return FieldRead(operation, capturedRead.Field, capturedRead.Instance, initialized.Continuation, depth, captured: true);
            }
            // Capturing the location did not create a value. A missing initializer
            // must never fall through to the ordinary value-capture path.
            if (IsThreadStaticCoalescingStore(capturedRead))
            { return Approximate(operation, block, FrontendAbstention.UnsupportedOperationKind); }
        }
        if (depth < 256 && _context.CapturedProperty(operation) is { } capturedPropertyRead)
        { return LowerBodyValue(capturedPropertyRead, block, depth + 1); }
        if (depth < 256 && operation is ISimpleAssignmentOperation { IsRef: false } volatileStore &&
            DirectOrCapturedField(volatileStore.Target) is { Field.IsVolatile: true } volatileTarget &&
            VolatileFieldWrite(volatileStore, volatileTarget, block, depth, captured: volatileStore.Target is not IFieldReferenceOperation) is { } volatileWritten)
        { return volatileWritten; }
        if (depth < 256 && operation is ISimpleAssignmentOperation { IsRef: false } capturedStore &&
            _context.CapturedField(capturedStore.Target) is { } capturedTarget &&
            (CSharpOperationSemantics.IsSupportedFieldWrite(BoundField(capturedTarget.Field), _context.Target.ContainingAssembly, simpleAssignment: true) ||
                (capturedTarget.Field.ContainingType.IsReferenceType || CSharpOperationSemantics.IsOpenStructConstructor(_context.Target)) &&
                CSharpOperationSemantics.IsConstructorReadOnlyStore(
                    BoundField(capturedTarget.Field), capturedTarget.Instance, _context.Target, _context.Target.ContainingAssembly) ||
                IsInitializedStaticWrite(capturedTarget.Field, simpleAssignment: true) ||
                IsThreadStaticCoalescingStore(capturedTarget) ||
                MayWriteUnknownInitializedStatic(capturedTarget.Field, simpleAssignment: true) ||
                MayWriteLeadingStatic(capturedTarget, capturedTarget.Field, simpleAssignment: true)))
        { return FieldWrite(capturedStore, capturedTarget, block, depth, captured: true); }
        if (depth < 256 && operation is IIncrementOrDecrementOperation incrementedField &&
            DirectOrCapturedField(incrementedField.Target) is { } incrementTarget &&
            IsMutableField(incrementTarget.Field, incrementTarget.Instance, allowUnknownInitializer: true,
                liftedIncrement: incrementedField.Target is IFieldReferenceOperation && IsLiftedIncrement(incrementedField),
                access: incrementTarget, allowAnyInstance: incrementedField.Target is IFieldReferenceOperation))
        { return FieldMutation(operation, incrementTarget, block, depth, captured: incrementedField.Target is not IFieldReferenceOperation); }
        if (depth < 256 && operation is IIncrementOrDecrementOperation &&
            TryModeledStructPlaceMutation(operation, block, depth) is { } placeIncremented)
        { return placeIncremented; }
        if (depth < 256 && operation is ISimpleAssignmentOperation { IsRef: false } propertyStore &&
            StoredProperty(propertyStore) is { Arguments.Length: 0 } setProperty &&
            (CSharpOperationSemantics.SetterField(setProperty.Property) is { } setField &&
                (CSharpOperationSemantics.IsSupportedFieldWrite(BoundField(setField), _context.Target.ContainingAssembly, simpleAssignment: true) ||
                    IsInitializedStaticWrite(setField, simpleAssignment: true) ||
                    HasNoPropertyAttributes(setProperty.Property) &&
                        (MayWriteUnknownInitializedStatic(setField, simpleAssignment: true) ||
                            MayWriteLeadingStatic(setProperty, setField, simpleAssignment: true)))
                ? (Field: setField, Valid: true)
                : IsStaticConstructorAutoPropertyStore(setProperty, out var staticAutoBacking)
                    ? (Field: staticAutoBacking!, Valid: true)
                    : default) is { Valid: true, Field: var resolvedSetField })
        { return FieldWrite(propertyStore, resolvedSetField, setProperty.Instance, block, depth, targetAccess: setProperty); }
        if (depth < 256 && operation is IIncrementOrDecrementOperation { Target: IPropertyReferenceOperation { Arguments.Length: 0 } incrementedProperty } propertyIncrement &&
            BackingPropertyMutationField(incrementedProperty, IsLiftedIncrement(propertyIncrement)) is { } incrementedBacking)
        { return FieldMutation(operation, incrementedProperty, incrementedBacking, incrementedProperty.Instance, block, depth); }
        if (depth < 256 && operation is ICompoundAssignmentOperation
            { OperatorMethod: null, Target: IPropertyReferenceOperation { Arguments.Length: 0 } compoundedProperty } propertyCompound &&
            !IsDelegateUpdate(propertyCompound) &&
            BackingPropertyMutationField(compoundedProperty) is { } compoundedBacking)
        { return FieldMutation(operation, compoundedProperty, compoundedBacking, compoundedProperty.Instance, block, depth); }
        if (depth < 256 && operation is ICompoundAssignmentOperation
            { OperatorMethod: { } fieldOperator, Target: IFieldReferenceOperation { Field.Type.TypeKind: TypeKind.Struct } target } fieldCompound &&
            IsImplicitThis(target.Instance) && CSharpOperationSemantics.IsSupportedFieldRead(target.Field) &&
            CSharpOperationSemantics.IsSupportedFieldWrite(BoundField(target.Field), _context.Target.ContainingAssembly, simpleAssignment: true) &&
            UserCompound(fieldCompound, fieldOperator, block, depth) is { } computed)
        {
            if (computed.Classification.IsExact)
            {
                Store(computed.Continuation, ReceiverWriteSite(operation, target.Instance), IrWriteRegion.Field,
                    target.Field, ImplicitReceiver(target.Instance), computed.Value);
            }
            return computed;
        }
        if (depth < 256 && operation is ICompoundAssignmentOperation compoundedField &&
            DirectOrCapturedField(compoundedField.Target) is { } compoundTarget &&
            IsMutableField(compoundTarget, allowUnknownInitializer: true,
                allowAnyInstance: compoundedField.Target is IFieldReferenceOperation ||
                    compoundTarget.Instance is { } capturedReceiver && _context.PinnedOperand(capturedReceiver) != null))
        { return FieldMutation(operation, compoundTarget, block, depth, captured: compoundedField.Target is not IFieldReferenceOperation,
            capturedId: (compoundedField.Target as IFlowCaptureReferenceOperation)?.Id); }
        if (depth < 256 && operation is ICompoundAssignmentOperation &&
            TryModeledStructPlaceMutation(operation, block, depth) is { } placeCompounded)
        { return placeCompounded; }
        if (depth < 256 && operation is IIncrementOrDecrementOperation or ICompoundAssignmentOperation &&
            PropertyMutation(operation, block, depth) is { } mutatedProperty)
        { return mutatedProperty; }
        if (depth < 256 && CSharpOperationSemantics.OpaqueTypeTestOperand(operation) is { } typeTestOperand)
        { return LowerOpaqueTypeTest(operation, typeTestOperand, block, depth); }
        if (depth < 256 && operation is IFieldReferenceOperation fieldRead &&
            (CSharpOperationSemantics.IsSupportedFieldRead(fieldRead.Field) ||
                AllowOpaqueCalls && !ShadowCallSkeleton &&
                (fieldRead.Instance != null && IsDynamicInstanceField(fieldRead.Field) ||
                    fieldRead.Field.IsStatic && fieldRead.Instance == null &&
                    fieldRead.Field.ContainingType.StaticConstructors.Length == 0 &&
                    CSharpOperationSemantics.IsStaticDynamicFieldReadAfterInitialization(fieldRead.Field))))
        { return FieldRead(operation, fieldRead.Field, fieldRead.Instance, block, depth); }
        if (depth < 256 && operation is IFieldReferenceOperation { Field.IsVolatile: true } volatileField &&
            VolatileFieldRead(volatileField, volatileField.Field, block, depth) is { } acquired)
        { return acquired; }
        if (depth < 256 && !ShadowCallSkeleton && operation is IFieldReferenceOperation { Field.IsStatic: true, Instance: null } initializedRead &&
            (CSharpOperationSemantics.IsStaticFieldReadAfterInitialization(initializedRead.Field) ||
                AllowOpaqueCalls && (CSharpOperationSemantics.IsStaticDynamicFieldReadAfterInitialization(initializedRead.Field) ||
                    IsValueUse(initializedRead) &&
                    CSharpOperationSemantics.IsThreadStaticValueRead(initializedRead.Field, _context.Target.ContainingAssembly))) &&
            TryReadInitializedField(initializedRead, initializedRead.Field, block, depth) is { } read)
        { return read; }
        if (depth < 256 && operation is IPropertyReferenceOperation { Arguments.Length: 0 } propertyRead &&
            BodyGetterField(propertyRead) is { } getterField)
        { return FieldRead(operation, getterField, propertyRead.Instance, block, depth); }
        if (depth < 256 && operation is IIsNullOperation { Operand: var nullable } &&
            (CSharpOperationSemantics.IsReferenceDomain(nullable.Type) || CSharpOperationSemantics.IsJaggedReference(nullable) ||
                AllowOpaqueCalls && nullable.Type?.TypeKind == TypeKind.Dynamic || CSharpOperationSemantics.IsMixedArrayType(nullable.Type)))
        {
            var value = LowerBodyValue(nullable, block, depth + 1);
            return value.Classification.IsExact
                ? new(_factory.Binary(IrBinaryOperator.Equal, value.Value, _factory.Null(value.Value.Type)), value.Continuation,
                    FrontendSubsetClassification.Exact)
                : value;
        }
        if (depth < 256 && operation is IIsPatternOperation { Value: { Type: ITypeParameterSymbol typeParameter } nullTested } nullPattern &&
            NullPatternPolarity(nullPattern.Pattern) is { } nullWhenTrue)
        { return TypeParameterNullTest(operation, nullTested, typeParameter, nullWhenTrue, block, depth); }
        if (depth < 256 && AllowOpaqueCalls && operation is IIsNullOperation { Operand: { Type: ITypeParameterSymbol { AllowsRefLikeType: false } testedType } testedValue })
        { return TypeParameterNullTest(operation, testedValue, testedType, nullWhenTrue: true, block, depth); }
        if (depth < 256 && operation is IIsPatternOperation floatingPattern && FloatingPattern(floatingPattern, block, depth) is { } floatingMatch)
        { return floatingMatch; }
        if (depth < 256 && operation is IIsPatternOperation { Value: var patternInput } isPattern &&
            (CSharpOperationSemantics.IsScalar(patternInput.Type) || CSharpOperationSemantics.IsReferenceDomain(patternInput.Type) ||
                (CSharpOperationSemantics.IsJaggedReference(patternInput) ||
                    AllowOpaqueCalls && patternInput.Type?.TypeKind == TypeKind.Dynamic ||
                    CSharpOperationSemantics.IsPointerType(patternInput.Type) || CSharpOperationSemantics.IsMixedArrayType(patternInput.Type)) &&
                NullPatternPolarity(isPattern.Pattern) != null))
        {
            var input = LowerBodyValue(patternInput, block, depth + 1);
            if (!input.Classification.IsExact)
            { return Approximate(operation, input.Continuation, input.Classification.Abstention); }
            if (patternInput.Type?.SpecialType == SpecialType.System_String &&
                isPattern.Pattern is IListPatternOperation stringList &&
                StringListWithTrailingSlice(stringList, input.Value, input.Continuation, depth + 1) is { } bound)
            { return bound; }
            if (BuiltInPattern(isPattern.Pattern, patternInput.Type!, input.Value, depth + 1, input.Continuation) is not { } matched)
            { return Approximate(operation, input.Continuation, FrontendAbstention.UnsupportedOperationKind); }
            var result = Capture(operation, new(matched, input.Continuation, FrontendSubsetClassification.Exact));
            if (isPattern.Pattern is IListPatternOperation { DeclaredSymbol: ILocalSymbol designation } designatedList)
            {
                BindPatternLocal(designatedList, designation, _factory.Conditional(result.Value, input.Value,
                    _factory.Null(input.Value.Type)), result.Continuation);
            }
            return result;
        }
        if (depth < 256 && operation is IImplicitIndexerReferenceOperation stringLast &&
            CSharpOperationSemantics.IsLastStringIndex(stringLast))
        { return LastStringIndex(stringLast, block, depth); }
        if (depth < 256 && operation is IImplicitIndexerReferenceOperation slice && StringSlice(slice, block, depth) is { } sliced)
        { return sliced; }
        if (depth < 256 && operation is IImplicitIndexerReferenceOperation implicitIndexer &&
            ImplicitIndexerRead(implicitIndexer, block, depth) is { } indexed)
        { return indexed; }
        if (depth < 256 && operation is ISimpleAssignmentOperation { IsRef: false, Target: IImplicitIndexerReferenceOperation builderTarget } builderStore &&
            StringBuilderFromEndStore(builderStore, builderTarget, block, depth) is { } storedCharacter)
        { return storedCharacter; }
        if (depth < 256 && TryLowerUserOperator(operation, block, depth) is { } userOperatorResult)
        { return userOperatorResult; }
        if (depth < 256 && operation is IParameterReferenceOperation primaryRead &&
            CapturedPrimaryParameter(primaryRead, block) is { } primaryValue)
        { return primaryValue; }
        if (depth < 256 && operation is IEventReferenceOperation eventRead &&
            FieldLikeEventRead(eventRead, block, depth) is { } eventValue)
        { return eventValue; }
        if (depth < 256 && operation is IEventAssignmentOperation eventAssignment &&
            EventSubscription(eventAssignment, block, depth) is { } subscribed)
        { return subscribed; }
        return null;
    }

    private TotalBodyValue LowerOrdinaryValue(IOperation operation, IrBlockId block, int depth)
    {
        var rejected = Reject(operation, depth);
        if (rejected != FrontendAbstention.None)
        {
            return Approximate(operation, block, rejected);
        }
        if (TryLeaf(operation, TotalParameterState.Current, out var leaf))
        {
            // A literal value is immutable and cannot change while later subexpressions are evaluated.
            if (CompactIr
                ? IsImmutableLiteralUse(operation)
                : operation is ILiteralOperation { Parent: IArgumentOperation { Parent: IInvocationOperation call } } && IsChainReceiver(call))
            { return new(leaf!, block, FrontendSubsetClassification.Exact); }
            var parts = operation is IFlowCaptureReferenceOperation capture
                ? _context.ConcatenationOperands(capture.Id) : default;
            return Capture(operation, new(leaf!, block, FrontendSubsetClassification.Exact, parts));
        }
        switch (operation)
        {
            case IParenthesizedOperation parenthesized:
                return LowerBodyValue(parenthesized.Operand, block, depth + 1);
            case ISimpleAssignmentOperation { IsRef: false, Target: IDiscardOperation } assignment:
                return LowerBodyValue(assignment.Value, block, depth + 1);
            case ISimpleAssignmentOperation { IsRef: false } assignment when TryStorage(assignment.Target, out var target) ||
                _context.CapturedStorage(assignment.Target) is { } captured && (target = captured) == captured:
                {
                    var right = _context.ConcreteArray(assignment.Target) != null
                        ? LowerReceiverValue(assignment.Value, block, depth + 1)
                        : LowerBodyValue(assignment.Value, block, depth + 1);
                    if (right.Classification.IsExact)
                    { StoreLocal(operation, assignment.Target, target, right); }
                    return right;
                }
            case ISimpleAssignmentOperation { IsRef: false, Target: IFieldReferenceOperation field } assignment
                when CSharpOperationSemantics.IsSupportedFieldWrite(BoundField(field.Field), _context.Target.ContainingAssembly, simpleAssignment: true) ||
                    IsInitializedStaticWrite(field.Field, simpleAssignment: true) ||
                    MayWriteUnknownInitializedStatic(field.Field, simpleAssignment: true) ||
                    MayWriteLeadingStatic(field, field.Field, simpleAssignment: true) ||
                    CSharpOperationSemantics.IsConstructorReadOnlyStore(BoundField(field.Field), field.Instance, _context.Target,
                        _context.Target.ContainingAssembly):
                return FieldWrite(assignment, field, block, depth);
            case ISimpleAssignmentOperation { IsRef: false } assignment
                when StoredProperty(assignment) is { Arguments.Length: 0 } property &&
                    (CSharpOperationSemantics.GetOnlyAutoPropertyField(property.Property) ??
                        CSharpOperationSemantics.StructAutoPropertyField(property.Property)) is { } backing &&
                    CSharpOperationSemantics.IsConstructorReadOnlyStore(BoundField(backing), property.Instance, _context.Target,
                        _context.Target.ContainingAssembly):
                return FieldWrite(assignment, BoundField(backing), property.Instance, block, depth);
            case ICompoundAssignmentOperation { Target: IFlowCaptureReferenceOperation variableCapture } capturedCompound
                when _context.CapturedStorage(variableCapture) is { } capturedVariable:
                return Compound(capturedCompound, capturedVariable, block, depth, variableCapture);
            case IIncrementOrDecrementOperation increment when TryStorage(increment.Target, out var target):
                return Increment(increment, target, block);
            case ICompoundAssignmentOperation compound when TryStorage(compound.Target, out var target):
                return Compound(compound, target, block, depth);
            case IConditionalOperation { WhenFalse: { } whenFalse } conditional:
                return Conditional(operation, conditional.Condition, conditional.WhenTrue, whenFalse, block, depth);
            case IBinaryOperation { OperatorKind: BinaryOperatorKind.ConditionalAnd or BinaryOperatorKind.ConditionalOr } binary:
                return Lazy(binary, block, depth);
            case IConversionOperation conversion:
                return ApplyBody(operation, [LowerBodyValue(conversion.Operand, block, depth + 1)]);
            case IPropertyReferenceOperation { Instance: { } receiver }:
                return ApplyBody(operation, [LowerBodyValue(receiver, block, depth + 1)]);
            case IArrayElementReferenceOperation { Indices.Length: 1 } access:
                {
                    var array = LowerBodyValue(access.ArrayReference, block, depth + 1);
                    var index = LowerBodyValue(access.Indices[0], array.Continuation, depth + 1);
                    var elementRead = ApplyBody(operation, [array, index]);
                    return PinElementReads && elementRead.Classification.IsExact ? Pin(operation, elementRead) : elementRead;
                }
            case IUnaryOperation unary:
                return ApplyBody(operation, [LowerBodyValue(unary.Operand, block, depth + 1)]);
            case IBinaryOperation binary:
                {
                    var operands = CSharpOperationSemantics.EqualityOperands(binary);
                    var left = LowerBodyValue(operands.Left, block, depth + 1);
                    var right = LowerBodyValue(operands.Right, left.Continuation, depth + 1);
                    return ApplyBody(operation, [left, right]);
                }
            case ICaughtExceptionOperation { Type.TypeKind: TypeKind.Class or TypeKind.TypeParameter } caught:
                return CaughtException(caught, block);
            default:
                return Approximate(operation, block, FrontendAbstention.UnsupportedOperationKind);
        }
    }

    private static bool IsImmutableLiteralUse(IOperation operation)
    {
        return operation is ILiteralOperation
        {
            Parent: IArgumentOperation or IReturnOperation or IArrayInitializerOperation or ICollectionExpressionOperation
        } || operation is ILiteralOperation { Parent: ISimpleAssignmentOperation assignment } && assignment.Value == operation;
    }

    private TotalBodyValue Pin(IOperation operation, TotalBodyValue value)
    {
        value = RepositoryParameterGuard.ValidateInitialized(value, value.Value is null || value.Continuation.IsDefault, nameof(value), "Value must be initialized.");
        var pinned = _context.Temporary(value.Value.Type);
        _builder!.Assign(value.Continuation, _context.Site(operation), pinned, value.Value);
        return new(_factory.Variable(pinned), value.Continuation, value.Classification);
    }

    private TotalBodyValue AllocateCapturedDelegate(IOperation operation, IrTerm receiver, IrBlockId block)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        var type = _context.Type(operation.Type);
        var target = _context.Temporary(type);
        _builder!.Allocate(block, _context.InstanceDelegateAllocationSite(operation), type, target);
        var field = _factory.GetOrCreateMember(_factory.CreateIdentity(), _factory.ObjectType,
            IrDelegateCaptureSite.TargetFieldName, _factory.ObjectType, false);
        _builder.FieldStore(block, _context.FreshWriteSite(operation), IrWriteRegion.Field,
            AsObject(_factory.Variable(target)), field, AsObject(receiver));
        return new(_factory.Variable(target), block, FrontendSubsetClassification.Exact);
    }

    internal TotalBodyValue AllocateValue(IOperation operation, IrBlockId block)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        operation = RepositoryParameterGuard.NotNull(operation, nameof(operation));
        var type = _context.Type(operation.Type);
        var target = _context.Temporary(type);
        var site = operation is IDelegateCreationOperation creation &&
            CSharpOperationSemantics.IsStaticExplicitDelegateCreation(creation) &&
            DelegateBinding?.Invoke(((IMethodReferenceOperation)creation.Target).Method) == true
            ? _context.StaticDelegateAllocationSite(operation) : _context.Site(operation);
        _builder!.Allocate(block, site, type, target);
        if (TryAllocationRuntimeType(operation, out var runtime))
        {
            var runtimeType = _context.Type(runtime);
            RuntimeTypeRelations.RegisterRuntime(_factory, _context.Compilation, runtimeType, runtime, box: false);
            _factory.RegisterAllocationRuntimeType(site, runtimeType);
        }
        return new(_factory.Variable(target), block, FrontendSubsetClassification.Exact);
    }

    private TotalBodyValue LowerInitializingMethodGroup(IOperation operation, IDelegateCreationOperation creation, IrBlockId block)
    {
        const string boundary = "method-group-init";
        var site = _context.OpaqueCallSite(operation, IrOpaqueCallEffects.All, boundary);
        var throws = _context.Temporary(_factory.BooleanType);
        var member = _factory.GetOrCreateMember(_factory.CreateIdentity(), _factory.ObjectType,
            IrOpaqueCallSite.MemberName(boundary), _factory.BooleanType, true);
        _builder!.Call(block, site, null, member, null);
        var value = _context.Temporary(_context.Type(creation.Type));
        if (CompactIr)
        {
            _builder.Havoc(block, site, IrHavocKind.Variables, IrHavocOrigin.Approximation, [throws, value]);
            var normal = ApplyFaults(operation, [new(IrExceptionKind.Unknown, _factory.Variable(throws))], block);
            return new(_factory.Variable(value), normal, FrontendSubsetClassification.Exact);
        }
        _builder.Havoc(block, site, IrHavocKind.Variables, IrHavocOrigin.Approximation, throws);
        _builder.Havoc(block, site, IrHavocKind.Variables, IrHavocOrigin.Approximation, value);
        return ApplyRule(operation, new TotalScalarRule(_factory.Variable(value), [new(IrExceptionKind.Unknown, _factory.Variable(throws))],
            FrontendSubsetClassification.Exact), block);
    }

    private TotalBodyValue LowerStringConcatenation(IOperation operation, IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        var rejected = Reject(operation, depth);
        if (rejected != FrontendAbstention.None)
        { return Approximate(operation, block, rejected); }
        if (operation.ConstantValue is { HasValue: true, Value: string text })
        { return Capture(operation, new(_factory.String(text), block, FrontendSubsetClassification.Exact)); }
        var spliced = CSharpOperationSemantics.IsConcatenationOperand(operation.Syntax) || IsSplicedHole(operation);
        if (spliced && operation.Parent != null && CSharpOperationSemantics.IdentityCastConcatenation(operation.Parent) != null)
        { return Approximate(operation, block, FrontendAbstention.UnsupportedOperationKind); }
        var leaves = ImmutableArray.CreateBuilder<IOperation>();
        var handled = CollectSplicedOperands(operation, depth, leaves);
        var joinedPrefix = operation.Parent is IFlowCaptureOperation capture && _joinedHandlers?.ContainsKey(capture.Id) == true;
        handled |= joinedPrefix;
        var deferred = operation.Parent is IFlowCaptureOperation && (joinedPrefix || spliced && !handled);
        return ConcatenateLeaves(operation, leaves.ToImmutable(), block, depth, deferred, handled);
    }

    private bool IsSplicedHole(IOperation operation)
    {
        return CSharpOperationSemantics.IsSplicedHole(operation.Syntax,
            _context.Compilation ?? operation.SemanticModel?.Compilation);
    }

    private bool CollectSplicedOperands(IOperation current, int nesting, ImmutableArray<IOperation>.Builder leaves)
    {
        Spend?.Invoke();
        if (nesting < 256 && CSharpOperationSemantics.IsEmittedConcatenation(current) && !current.ConstantValue.HasValue)
        {
            var binary = (IBinaryOperation)current;
            var left = CollectSplicedOperands(binary.LeftOperand, nesting + 1, leaves);
            if (IsIndependentHandler(binary.RightOperand))
            {
                leaves.Add(binary.RightOperand);
                return left;
            }
            var right = CollectSplicedOperands(binary.RightOperand, nesting + 1, leaves);
            return left || right;
        }
        else if (nesting < 256 && CSharpOperationSemantics.IdentityCastConcatenation(current) is { } castConcatenation)
        { return CollectSplicedOperands(castConcatenation, nesting + 1, leaves); }
        else if (nesting < 256 && current is IInterpolatedStringOperation { ConstantValue.HasValue: false } interpolated &&
            CSharpOperationSemantics.StringOnlyInterpolationOperands(interpolated) is { IsDefault: false } operands)
        {
            // With no handler, Roslyn splices even long string-only interpolations
            // into the surrounding concatenation and checks its length at the end.
            var handled = JoinedPrefix(interpolated) != null ||
                interpolated.Parts.Length > 4 && !LacksInterpolationHandler(interpolated);
            foreach (var operand in operands)
            { handled |= CollectSplicedOperands(operand, nesting + 1, leaves); }
            return handled;
        }
        else
        { leaves.Add(current); }
        return false;
    }

    private TotalBodyValue ConcatenateLeaves(IOperation operation, ImmutableArray<IOperation> leaves, IrBlockId block, int depth,
        bool deferred, bool handled, IrTerm? prefix = null)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        RepositoryParameterGuard.RequireInitialized(leaves.IsDefault, nameof(leaves), "Array must be initialized.");
        if (handled && HasSourceHandler(_context.Compilation ?? operation.SemanticModel?.Compilation))
        { return Approximate(operation, block, FrontendAbstention.UnsupportedInvocationShape); }
        var checkedThrough = -1;
        if (handled && leaves.Skip(2).Any(HasHoistedValue))
        {
            var (interpolation, offset) = FindHoistedInterpolation(operation);
            if (interpolation == null ||
                CSharpOperationSemantics.StringOnlyInterpolationOperands(interpolation) is not { IsDefault: false } parts)
            { return Approximate(operation, block, FrontendAbstention.UnsupportedControlFlow); }
            var lastHoisted = LastHoistedPart(interpolation);
            if (lastHoisted < 0 || leaves.Length < offset + lastHoisted ||
                !leaves.Skip(offset).Take(lastHoisted).SequenceEqual(parts.Take(lastHoisted)) ||
                !CanPlanStringPrefix(interpolation, lastHoisted) ||
                !interpolation.Parts.Take(lastHoisted).OfType<IInterpolationOperation>().All(IsAppended))
            { return Approximate(operation, block, FrontendAbstention.UnsupportedControlFlow); }
            var hoistedLeaves = ImmutableArray.CreateBuilder<IOperation>();
            _ = CollectSplicedOperands(parts[lastHoisted], depth, hoistedLeaves);
            checkedThrough = offset + lastHoisted + hoistedLeaves.Count - 1;
        }
        var operands = ImmutableArray.CreateBuilder<IrTerm>();
        var constant = ImmutableArray.CreateBuilder<string>();
        if (prefix != null)
        { operands.Add(prefix); }
        for (var index = 0; index < leaves.Length; index++)
        {
            var leaf = leaves[index];
            if (handled && index >= 2 && index > checkedThrough && !leaf.ConstantValue.HasValue &&
                leaf is not (IParameterReferenceOperation or ILocalReferenceOperation))
            {
                FlushConstant();
                block = ExceedsMaximumStringLength(leaf, operands.ToImmutable(), block, label: "interpolation:prefix");
            }
            var value = ConcatenationOperand(leaves, index, block, depth, deferred);
            if (!value.Classification.IsExact)
            { return value; }
            block = value.Continuation;
            if (!value.ConcatenationOperands.IsDefault)
            {
                foreach (var part in value.ConcatenationOperands)
                {
                    if (part is IrStringTerm textPart)
                    { constant.Add(_factory.GetString(textPart.Value)); }
                    else
                    {
                        FlushConstant();
                        operands.Add(part);
                    }
                }
            }
            else if (leaf.ConstantValue.HasValue && leaf.ConstantValue.Value is null or string)
            { if (leaf.ConstantValue.Value is string constantText) { constant.Add(constantText); } }
            else
            {
                FlushConstant();
                operands.Add(deferred && handled ? Pin(leaf, value).Value : value.Value);
            }
        }
        FlushConstant();
        if (operands.Count > MaximumConcatenationOperands || operands.Count == 0)
        { return Approximate(operation, block, FrontendAbstention.UnsupportedOperationKind); }
        if (deferred && handled)
        {
            if (operation.Parent is not IFlowCaptureOperation capture || _joinedHandlers?.TryGetValue(capture.Id, out var right) != true)
            { return Approximate(operation, block, FrontendAbstention.UnsupportedOperationKind); }
            var initial = right.Parts[0] is IInterpolatedStringTextOperation literal ? ((string)literal.Text.ConstantValue.Value!).Length : 0;
            block = ExceedsMaximumStringLength(operation, operands.ToImmutable(), block, initial, "interpolation:prefix");
        }
        var buffered = handled || operands.Count > 4;
        if (buffered && !deferred)
        { return BufferedConcatenation(operation, operands.ToImmutable(), block); }
        if (operands.Count == 1 && !deferred)
        {
            return Capture(operation, new(CoalesceEmptyString(operands[0]), block, FrontendSubsetClassification.Exact));
        }
        if (operands.Count == 1)
        { operands.Insert(0, _factory.String("")); }
        return CaptureStringConcatenation(operation, operands.ToImmutable(), block, deferred);

        void FlushConstant()
        {
            var text = string.Concat(constant.ToImmutable());
            if (text.Length != 0)
            {
                operands.Add(_factory.String(text));
            }
            constant.Clear();
        }
    }

    private (IInterpolatedStringOperation? Interpolation, int Offset) FindHoistedInterpolation(IOperation operation)
    {
        var current = operation;
        while (current is IBinaryOperation binary && CSharpOperationSemantics.IsEmittedConcatenation(binary))
        {
            if (binary.RightOperand is IInterpolatedStringOperation right && JoinedPrefix(right) != null)
            { return (right, 1); }
            if (HasHoistedValue(binary.RightOperand))
            { return (null, 0); }
            current = binary.LeftOperand;
        }
        return (current as IInterpolatedStringOperation, 0);
    }

    private IrTerm CoalesceEmptyString(IrTerm operand)
    {
        return _factory.Conditional(_factory.Binary(IrBinaryOperator.Equal, operand, _factory.Null(operand.Type)),
            _factory.String(""), operand);
    }

    private TotalBodyValue CaptureStringConcatenation(IOperation operation, ImmutableArray<IrTerm> operands, IrBlockId block,
        bool deferred = false)
    {
        RepositoryParameterGuard.RequireInitialized(operands.IsDefault, nameof(operands), "Array must be initialized.");
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        var site = _context.Site(operation);
        var allocation = _builder!.CreateBlock("concat:allocate");
        var join = _builder.CreateBlock("concat:join");
        _builder.Branch(block, site, deferred ? _factory.Boolean(false) :
            CSharpOperationSemantics.StringConcatenationAllocates(_factory, operands), allocation, join);
        allocation = ExceedsMaximumStringLength(operation, operands, allocation);
        _builder.Allocate(allocation, site, _factory.StringType);
        _builder.Goto(allocation, site, join);
        var result = operands[0];
        foreach (var operand in operands.Skip(1))
        { result = CSharpOperationSemantics.StringConcat(_factory, result, operand).Value; }
        return Capture(operation, new(result, join, FrontendSubsetClassification.Exact,
            deferred ? operands : default), site);
    }

    private TotalBodyValue BufferedConcatenation(IOperation operation, ImmutableArray<IrTerm> operands, IrBlockId block)
    {
        RepositoryParameterGuard.RequireInitialized(operands.IsDefault, nameof(operands), "Array must be initialized.");
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        var site = _context.Site(operation);
        var allocation = _builder!.CreateBlock("concat:allocate");
        var join = _builder.CreateBlock("concat:join");
        var buffer = _context.Temporary(_factory.BooleanType);
        _builder.Havoc(block, site, IrHavocKind.Variables, IrHavocOrigin.Approximation, buffer);
        IrTerm allocates = _factory.Variable(buffer);
        foreach (var operand in operands)
        {
            allocates = _factory.Binary(IrBinaryOperator.OrElse, allocates,
                _factory.Binary(IrBinaryOperator.GreaterThan, _factory.Length(operand), _factory.Integer(_factory.IntegerType, 0)));
        }
        _builder.Branch(block, site, allocates, allocation, join);
        allocation = ExceedsMaximumStringLength(operation, operands, allocation);
        _builder.Allocate(allocation, site, _factory.StringType);
        _builder.Goto(allocation, site, join);
        var built = _context.Temporary(_factory.StringType);
        _builder.Havoc(join, site, IrHavocKind.Variables, IrHavocOrigin.Approximation, built);
        var result = _factory.Variable(built);
        // Keep the handler's frozen operands for the enclosing length check.
        // With more than four pieces the enclosing result is also buffered.
        var pieces = operands.Length > 4 && IsIndependentHandler(operation) ? operands : default;
        return Capture(operation, new(_factory.Conditional(
            _factory.Binary(IrBinaryOperator.Equal, result, _factory.Null(_factory.StringType)), _factory.String(""), result),
            join, FrontendSubsetClassification.Exact, pieces));
    }

    private const int MaximumConcatenationOperands = 64;

    private const int MaximumStringLength = 0x3FFFFFDF;

    private IrBlockId ExceedsMaximumStringLength(IOperation operation, ImmutableArray<IrTerm> operands, IrBlockId block,
        int reserved = 0, string label = "concat:beyond-maximum-length")
    {

        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        RepositoryParameterGuard.RequireInitialized(operands.IsDefault, nameof(operands), "Array must be initialized.");
        IrTerm remaining = _factory.Integer(MaximumStringLength - reserved);
        IrTerm exceeds = _factory.Boolean(false);
        foreach (var operand in operands)
        {
            var length = _factory.Length(operand);
            exceeds = _factory.Binary(IrBinaryOperator.OrElse, exceeds,
                _factory.Binary(IrBinaryOperator.GreaterThan, length, remaining));
            remaining = _factory.Binary(IrBinaryOperator.Subtract, remaining, length);
        }
        return MayFault(operation, exceeds, label, block);
    }

    internal TotalBodyValue LowerDiscardedInstanceFieldMutation(IIncrementOrDecrementOperation operation, IrBlockId block)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        operation = RepositoryParameterGuard.NotNull(operation, nameof(operation));
        var field = (IFieldReferenceOperation)operation.Target;
        IrTerm? receiver = null;
        var implicitThis = IsImplicitThis(field.Instance);
        if ((implicitThis ? _context.Receiver != null : field.Instance != null) && !ApproximateElementReads && FieldMember(field.Field) != null)
        { return FieldMutation(operation, field, block, 1); }
        if (!implicitThis)
        {
            if (field.Instance == null)
            { return Approximate(operation, block, FrontendAbstention.UnsupportedOperationKind); }
            var instance = LowerBodyValue(field.Instance, block, 1);
            if (!instance.Classification.IsExact)
            { return Approximate(operation, instance.Continuation, instance.Classification.Abstention); }
            receiver = instance.Value;
            block = instance.Continuation;
        }
        var result = ApplyRule(operation, CSharpOperationSemantics.FieldWrite(_factory, _factory.Integer(0), receiver), block);
        WriteFieldEffect(result.Continuation, ReceiverWriteSite(operation, field.Instance), receiver ?? ImplicitReceiver(field.Instance));
        return result;
    }
    private TotalBodyValue SplitWithSeparators(IInvocationOperation split, ICollectionExpressionOperation separators, IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        var receiver = LowerBodyValue(split.Instance!, block, depth + 1);
        if (!receiver.Classification.IsExact)
        { return Approximate(split, receiver.Continuation, receiver.Classification.Abstention); }
        receiver = Pin(split.Instance!, receiver);
        block = receiver.Continuation;
        var values = ImmutableArray.CreateBuilder<IrTerm>(separators.Elements.Length);
        foreach (var element in separators.Elements)
        {
            var lowered = LowerBodyValue(element, block, depth + 1);
            if (!lowered.Classification.IsExact)
            { return Approximate(split, lowered.Continuation, lowered.Classification.Abstention); }
            block = lowered.Continuation;
            values.Add(Pin(element, lowered.Value, block));
        }
        block = CheckReceiver(split, receiver.Value, block);
        return EmitOpaqueCall(split, split.TargetMethod, values.MoveToImmutable(), block, null, IrOpaqueCallEffects.All);
    }

    private TotalBodyValue? RuntimeBoxBody(IInvocationOperation invocation, IrBlockId block, int depth)
    {
        var method = invocation.TargetMethod;
        if (method is not
            {
                Name: "Box", IsStatic: true, Arity: 0, ReturnType.SpecialType: SpecialType.System_Object,
                Parameters.Length: 2
            } ||
            ShadowCallSkeleton || RootBody?.Invoke() == false || InConstructionInitializer?.Invoke() == true ||
            method.Parameters[0] is not { RefKind: RefKind.Ref, Type.SpecialType: SpecialType.System_Byte } ||
            method.Parameters[1].RefKind != RefKind.None ||
            !CSharpOperationSemantics.IsBoundFrameworkType(method.ContainingType, "System.Runtime.CompilerServices.RuntimeHelpers", _context.Compilation) ||
            !CSharpOperationSemantics.IsBoundFrameworkType(method.Parameters[1].Type, "System.RuntimeTypeHandle", _context.Compilation) ||
            invocation.Arguments.Length != 2 || invocation.Arguments[0] is not
            {
                Parameter.Ordinal: 0,
                Value: IInvocationOperation
                {
                    TargetMethod:
                    {
                        Name: "GetArrayDataReference", IsStatic: true, Arity: 1, ReturnsByRef: true,
                        ReturnType.SpecialType: SpecialType.System_Byte
                    } reference,
                    Arguments.Length: 1
                } address
            } || address.Arguments[0].Value is not { Type: IArrayTypeSymbol { IsSZArray: true, ElementType.SpecialType: SpecialType.System_Byte } } array ||
            !CSharpOperationSemantics.IsBoundFrameworkType(reference.ContainingType, "System.Runtime.InteropServices.MemoryMarshal", _context.Compilation) ||
            RoslynVersionCompatibility.CheckDispatch(address, _context.Compilation) == CompilerSupport.Unsupported ||
            MetadataCallee?.Invoke(method) != null || MetadataCallee?.Invoke(reference) != null)
        { return null; }
        var buffer = LowerBodyValue(array, block, depth + 1);
        if (!buffer.Classification.IsExact)
        { return Approximate(invocation, buffer.Continuation, buffer.Classification.Abstention); }
        buffer = Pin(array, buffer);
        block = CheckReceiver(address, buffer.Value, buffer.Continuation);
        var handle = LowerBodyValue(invocation.Arguments[1].Value, block, depth + 1);
        if (!handle.Classification.IsExact)
        { return Approximate(invocation, handle.Continuation, handle.Classification.Abstention); }
        return EmitOpaqueCall(invocation, method, [buffer.Value, handle.Value], handle.Continuation, null, IrOpaqueCallEffects.All);
    }

    internal bool IsValueCopyUse(IOperation operation)
    {
        operation = RepositoryParameterGuard.NotNull(operation, nameof(operation));
        if (operation is not (IInvocationOperation or IPropertyReferenceOperation))
        { return false; }
        var current = operation;
        while (current.Parent is IParenthesizedOperation parenthesized)
        { current = parenthesized; }
        return current.Parent switch
        {
            ISimpleAssignmentOperation { IsRef: false } assignment => ReferenceEquals(assignment.Value, current),
            IArgumentOperation { ArgumentKind: ArgumentKind.Explicit, Parameter.RefKind: RefKind.None } argument =>
                ReferenceEquals(argument.Value, current),
            IReturnOperation returned => ReferenceEquals(returned.ReturnedValue, current) &&
                !ReturnsByRefOrReadonly(_context.Target),
            IBinaryOperation or IUnaryOperation or IConversionOperation or IIsNullOperation or
                IIsTypeOperation or IIsPatternOperation or IDiscardOperation => true,
            IConditionalOperation { IsRef: false } => true,
            IFieldReferenceOperation field => ReferenceEquals(field.Instance, current) && operation.Type?.IsReferenceType == true,
            IPropertyReferenceOperation property => ReferenceEquals(property.Instance, current) && operation.Type?.IsReferenceType == true,
            IInvocationOperation call => ReferenceEquals(call.Instance, current) && operation.Type?.IsReferenceType == true,
            _ => false
        };
    }

    private TotalBodyValue? OpaqueCall(IOperation operation, IMethodSymbol method, IOperation? instance,
        ImmutableArray<IArgumentOperation> arguments, IrBlockId block, int depth, IOperation? assigned = null,
        ImmutableArray<(int Ordinal, IrVarId? Local)> validatedReferences = default, bool sourceAccessor = false,
        bool allowReferenceReturn = false)
    {
        if (!AllowOpaqueCalls)
        { return null; }
        var dispatched = method.IsVirtual || method.IsAbstract || method.IsOverride || method.ContainingType.TypeKind == TypeKind.Interface;
        var unknownCall = dispatched || sourceAccessor || IsSynthesizedRecordCall(method);
        var returnsByRef = ReturnsByRefOrReadonly(method);
        var copiedRefReturn = assigned == null && returnsByRef &&
            method.ContainingType.TypeKind is TypeKind.Class or TypeKind.Interface &&
            !method.ReturnType.IsRefLikeType && IsValueCopyUse(operation);
        var byRefPropertyRead = returnsByRef &&
            assigned == null && method.DeclaringSyntaxReferences.IsEmpty &&
            operation is IPropertyReferenceOperation propertyReference &&
            SymbolEqualityComparer.Default.Equals(propertyReference.Property.GetMethod, method) &&
            !IsAdmittedSpanElement(propertyReference) && !IsAdmittedSpanEnumeratorCurrent(propertyReference) &&
            IsByRefPropertyValueUse(propertyReference, method.ReturnsByRefReadonly);
        if (!method.DeclaringSyntaxReferences.IsEmpty && !unknownCall ||
            method.MethodKind == MethodKind.Constructor &&
                SymbolEqualityComparer.Default.Equals(method.ContainingAssembly, _context.Target.ContainingAssembly) ||
            IsSharpProofApi(method.ContainingNamespace) ||
            !allowReferenceReturn && !copiedRefReturn && !byRefPropertyRead && returnsByRef || method.IsStatic != (instance == null) ||
            instance != null && !CSharpOperationSemantics.IsValueDomain(instance.Type) &&
                !(instance.Type is IArrayTypeSymbol { IsSZArray: false } && CSharpOperationSemantics.IsAdmittedArray(instance.Type)) ||
            !method.ReturnsVoid && !CSharpOperationSemantics.IsValueDomainOrDynamic(method.ReturnType) &&
                !(allowReferenceReturn && returnsByRef &&
                    CSharpOperationSemantics.IsAdmittedArray(method.ReturnType)) &&
                !(operation is IInvocationOperation or IPropertyReferenceOperation && _context.SupportsArray(operation)) ||
            assigned != null && !CSharpOperationSemantics.IsValueDomainOrDynamic(assigned.Type) &&
                !CSharpOperationSemantics.IsNestedVector(assigned.Type))
        { return null; }
        var hasOutParameter = false;
        foreach (var parameter in method.Parameters)
        {
            if (parameter.RefKind == RefKind.None)
            { continue; }
            var isOut = parameter.RefKind == RefKind.Out;
            if (isOut)
            { hasOutParameter = true; }
            var refOrIn = parameter.RefKind is RefKind.Ref or RefKind.In;
            var admittedRef = isOut ||
                refOrIn && !validatedReferences.IsDefault ||
                parameter.RefKind.IsReadOnlyParameter() && arguments.Any(argument =>
                    argument.Parameter?.Ordinal == parameter.Ordinal && argument.ArgumentKind == ArgumentKind.DefaultValue) ||
                refOrIn && CSharpOperationSemantics.IsInterpolatedStringHandler(parameter.Type) &&
                    parameter.Type.DeclaringSyntaxReferences.IsEmpty &&
                    arguments.Any(argument => argument.Parameter?.Ordinal == parameter.Ordinal &&
                        argument.Value is IFlowCaptureReferenceOperation) ||
                parameter.RefKind == RefKind.RefReadOnlyParameter && !validatedReferences.IsDefault &&
                    ContainsOrdinal(validatedReferences, parameter.Ordinal);
            if (!admittedRef || !CSharpOperationSemantics.IsValueDomain(parameter.Type))
            { return null; }
        }
        var hasExpandedArray = false;
        var invalidArgument = false;
        foreach (var argument in arguments)
        {
            var expanded = IsExpandedArray(argument);
            var expandedCollection = IsExpandedCollection(argument);
            invalidArgument |= argument.Parameter == null ||
                argument.ArgumentKind is not (ArgumentKind.Explicit or ArgumentKind.DefaultValue) && !expanded && !expandedCollection;
            hasExpandedArray |= expanded;
        }
        if (invalidArgument || MayMutateStructPlace(method, instance))
        { return null; }
        if (hasExpandedArray &&
            (IsForkJoinJoin(method) ||
                !dispatched && MetadataCallee?.Invoke(method) != null))
        { return null; }
        var outputs = validatedReferences.IsDefault ? ImmutableArray<(int Ordinal, IrVarId? Local)>.Empty : validatedReferences;
        if (validatedReferences.IsDefault && hasOutParameter)
        {
            // The compiler owns a handler passed by reference. Only user-visible
            // outputs require address validation and invalidation by this call.
            var outputsToCheck = arguments.RemoveAll(static argument =>
                argument.Parameter is { RefKind: RefKind.Ref } parameter &&
                argument.Value is IFlowCaptureReferenceOperation { Syntax: Microsoft.CodeAnalysis.CSharp.Syntax.InterpolatedStringExpressionSyntax } &&
                CSharpOperationSemantics.IsInterpolatedStringHandler(parameter.Type));
            if (OutArgumentStorage?.Invoke(outputsToCheck) is not { } storage)
            { return null; }
            outputs = storage;
        }
        IrTerm? receiver = null;
        var structSelfCall = instance is IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance } &&
            !_context.Target.IsStatic && _context.Target.ContainingType.TypeKind == TypeKind.Struct;
        if (instance != null && !IsImplicitThis(instance) && !structSelfCall)
        {
            var lowered = LowerBodyValue(instance, block, depth + 1);
            if (!lowered.Classification.IsExact)
            { return Approximate(operation, lowered.Continuation, lowered.Classification.Abstention); }
            receiver = validatedReferences.IsDefault && !sourceAccessor ? lowered.Value : Pin(instance, lowered.Value, lowered.Continuation);
            block = lowered.Continuation;
        }
        var preconditions = unknownCall || !outputs.IsEmpty ? null : MetadataCallee?.Invoke(method);
        var values = ImmutableArray.CreateBuilder<IrTerm>(arguments.Length + (assigned != null ? 1 : 0));
        values.Count = arguments.Length + (assigned != null ? 1 : 0);
        var ordered = OrderOpaqueArguments(arguments);
        for (var step = 0; step < arguments.Length; step++)
        {
            var index = ordered == null ? step : ordered[step];
            var argument = arguments[index];
            if (argument.Parameter!.RefKind == RefKind.Out)
            {
                if (!validatedReferences.IsDefault && HeapArgumentAddress(argument.Value, block, depth + 1) is { } address)
                {
                    if (!address.Classification.IsExact)
                    { return address; }
                    block = address.Continuation;
                }
                values[index] = CSharpOperationSemantics.DefaultValue(_factory, _context.Type(argument.Parameter.Type));
                continue;
            }
            if (IsRefOrReadOnlyParameter(argument.Parameter.RefKind) &&
                FindOutputLocal(outputs, argument.Parameter.Ordinal) is { } variable)
            {
                values[index] = _factory.Variable(variable);
                continue;
            }
            var lowered = IsExpandedArray(argument)
                ? LowerExpandedArray((IArrayCreationOperation)argument.Value, block, depth + 1)
                : (preconditions == null && !IsForkJoinJoin(method)
                    ? TryLowerReferenceArrayArgument(argument, block, depth + 1)
                    : null) ?? LowerBodyValue(CSharpOperationSemantics.OpaqueArgument(argument.Value), block, depth + 1);
            if (!lowered.Classification.IsExact)
            { return Approximate(operation, lowered.Continuation, lowered.Classification.Abstention); }
            values[index] = preconditions == null && validatedReferences.IsDefault
                ? lowered.Value : Pin(argument.Value, lowered.Value, lowered.Continuation);
            block = lowered.Continuation;
        }
        if (assigned != null)
        {
            var lowered = LowerBodyValue(assigned, block, depth + 1);
            if (!lowered.Classification.IsExact)
            { return Approximate(operation, lowered.Continuation, lowered.Classification.Abstention); }
            values[values.Count - 1] = preconditions == null ? lowered.Value : Pin(assigned, lowered.Value, lowered.Continuation);
            block = lowered.Continuation;
        }
        MarkRetainedReferences(method, arguments, referenceResult: allowReferenceReturn && method.ReturnsByRef);
        if (receiver != null && _context.SpecializeSourceType(instance!.Type) is { } receiverType &&
            (receiverType.IsReferenceType || validatedReferences.IsDefault && receiverType is ITypeParameterSymbol { IsValueType: false }))
        { block = CheckReceiver(operation, receiver, block); }
        var loweredValues = values.MoveToImmutable();
        if (preconditions != null &&
            ByParameter(method, arguments, loweredValues, assigned != null) is { } byParameter)
        { MetadataPreconditions!(operation, preconditions, byParameter, block); }
        if (!validatedReferences.IsDefault)
        {
            return EmitOpaqueCall(operation, method, loweredValues, block, null, IrOpaqueCallEffects.All,
                exposedOutputs: validatedReferences);
        }
        var boxesObjectReceiver = instance != null && method.ContainingType.SpecialType == SpecialType.System_Object &&
            (structSelfCall || instance.Type?.IsValueType == true);
        var call = EmitOpaqueCall(operation, method, loweredValues, block, assigned != null ? loweredValues[loweredValues.Length - 1] : null,
            (unknownCall || boxesObjectReceiver ? null : OpaqueEffects?.Invoke(method)) ?? IrOpaqueCallEffects.All);
        ForgetOutputs(operation, call.Continuation, outputs);
        return call;
    }

    private bool IsSynthesizedRecordCall(IMethodSymbol method)
    {
        if (!method.IsImplicitlyDeclared || method.ContainingType is not { IsRecord: true } owner)
        { return false; }
        if (owner.TypeKind == TypeKind.Struct)
        {
            // Roslyn attaches the record declaration to Equals(T), but there is no source body.
            // EqualityComparer<T>.Default can execute user code, so retain the full call effects.
            return method is { MethodKind: MethodKind.Ordinary, IsReadOnly: true, Name: nameof(object.Equals),
                ReturnType.SpecialType: SpecialType.System_Boolean, Parameters.Length: 1 } &&
                method.Parameters[0].RefKind == RefKind.None &&
                SymbolEqualityComparer.Default.Equals(method.Parameters[0].Type, owner) &&
                (IsInitializedOwnType(owner) || TypeInitializationFree?.Invoke(owner) == true);
        }
        if (owner.TypeKind != TypeKind.Class || method.Name != "<Clone>$" || !method.Parameters.IsEmpty)
        { return false; }
        for (var type = owner; type is { IsRecord: true }; type = type.BaseType)
        {
            foreach (var constructor in type.InstanceConstructors)
            {
                if (!constructor.IsImplicitlyDeclared && constructor.Parameters.Length == 1 &&
                    SymbolEqualityComparer.Default.Equals(constructor.Parameters[0].Type, type) &&
                    HasNoPreconditions?.Invoke(constructor, _context) != true)
                { return false; }
            }
        }
        return true;
    }

    private static bool ContainsOrdinal(ImmutableArray<(int Ordinal, IrVarId? Local)> references, int ordinal)
    {
        var found = false;
        for (var index = 0; index < references.Length; index++)
        {
            if (references[index].Ordinal == ordinal)
            {
                found = true;
                break;
            }
        }
        return found;
    }

    private static IrVarId? FindOutputLocal(ImmutableArray<(int Ordinal, IrVarId? Local)> outputs, int ordinal)
    {
        IrVarId? local = null;
        for (var index = 0; index < outputs.Length; index++)
        {
            if (outputs[index].Ordinal == ordinal)
            {
                local = outputs[index].Local;
                break;
            }
        }
        return local;
    }

    private static bool IsExpandedArgument(IArgumentOperation argument)
    {
        return IsExpandedArray(argument) || IsExpandedCollection(argument) || argument.ArgumentKind == ArgumentKind.ParamCollection;
    }

    private static int[]? OrderOpaqueArguments(ImmutableArray<IArgumentOperation> arguments)
    {
        if (arguments.Length <= 1)
        { return null; }
        var inOrder = true;
        var previousExpanded = IsExpandedArgument(arguments[0]);
        var previousStart = arguments[0].Syntax.SpanStart;
        for (var index = 1; index < arguments.Length; index++)
        {
            var currentExpanded = IsExpandedArgument(arguments[index]);
            var currentStart = arguments[index].Syntax.SpanStart;
            if (previousExpanded && !currentExpanded ||
                previousExpanded == currentExpanded && previousStart > currentStart)
            {
                inOrder = false;
                break;
            }
            previousExpanded = currentExpanded;
            previousStart = currentStart;
        }
        if (inOrder)
        { return null; }
        var order = new int[arguments.Length];
        for (var index = 0; index < order.Length; index++)
        { order[index] = index; }
        Array.Sort(order, (left, right) =>
        {
            var leftExpanded = IsExpandedArgument(arguments[left]);
            var rightExpanded = IsExpandedArgument(arguments[right]);
            var byExpanded = leftExpanded.CompareTo(rightExpanded);
            if (byExpanded != 0)
            { return byExpanded; }
            var bySpan = arguments[left].Syntax.SpanStart.CompareTo(arguments[right].Syntax.SpanStart);
            return bySpan != 0 ? bySpan : left.CompareTo(right);
        });
        return order;
    }

    internal TotalBodyValue? LowerDispatchedReferenceCall(IInvocationOperation invocation,
        ImmutableArray<(int Ordinal, IrVarId? Local)> validatedReferences, IrBlockId block, int depth,
        bool allowReferenceReturn = false)
    {
        invocation = RepositoryParameterGuard.NotNull(invocation, nameof(invocation));
        RepositoryParameterGuard.RequireInitialized(validatedReferences.IsDefault, nameof(validatedReferences), "Array must be initialized.");
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        return OpaqueCall(invocation, invocation.TargetMethod, invocation.Instance, invocation.Arguments, block, depth,
            validatedReferences: validatedReferences, allowReferenceReturn: allowReferenceReturn);
    }

    internal void ForgetOutputs(IOperation operation, IrBlockId continued, ImmutableArray<(int Ordinal, IrVarId? Local)> outputs)
    {
        operation = RepositoryParameterGuard.NotNull(operation, nameof(operation));
        RepositoryParameterGuard.ThrowIfInvalid(continued.IsDefault, nameof(continued));
        RepositoryParameterGuard.RequireInitialized(outputs.IsDefault, nameof(outputs), "Array must be initialized.");
        foreach (var (_, local) in outputs)
        {
            if (local is not { } target)
            { continue; }
            var stored = _context.Temporary(_factory.GetVariableInfo(target).Type);
            _builder!.Havoc(continued, _context.Site(operation), IrHavocKind.Variables, IrHavocOrigin.Approximation, stored);
            var mutation = _builder.Assign(continued, _context.Site(operation), target, _factory.Variable(stored));
            _builder.Write(continued, mutation.Operation, IrWriteRegion.Local);
            _builder.CallWritten.Add(target);
        }
    }

    private bool IsForkJoinJoin(IMethodSymbol method)
    {
        return method is { Name: "WhenAll", ContainingType.Name: "Task" } &&
            ResourceForkJoinPlan.TryCreate(_context.Target, _context.Compilation, default) != null;
    }

    internal TotalBodyValue? TryLowerReferenceArrayArgument(IArgumentOperation argument, IrBlockId block, int depth,
        bool allowNestedVector = false)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        argument = RepositoryParameterGuard.NotNull(argument, nameof(argument));
        if (!AllowOpaqueCalls || RootBody?.Invoke() == false || InConstructionInitializer?.Invoke() == true ||
            argument.ArgumentKind == ArgumentKind.ParamArray)
        { return null; }
        var value = CSharpOperationSemantics.OpaqueArgument(argument.Value);
        // Passing a nested sequence to an unknown callee can expose its rows.
        if (!allowNestedVector && CSharpOperationSemantics.IsAdmittedArray(value.Type))
        { return null; }
        if (value is IConversionOperation { OperatorMethod: null, IsTryCast: false, Operand: ICollectionExpressionOperation converted } conversion &&
            !conversion.Conversion.IsUserDefined && SymbolEqualityComparer.Default.Equals(conversion.Type, converted.Type))
        { value = converted; }
        if (value is IArrayCreationOperation array && CSharpOperationSemantics.IsSupportedReferenceArrayInitializer(array))
        { return LowerReferenceArrayInitializer(array, block, depth); }
        if (value is ICollectionExpressionOperation collection && CSharpOperationSemantics.IsSupportedReferenceArrayCollection(collection))
        { return LowerElementwiseArray(collection, collection.Elements, block, depth); }
        return null;
    }

    private TotalBodyValue LowerReferenceArrayInitializer(IArrayCreationOperation creation, IrBlockId block, int depth)
    {
        var dimension = LowerBodyValue(creation.DimensionSizes[0], block, depth + 1);
        return dimension.Classification.IsExact
            ? LowerElementwiseArray(creation, creation.Initializer!.ElementValues, dimension.Continuation, depth)
            : Approximate(creation, dimension.Continuation, dimension.Classification.Abstention);
    }

    private static bool IsExpandedArray(IArgumentOperation argument)
    {
        return argument is
        {
            ArgumentKind: ArgumentKind.ParamArray, Parameter.IsParams: true,
            Value: IArrayCreationOperation { Type: IArrayTypeSymbol { IsSZArray: true }, Initializer: not null }
        };
    }

    private static bool IsExpandedCollection(IArgumentOperation argument)
    {
        return argument is
        {
            ArgumentKind: ArgumentKind.ParamCollection, Parameter.IsParams: true,
            Value: ICollectionExpressionOperation
        };
    }

    internal TotalBodyValue LowerExpandedArray(IArrayCreationOperation array, IrBlockId block, int depth)
    {
        array = RepositoryParameterGuard.NotNull(array, nameof(array));
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        var elements = array.Initializer!.ElementValues;
        foreach (var element in elements)
        {
            var lowered = element is IConversionOperation boxing &&
                    CSharpOperationSemantics.IsImplicitOpaqueBoxing(boxing, _context.Compilation)
                ? LowerOpaqueBoxing(element, boxing, block, depth)
                : LowerBodyValue(CSharpOperationSemantics.OpaqueArgument(element), block, depth + 1);
            if (!lowered.Classification.IsExact)
            { return lowered; }
            block = lowered.Continuation;
        }
        var type = _context.Type(array.Type);
        var target = _context.Temporary(type);
        _builder!.Allocate(block, _context.Site(array), type, target, _factory.Integer(elements.Length), ImmutableArray<IrTerm>.Empty);
        return new(_factory.Variable(target), block, FrontendSubsetClassification.Exact);
    }

    private bool TryMetadataReadOnlyExposure(IOperation operand, IParameterSymbol parameter,
        out (int Ordinal, IrVarId? Local)? exposure)
    {
        exposure = null;
        if (parameter.RefKind == RefKind.None)
        { return true; }
        if (IsWritableRefParameter(parameter.RefKind) || parameter.Type.IsRefLikeType || ShadowCallSkeleton)
        { return false; }
        if (operand is ILocalReferenceOperation or IParameterReferenceOperation)
        {
            if (!TryReferenceArgumentStorage(operand, out var storage))
            { return false; }
            exposure = (parameter.Ordinal, storage);
            return true;
        }
        if (operand is IInstanceReferenceOperation && IsImplicitThis(operand) && _context.Receiver is { } receiver)
        {
            exposure = (parameter.Ordinal, receiver.Current);
            return true;
        }
        if (operand is IFlowCaptureReferenceOperation capture)
        {
            if (_context.CapturedHeapStorage(capture) is { } capturedStorage)
            {
                exposure = (parameter.Ordinal, capturedStorage);
                return true;
            }
            return false;
        }
        var unwrapped = operand;
        while (unwrapped is IConversionOperation { Conversion.IsIdentity: true } identity)
        { unwrapped = identity.Operand; }
        if (unwrapped.Kind == OperationKind.None || unwrapped is IFlowCaptureReferenceOperation or IInlineArrayAccessOperation or
                IImplicitIndexerReferenceOperation or IDynamicMemberReferenceOperation or IDynamicIndexerAccessOperation or
                IInvocationOperation { TargetMethod.RefKind: not RefKind.None } or
                IPropertyReferenceOperation { Property.RefKind: not RefKind.None } or
                IConditionalOperation { IsRef: true } or ISimpleAssignmentOperation { IsRef: true } ||
            unwrapped is IFieldReferenceOperation { Field: { IsStatic: false, ContainingType.IsReferenceType: false } })
        { return false; }
        exposure = (parameter.Ordinal, null);
        return true;
    }

    private TotalBodyValue? MetadataOperatorCall(IBinaryOperation operation, IMethodSymbol method, IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        if (operation.IsLifted ||
            operation.OperatorKind is BinaryOperatorKind.ConditionalAnd or BinaryOperatorKind.ConditionalOr)
        { return null; }
        return MetadataOperatorCall(operation, method, operation.LeftOperand, operation.RightOperand,
            MetadataCallee, block, depth);
    }

    private TotalBodyValue? MetadataOperatorCall(IOperation operation, IMethodSymbol method, IOperation left, IOperation right,
        Func<IMethodSymbol, TotalLoweringContext?>? callee, IrBlockId block, int depth)
    {
        if (!AllowOpaqueCalls ||
            method.MethodKind != MethodKind.UserDefinedOperator || !method.IsStatic || method.IsAbstract || method.IsVirtual ||
            !method.DeclaringSyntaxReferences.IsEmpty || IsSharpProofApi(method.ContainingNamespace) ||
            ReturnsByRefOrReadonly(method) || method.Parameters.Length != 2 ||
            method.Parameters.Any(parameter => parameter.Type.IsRefLikeType || !CSharpOperationSemantics.IsValueDomain(parameter.Type)) ||
            method.ReturnType.IsRefLikeType || !CSharpOperationSemantics.IsValueDomain(method.ReturnType) ||
            !TryMetadataReadOnlyExposure(left, method.Parameters[0], out var leftExposure) ||
            !TryMetadataReadOnlyExposure(right, method.Parameters[1], out var rightExposure))
        { return null; }
        var hasExposure = leftExposure != null || rightExposure != null;
        var preconditions = hasExposure ? null : callee?.Invoke(method);
        if (hasExposure && callee?.Invoke(method) != null)
        { return null; }
        var values = ImmutableArray.CreateBuilder<IrTerm>(2);
        foreach (var operand in (ImmutableArray<IOperation>)[left, right])
        {
            var lowered = LowerBodyValue(CSharpOperationSemantics.OpaqueArgument(operand), block, depth + 1);
            if (!lowered.Classification.IsExact)
            { return Approximate(operation, lowered.Continuation, lowered.Classification.Abstention); }
            values.Add(preconditions == null ? lowered.Value : Pin(operand, lowered.Value, lowered.Continuation));
            block = lowered.Continuation;
        }
        var arguments = values.MoveToImmutable();
        if (preconditions != null)
        { MetadataPreconditions!(operation, preconditions, arguments, block); }
        ImmutableArray<(int Ordinal, IrVarId? Local)> exposed = hasExposure
            ? [.. new[] { leftExposure, rightExposure }.Where(static item => item != null).Select(static item => item!.Value)]
            : default;
        var effects = hasExposure ? IrOpaqueCallEffects.All : OpaqueEffects?.Invoke(method) ?? IrOpaqueCallEffects.All;
        return EmitOpaqueCall(operation, method, arguments, block, null, effects, exposedOutputs: exposed);
    }

    private TotalBodyValue? MetadataUnaryOperatorCall(IUnaryOperation operation, IMethodSymbol method, IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        if (!AllowOpaqueCalls || operation.IsLifted ||
            method.MethodKind != MethodKind.UserDefinedOperator || !method.IsStatic || method.IsAbstract || method.IsVirtual ||
            !method.DeclaringSyntaxReferences.IsEmpty || IsSharpProofApi(method.ContainingNamespace) ||
            ReturnsByRefOrReadonly(method) || method.Parameters.Length != 1 ||
            method.Parameters[0].Type is not { IsRefLikeType: false } parameterType ||
            method.ReturnType.IsRefLikeType ||
            operation.Operand.Type is not { IsRefLikeType: false } operandType ||
            operation.Type is not { IsRefLikeType: false } resultType ||
            !CSharpOperationSemantics.IsValueDomain(parameterType) || !CSharpOperationSemantics.IsValueDomain(method.ReturnType) ||
            !CSharpOperationSemantics.IsValueDomain(operandType) || !CSharpOperationSemantics.IsValueDomain(resultType) ||
            !TryMetadataReadOnlyExposure(operation.Operand, method.Parameters[0], out var exposure))
        { return null; }
        var exactInput = SymbolEqualityComparer.Default.Equals(operandType, parameterType);
        var exactOutput = SymbolEqualityComparer.Default.Equals(resultType, method.ReturnType);
        if (MetadataCallee?.Invoke(method) != null)
        { return null; }
        var lowered = LowerBodyValue(CSharpOperationSemantics.OpaqueArgument(operation.Operand), block, depth + 1);
        if (!lowered.Classification.IsExact)
        { return Approximate(operation, lowered.Continuation, lowered.Classification.Abstention); }
        var argument = exactInput ? lowered.Value : Fresh(operation, _context.Type(parameterType), lowered.Continuation);
        var effects = exactInput && exactOutput && exposure == null
            ? OpaqueEffects?.Invoke(method) ?? IrOpaqueCallEffects.All
            : IrOpaqueCallEffects.All;
        ImmutableArray<(int Ordinal, IrVarId? Local)> exposed = exposure is { } item ? [item] : default;
        var called = EmitOpaqueCall(operation, method, [argument], lowered.Continuation, null, effects, exposedOutputs: exposed);
        return exactOutput ? called
            : Capture(operation, new(Fresh(operation, _context.Type(resultType), called.Continuation), called.Continuation, FrontendSubsetClassification.Exact));
    }

    private TotalBodyValue? MetadataConversionCall(IConversionOperation operation, IMethodSymbol method, IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        if (!AllowOpaqueCalls ||
            method.MethodKind != MethodKind.Conversion || !method.IsStatic || method.IsAbstract || method.IsVirtual ||
            !method.DeclaringSyntaxReferences.IsEmpty || IsSharpProofApi(method.ContainingNamespace) ||
            ReturnsByRefOrReadonly(method) || method.Parameters.Length != 1 ||
            method.Parameters[0] is not { Type: { IsRefLikeType: false } parameterType } parameter ||
            method.ReturnType.IsRefLikeType ||
            operation.Operand.Type is not { IsRefLikeType: false } operandType ||
            operation.Type is not { IsRefLikeType: false } resultType ||
            CompilerIdentityBridge.GetNullableUnderlyingType(operandType) != null && CompilerIdentityBridge.GetNullableUnderlyingType(parameterType) == null ||
            !(CSharpOperationSemantics.IsValueDomain(parameterType) || CSharpOperationSemantics.IsNestedVector(parameterType)) ||
            !CSharpOperationSemantics.IsValueDomain(method.ReturnType) ||
            !(CSharpOperationSemantics.IsValueDomain(operandType) || CSharpOperationSemantics.IsNestedVector(operandType)) ||
            !CSharpOperationSemantics.IsValueDomain(resultType))
        { return null; }
        var exactInput = SymbolEqualityComparer.Default.Equals(operandType, parameterType);
        (int Ordinal, IrVarId? Local)? exposure = null;
        if (exactInput)
        {
            if (!TryMetadataReadOnlyExposure(operation.Operand, parameter, out exposure))
            { return null; }
        }
        else if (IsWritableRefParameter(parameter.RefKind))
        { return null; }
        var lowered = LowerBodyValue(operation.Operand, block, depth + 1);
        if (!lowered.Classification.IsExact)
        { return Approximate(operation, lowered.Continuation, lowered.Classification.Abstention); }
        var exactOutput = SymbolEqualityComparer.Default.Equals(resultType, method.ReturnType);
        var argument = exactInput ? lowered.Value : Fresh(operation, _context.Type(parameterType), lowered.Continuation);
        var effects = exactInput && exactOutput && exposure == null
            ? OpaqueEffects?.Invoke(method) ?? IrOpaqueCallEffects.All
            : IrOpaqueCallEffects.All;
        ImmutableArray<(int Ordinal, IrVarId? Local)> exposed = exposure is { } item ? [item] : default;
        var called = EmitOpaqueCall(operation, method, [argument], lowered.Continuation, null, effects, exposedOutputs: exposed);
        return exactOutput ? called
            : Capture(operation, new(Fresh(operation, _context.Type(resultType), called.Continuation), called.Continuation, FrontendSubsetClassification.Exact));
    }

    private IrTerm Pin(IOperation source, IrTerm value, IrBlockId block)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        if (value is IrNullTerm)
        { return value; }
        var pinned = _context.Temporary(value.Type);
        _builder!.Assign(block, _context.Site(source), pinned, value);
        return _factory.Variable(pinned);
    }

    private static ImmutableArray<IrTerm>? ByParameter(IMethodSymbol method, ImmutableArray<IArgumentOperation> arguments,
        ImmutableArray<IrTerm> values, bool assigned)
    {
        RepositoryParameterGuard.RequireInitialized(arguments.IsDefault, nameof(arguments), "Array must be initialized.");
        RepositoryParameterGuard.RequireInitialized(values.IsDefault, nameof(values), "Array must be initialized.");
        var result = new IrTerm?[method.Parameters.Length];
        var matched = arguments.Length + (assigned ? 1 : 0) == result.Length && values.Length == result.Length;
        for (var index = 0; matched && index < arguments.Length; index++)
        {
            var ordinal = arguments[index].Parameter?.Ordinal ?? -1;
            matched = ordinal >= 0 && ordinal < result.Length && !(assigned && ordinal == result.Length - 1) && result[ordinal] == null;
            if (matched)
            { result[ordinal] = values[index]; }
        }
        if (matched && assigned)
        { result[result.Length - 1] = values[values.Length - 1]; }
        return matched && result.All(static value => value != null) ? [.. result.Select(static value => value!)] : null;
    }

    private static readonly ConditionalWeakTable<IMethodSymbol, string> s_opaqueCallNames = new();
    private static readonly ConditionalWeakTable<IFieldSymbol, string> s_fieldSiteNames = new();

    private IrMemberId OpaqueCallMember(IMethodSymbol method, ImmutableArray<IrTerm> arguments,
        IrTypeId? resultType, out string display)
    {
        display = CompilerIdentityBridge.CreateSymbolDisplay(method);
        if (!s_opaqueCallNames.TryGetValue(method, out var memberName))
        {
            var created = IrOpaqueCallSite.MemberName(display);
            memberName = s_opaqueCallNames.GetValue(method, _ => created);
        }
        ImmutableArray<IrTypeId> argumentTypes;
        if (arguments.Length == 0)
        {
            argumentTypes = [];
        }
        else
        {
            var builder = ImmutableArray.CreateBuilder<IrTypeId>(arguments.Length);
            for (var index = 0; index < arguments.Length; index++)
            {
                builder.Add(arguments[index].Type);
            }
            argumentTypes = builder.MoveToImmutable();
        }
        return _factory.GetOrCreateMemberSnapshot(
            CompilerIdentityBridge.InternSymbol(_factory, method), _context.Type(method.ContainingType),
            memberName,
            resultType ?? _context.Type(method.ReturnType), true,
            argumentTypes);
    }

    internal TotalBodyValue EmitOpaqueCall(IOperation operation, IMethodSymbol method, ImmutableArray<IrTerm> values, IrBlockId block,
        IrTerm? assigned, IrOpaqueCallEffects effects, bool inductiveRoot = false,
        ImmutableArray<(int Ordinal, IrVarId? Local)> exposedOutputs = default)
    {
        RepositoryParameterGuard.RequireInitialized(values.IsDefault, nameof(values), "Array must be initialized.");
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        method = RepositoryParameterGuard.NotNull(method, nameof(method));
        operation = RepositoryParameterGuard.NotNull(operation, nameof(operation));
        var site = _context.Site(operation);
        var resultType = method.ReturnsVoid ? _factory.BooleanType : _context.Type(method.ReturnType);
        var primitive = CSharpOperationSemantics.DefaultComparerElement(operation) is { } element ? _context.RuntimeType(element) : null;
        if (CSharpOperationSemantics.IsComparisonIntegerType(primitive))
        { site = _factory.CreateOperation(IrOpaqueCallSite.DefaultComparerReplay(primitive!.SpecialType.ToString()), _factory.GetOperationInfo(site).SourceSpan); }
        var member = OpaqueCallMember(method, values, resultType, out var display);
        _builder!.CallSnapshot(block, _context.OpaqueCallSite(operation, effects, display, inductiveRoot), null, member, null, values);
        if (!exposedOutputs.IsDefault)
        { ForgetOutputs(operation, block, exposedOutputs); }
        ImmutableArray<TotalThrow> faults = [];
        // The result and throw flag are independent choices at the same site.
        // Share one havoc and avoid redundant copies of fresh variables or discarded outcomes.
        var nonNegativeCount = !method.ReturnsVoid && CSharpOperationSemantics.IsNonnegativeCollectionCount(method);
        var freshResult = CompactIr
            ? !method.ReturnsVoid && !nonNegativeCount ||
                method.ReturnsVoid && (assigned == null || operation.Parent is IExpressionStatementOperation)
            : !method.ReturnsVoid && exposedOutputs.IsDefaultOrEmpty &&
                (IsChainReceiver(operation) || operation is IInvocationOperation { Parent: IExpressionStatementOperation });
        var combinedHavoc = !method.ReturnsVoid && (CompactIr || freshResult);
        IrVarId? throws = (effects & IrOpaqueCallEffects.Throws) != 0 ? _context.Temporary(_factory.BooleanType) : null;
        if (throws is { } flag)
        {
            faults = [new(IrExceptionKind.Unknown, _factory.Variable(flag))];
            if (!combinedHavoc)
            { _builder.Havoc(block, site, IrHavocKind.Variables, IrHavocOrigin.Approximation, flag); }
        }
        IrTerm result = assigned ?? _factory.Boolean(false);
        if (!method.ReturnsVoid)
        {
            var target = _context.Temporary(resultType);
            _builder.Havoc(block, site, IrHavocKind.Variables, IrHavocOrigin.Approximation,
                combinedHavoc && throws is { } choice ? [choice, target] : [target]);
            result = _factory.Variable(target);
        }
        if (nonNegativeCount)
        { result = _factory.Binary(IrBinaryOperator.BitwiseAnd, result, _factory.Integer(int.MaxValue)); }
        if (freshResult)
        { return new(result, ApplyFaults(operation, faults, block), FrontendSubsetClassification.Exact); }
        return ApplyRule(operation, new TotalScalarRule(result, faults, FrontendSubsetClassification.Exact), block);
    }

    private IrBlockId ExceptionConstructorRuntimeEffects(IObjectCreationOperation operation, ImmutableArray<IrTerm> values, IrBlockId block,
        IMethodSymbol? forwarded = null)
    {
        RepositoryParameterGuard.ThrowIfMissing(values.IsDefault, nameof(values));
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        if (ShadowCallSkeleton)
        { return block; }
        var constructor = forwarded ?? operation.Constructor!;
        var guard = CSharpOperationSemantics.ExceptionConstructorMessageGuard(constructor);
        if (guard == -1)
        { return block; }
        if (guard is not { } ordinal)
        { return ExceptionResourceEffects(operation, values, block, forwarded); }
        var message = operation.Arguments.Single(argument => argument.Parameter?.Ordinal == ordinal).Value;
        if (message.ConstantValue is { HasValue: true, Value: string })
        { return block; }
        var runtime = _builder!.CreateBlock("exception:resource-message");
        var done = _builder.CreateBlock("exception:initialized");
        _builder.Branch(block, _context.Site(operation),
            _factory.Binary(IrBinaryOperator.Equal, values[ordinal], _factory.Null(_factory.StringType)), runtime, done);
        var initialized = ExceptionResourceEffects(operation, values, runtime, forwarded);
        _builder.Goto(initialized, _context.Site(operation), done);
        return done;
    }

    private IrBlockId ExceptionResourceEffects(IObjectCreationOperation operation, ImmutableArray<IrTerm> values, IrBlockId block,
        IMethodSymbol? forwarded = null)
    {
        RepositoryParameterGuard.ThrowIfMissing(values.IsDefault, nameof(values));
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        var constructor = forwarded ?? operation.Constructor!;
        if (CSharpOperationSemantics.ExceptionInitializationKind(constructor) is not { } kind)
        { return EmitOpaqueCall(operation, constructor, values, block, null, IrOpaqueCallEffects.All).Continuation; }
        if (CSharpOperationSemantics.IsExceptionResourceLockDeclaration(constructor))
        {
            var lockSite = _factory.CreateOperation(IrOpaqueCallSite.ExceptionResourceLock(kind),
                _factory.GetOperationInfo(_context.Site(operation)).SourceSpan);
            var certifiedLock = _context.Temporary(_factory.BooleanType);
            _builder!.Havoc(block, lockSite, IrHavocKind.Variables, IrHavocOrigin.Approximation, certifiedLock);
            var synchronization = _builder.CreateBlock("exception:resource-lock");
            var afterSynchronization = _builder.CreateBlock("exception:after-resource-lock");
            _builder.Branch(block, lockSite, _factory.Variable(certifiedLock), synchronization, afterSynchronization);
            var resourceLock = _context.Temporary(_factory.ObjectType);
            _builder.Havoc(synchronization, lockSite, IrHavocKind.Variables, IrHavocOrigin.Approximation, resourceLock);
            _builder.Lock(synchronization, lockSite, _factory.Variable(resourceLock));
            _builder.Goto(synchronization, lockSite, afterSynchronization);
            block = afterSynchronization;
        }
        var site = _factory.CreateOperation(IrOpaqueCallSite.ExceptionInitialization(kind),
            _factory.GetOperationInfo(_context.Site(operation)).SourceSpan);
        var initialize = _context.Temporary(_factory.BooleanType);
        _builder!.Havoc(block, site, IrHavocKind.Variables, IrHavocOrigin.Approximation, initialize);
        var runtime = _builder.CreateBlock("exception:ambient-initialization");
        var done = _builder.CreateBlock("exception:ready");
        _builder.Branch(block, site, _factory.Variable(initialize), runtime, done);
        var initialized = EmitOpaqueCall(operation, constructor, values, runtime, null, IrOpaqueCallEffects.All).Continuation;
        _builder.Goto(initialized, site, done);
        return done;
    }

    private Dictionary<CaptureId, IrVarId>? _handlerConditions;

    internal TotalBodyValue LowerObjectInitializer(IObjectOrCollectionInitializerOperation initializer, IrTerm receiver, IrBlockId block, int depth)
    {
        initializer = RepositoryParameterGuard.NotNull(initializer, nameof(initializer));
        receiver = RepositoryParameterGuard.NotNull(receiver, nameof(receiver));
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        var pinned = Pin(initializer, new TotalBodyValue(receiver, block, FrontendSubsetClassification.Exact));
        block = pinned.Continuation;
        var previous = _implicitReceiver;
        _implicitReceiver = pinned.Value;
        try
        {
            foreach (var item in initializer.Initializers)
            {
                Spend?.Invoke();
                if (item is IMemberInitializerOperation memberInitializer)
                {
                    var member = LowerBodyValue(memberInitializer.InitializedMember, block, depth + 1);
                    if (!member.Classification.IsExact)
                    { return Approximate(initializer, member.Continuation, member.Classification.Abstention); }
                    if (memberInitializer.InitializedMember.Type?.IsReferenceType != true)
                    { return Approximate(initializer, member.Continuation, FrontendAbstention.UnsupportedOperationKind); }
                    var nested = LowerObjectInitializer(memberInitializer.Initializer, member.Value, member.Continuation, depth + 1);
                    if (!nested.Classification.IsExact)
                    { return nested; }
                    block = nested.Continuation;
                    continue;
                }
                var step = LowerBodyValue(item, block, depth + 1);
                if (!step.Classification.IsExact)
                { return Approximate(initializer, step.Continuation, step.Classification.Abstention); }
                block = step.Continuation;
            }
            return new(pinned.Value, block, FrontendSubsetClassification.Exact);
        }
        finally
        { _implicitReceiver = previous; }
    }

    private TotalBodyValue LowerCoalesceExpression(ICoalesceOperation coalesce, IrBlockId block, int depth)
    {
        var left = LowerBodyValue(coalesce.Value, block, depth + 1);
        if (!left.Classification.IsExact)
        { return Approximate(coalesce, left.Continuation, left.Classification.Abstention); }
        var pinned = Pin(coalesce.Value, left);
        var resultType = _context.Type(coalesce.Type);
        var result = _context.Temporary(resultType);
        var whenNull = _builder!.CreateBlock("coalesce:null");
        var whenPresent = _builder.CreateBlock("coalesce:present");
        var join = _builder.CreateBlock("coalesce:join");
        var site = _context.Site(coalesce);
        _builder.Branch(pinned.Continuation, site,
            _factory.Binary(IrBinaryOperator.Equal, pinned.Value, _factory.Null(pinned.Value.Type)), whenNull, whenPresent);
        _builder.Assign(whenPresent, site, result, _context.BridgeValue(pinned.Value, resultType));
        _builder.Goto(whenPresent, site, join);
        var right = LowerBodyValue(coalesce.WhenNull, whenNull, depth + 1);
        if (!right.Classification.IsExact)
        {
            _builder.Assign(right.Continuation, site, result, CSharpOperationSemantics.DefaultValue(_factory, resultType));
            _builder.Goto(right.Continuation, site, join);
            return Approximate(coalesce, join, right.Classification.Abstention);
        }
        _builder.Assign(right.Continuation, site, result, _context.BridgeValue(right.Value, resultType));
        _builder.Goto(right.Continuation, site, join);
        return new(_factory.Variable(result), join, FrontendSubsetClassification.Exact);
    }

    internal TotalBodyValue? LowerOpaqueConstruction(IObjectCreationOperation creation, IrBlockId block, int depth,
        bool allowSource = false, ImmutableArray<(int Ordinal, IrVarId? Local)> references = default, bool ignoreInitializer = false)
    {
        creation = RepositoryParameterGuard.NotNull(creation, nameof(creation));
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        var structValue = allowSource
            ? creation.Type is { IsValueType: true, TypeKind: TypeKind.Struct }
            : CSharpOperationSemantics.IsOpaqueStructCreation(creation);
        var stringValue = !allowSource && CSharpOperationSemantics.IsOpaqueStringCreation(creation);
        var opaqueResult = structValue || stringValue;
        // The last parameter of a conditional handler constructor receives a
        // compiler-created out bool. Its typeless capture guards the append calls.
        var condition = !allowSource && structValue && creation.IsImplicit &&
            CSharpOperationSemantics.IsInterpolatedStringHandler(creation.Type) &&
            !creation.Arguments.IsEmpty && creation.Arguments[creation.Arguments.Length - 1] is
                { Parameter: { RefKind: RefKind.Out, Type.SpecialType: SpecialType.System_Boolean },
                  Value: IFlowCaptureReferenceOperation { Type: null } } output ? output : null;
        if (!AllowOpaqueCalls || creation.Constructor is not { } constructor ||
            !allowSource && !constructor.DeclaringSyntaxReferences.IsEmpty ||
            !ignoreInitializer && creation.Initializer is { Initializers.IsEmpty: false } || creation.Type is not { } type ||
            !opaqueResult && (!type.IsReferenceType || !CSharpOperationSemantics.IsValueDomain(type) ||
                _factory.GetTypeInfo(_context.Type(type)).Kind != IrTypeKind.Reference) ||
            IsSharpProofApi(constructor.ContainingNamespace) ||
            constructor.Parameters.Any(parameter => parameter.RefKind != RefKind.None && parameter.Ordinal != condition?.Parameter?.Ordinal &&
                (references.IsDefaultOrEmpty || !allowSource && IsWritableRefParameter(parameter.RefKind))))
        { return null; }
        var deferAllocation = !allowSource && constructor.IsImplicitlyDeclared && !constructor.ContainingType.DeclaringSyntaxReferences.IsEmpty;
        // The opaque constructor includes an explicit static constructor at
        // the allocation site. A beforefieldinit initializer may run earlier,
        // so the fallback needs the same leading boundary as a static read.
        if (deferAllocation && type.IsReferenceType && Calls is { } calls &&
            constructor.ContainingType.StaticConstructors.Any(static ctor => ctor.IsImplicitlyDeclared) &&
            !calls.HasNoTypeInitialization(constructor.ContainingType) &&
            (creation != LeadingInitialization || calls.TryTakeLeadingInitializer(constructor.ContainingType) == null))
        { return null; }
        var hasExpandedArray = false;
        var invalidArgument = false;
        foreach (var argument in creation.Arguments)
        {
            var expanded = IsExpandedArray(argument);
            var expandedCollection = IsExpandedCollection(argument);
            invalidArgument |= argument.Parameter == null ||
                argument.ArgumentKind is not (ArgumentKind.Explicit or ArgumentKind.DefaultValue) && !expanded && !expandedCollection;
            hasExpandedArray |= expanded;
        }
        var preconditions = allowSource || !references.IsDefaultOrEmpty ? null : MetadataCallee?.Invoke(constructor);
        if (invalidArgument || hasExpandedArray && preconditions != null)
        { return null; }
        var values = ImmutableArray.CreateBuilder<IrTerm>(creation.Arguments.Length);
        values.Count = creation.Arguments.Length;
        var ordered = OrderOpaqueArguments(creation.Arguments);
        for (var step = 0; step < creation.Arguments.Length; step++)
        {
            var index = ordered == null ? step : ordered[step];
            var argument = creation.Arguments[index];
            if (argument == condition)
            {
                values[index] = _factory.Boolean(false);
                continue;
            }
            if (argument.Parameter!.RefKind == RefKind.Out)
            {
                // A heap out operand still evaluates its receiver and indices.
                if (!references.IsDefaultOrEmpty &&
                    argument.Value is IFieldReferenceOperation or IArrayElementReferenceOperation or IPropertyReferenceOperation)
                {
                    var effect = LowerBodyValue(argument.Value, block, depth + 1);
                    if (!effect.Classification.IsExact)
                    { return Approximate(creation, effect.Continuation, effect.Classification.Abstention); }
                    block = effect.Continuation;
                }
                values[index] = CSharpOperationSemantics.DefaultValue(_factory, _context.Type(argument.Parameter.Type));
                continue;
            }
            if (!references.IsDefaultOrEmpty &&
                IsRefOrReadOnlyParameter(argument.Parameter.RefKind) &&
                FindOutputLocal(references, argument.Parameter.Ordinal) is { } variable)
            {
                values[index] = _factory.Variable(variable);
                continue;
            }
            if (TotalSourceCallSession.IsEmptyParamsArray(argument))
            {
                if (Calls?.PrepareEmptyParamsArray(argument, _context) is { } prepared &&
                    TotalSourceCallSession.IsExactWithNoThrows(prepared.Model, out var empty))
                {
                    RecordScalarEffects(argument, prepared.Method, prepared.Model, [], block);
                    values[index] = empty.Value;
                }
                else
                { values[index] = _factory.EmptyArray(_context.Type(argument.Value.Type)); }
                continue;
            }
            var lowered = IsExpandedArray(argument)
                ? LowerExpandedArray((IArrayCreationOperation)argument.Value, block, depth + 1)
                : (preconditions == null ? TryLowerReferenceArrayArgument(argument, block, depth + 1) : null) ??
                    LowerBodyValue(CSharpOperationSemantics.OpaqueArgument(argument.Value), block, depth + 1);
            if (!lowered.Classification.IsExact)
            { return Approximate(creation, lowered.Continuation, lowered.Classification.Abstention); }
            values[index] = preconditions == null && references.IsDefaultOrEmpty
                ? lowered.Value : Pin(argument.Value, lowered.Value, lowered.Continuation);
            block = lowered.Continuation;
        }
        if (preconditions != null &&
            ByParameter(constructor, creation.Arguments, values.ToImmutable(), assigned: false) is { } byParameter)
        { MetadataPreconditions!(creation, preconditions, byParameter, block); }
        var valueSnapshot = values.ToImmutable();
        var created = deferAllocation || opaqueResult
            ? new TotalBodyValue(_factory.Boolean(true), block, FrontendSubsetClassification.Exact)
            : AllocateValue(creation, block);
        var member = OpaqueCallMember(constructor, valueSnapshot, _factory.BooleanType, out var display);
        var effects = deferAllocation || allowSource ? IrOpaqueCallEffects.All : OpaqueEffects?.Invoke(constructor) ?? IrOpaqueCallEffects.All;
        _builder!.CallSnapshot(created.Continuation, _context.OpaqueCallSite(creation, effects, display), null, member, null, valueSnapshot);
        // A constructor can mutate a reference before throwing. The exceptional
        // successor must see those writes as well as the normal successor.
        if (!references.IsDefaultOrEmpty)
        { ForgetOutputs(creation, created.Continuation, references); }
        ImmutableArray<TotalThrow> faults = [];
        if ((effects & IrOpaqueCallEffects.Throws) != 0)
        {
            var throws = _context.Temporary(_factory.BooleanType);
            _builder.Havoc(created.Continuation, _context.Site(creation), IrHavocKind.Variables, IrHavocOrigin.Approximation, throws);
            faults = [new(IrExceptionKind.Unknown, _factory.Variable(throws))];
        }
        var result = created.Value;
        if (opaqueResult)
        {
            var target = _context.Temporary(_context.Type(type));
            _builder.Havoc(created.Continuation, _context.Site(creation), IrHavocKind.Variables, IrHavocOrigin.Approximation, target);
            result = _factory.Variable(target);
        }
        var completion = ApplyRule(creation, new TotalScalarRule(result, faults, FrontendSubsetClassification.Exact), created.Continuation);
        if (condition?.Value is IFlowCaptureReferenceOperation success)
        {
            var gate = _context.Capture(success.Id, condition.Parameter!.Type);
            (_handlerConditions ??= [])[success.Id] = gate;
            _builder.Havoc(completion.Continuation, _context.Site(creation), IrHavocKind.Variables, IrHavocOrigin.Approximation, gate);
        }
        if (!deferAllocation)
        { return completion; }
        var deferred = AllocateValue(creation, completion.Continuation);
        _builder.CallSnapshot(deferred.Continuation, _context.OpaqueCallSite(creation, IrOpaqueCallEffects.Writes, display + ":initialized-state"), null, member, null, valueSnapshot);
        return deferred;
    }

    private TotalBodyValue StringIndex(IPropertyReferenceOperation access, IOperation text, IOperation position, IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        var receiver = LowerBodyValue(text, block, depth + 1);
        if (!receiver.Classification.IsExact)
        { return Approximate(access, receiver.Continuation, receiver.Classification.Abstention); }
        var index = LowerBodyValue(position, receiver.Continuation, depth + 1);
        if (!index.Classification.IsExact)
        { return Approximate(access, index.Continuation, index.Classification.Abstention); }
        var guard = CSharpOperationSemantics.ElementGuard(_factory, receiver.Value, index.Value, null);
        var continuation = ApplyGuard(access, guard, index.Continuation);
        var value = _context.Temporary(_context.Type(access.Type));
        _builder!.Havoc(continuation, _context.Site(access), IrHavocKind.Variables, IrHavocOrigin.Approximation, value);
        return new(_factory.Variable(value), continuation, FrontendSubsetClassification.Exact);
    }

    private TotalBodyValue LastStringIndex(IImplicitIndexerReferenceOperation access, IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        var receiver = LowerBodyValue(access.Instance, block, depth + 1);
        if (!receiver.Classification.IsExact)
        { return Approximate(access, receiver.Continuation, receiver.Classification.Abstention); }
        var last = _factory.Binary(IrBinaryOperator.Subtract, _factory.Length(receiver.Value), _factory.Integer(1));
        var guard = CSharpOperationSemantics.ElementGuard(_factory, receiver.Value, last, null);
        var continuation = ApplyGuard(access, guard, receiver.Continuation);
        var value = _context.Temporary(_context.Type(access.Type));
        _builder!.Havoc(continuation, _context.Site(access), IrHavocKind.Variables, IrHavocOrigin.Approximation, value);
        return new(_factory.Variable(value), continuation, FrontendSubsetClassification.Exact);
    }

    internal TotalBodyValue? HeapArgumentAddress(IOperation location, IrBlockId block, int depth)
    {
        location = RepositoryParameterGuard.NotNull(location, nameof(location));
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        if (location is IArrayElementReferenceOperation element)
        { return ElementAccess(element, null, block, depth, addressOnly: true); }
        if (location is not IFieldReferenceOperation field)
        { return null; }
        while (field is { Field.IsStatic: false, Instance: IFieldReferenceOperation { Field.IsStatic: false } parent } &&
            field.Field.ContainingType.TypeKind == TypeKind.Struct)
        { field = parent; }
        if (field.Field.IsStatic || field.Instance == null || IsImplicitThis(field.Instance) ||
            field.Instance is IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance } ||
            field.Field.ContainingType.TypeKind == TypeKind.Struct)
        { return null; }
        var receiver = LowerBodyValue(field.Instance, block, depth);
        return receiver.Classification.IsExact
            ? new TotalBodyValue(receiver.Value, CheckReceiver(field, receiver.Value, receiver.Continuation), receiver.Classification)
            : receiver;
    }

    // A modeled-struct leaf field place on a single-dimensional array element
    // (`a[i].Count = v`, `a[i].Count++`, `a[i].Count += v`): the CLR evaluates
    // the array reference and index once, reads or replaces the struct element
    // in place, and bounds-checks the index (ElementGuard). Mirrors the heap
    // struct places: pin array and index, guard, then read-modify-write the
    // element through a fresh SequenceAccess so the store lands on the element
    // current at store time.
    private TotalBodyValue? ArrayElementStructPlace(IOperation operation, IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        var target = operation switch
        {
            ISimpleAssignmentOperation { IsRef: false } simpleAssignment => simpleAssignment.Target,
            IIncrementOrDecrementOperation increment => increment.Target,
            ICompoundAssignmentOperation compound => compound.Target,
            _ => null
        };
        if (target is not IFieldReferenceOperation leafReference ||
            leafReference.Instance is not IArrayElementReferenceOperation element ||
            element.Indices.Length != 1 ||
            element.ArrayReference.Type is not IArrayTypeSymbol { IsSZArray: true } arrayType ||
            !CSharpOperationSemantics.IsModeledElementAccess(element) ||
            !CSharpOperationSemantics.IsMutableModeledStruct(arrayType.ElementType) ||
            !SymbolEqualityComparer.Default.Equals(arrayType.ElementType, leafReference.Field.ContainingType) ||
            !IsStructPlaceLeafField(leafReference.Field) ||
            ApproximateElementReads ||
            _factory.GetTypeInfo(_context.Type(element.ArrayReference.Type!)).ElementType != _context.Type(arrayType.ElementType) ||
            Reject(operation, depth) != FrontendAbstention.None)
        { return null; }
        if (operation is ICompoundAssignmentOperation delegateCompound && IsDelegateUpdate(delegateCompound) ||
            operation is IIncrementOrDecrementOperation { IsLifted: true })
        { return null; }
        var leaf = BoundField(leafReference.Field);
        var containing = (INamedTypeSymbol)leaf.ContainingType;
        var array = LowerBodyValue(element.ArrayReference, block, depth + 1);
        if (!array.Classification.IsExact)
        { return Approximate(operation, array.Continuation, array.Classification.Abstention); }
        array = Pin(element.ArrayReference, array);
        block = array.Continuation;
        var loweredIndex = LowerBodyValue(element.Indices[0], block, depth + 1);
        if (!loweredIndex.Classification.IsExact)
        { return Approximate(operation, loweredIndex.Continuation, loweredIndex.Classification.Abstention); }
        loweredIndex = Pin(element.Indices[0], loweredIndex);
        block = loweredIndex.Continuation;
        var index = loweredIndex.Value.Type == _factory.IntegerType
            ? loweredIndex.Value : _factory.Cast(_factory.IntegerType, loweredIndex.Value);
        var guarded = ApplyClassifiedRule(element,
            CSharpOperationSemantics.ElementGuard(_factory, array.Value, index, null), block, operation);
        if (!guarded.Classification.IsExact)
        { return guarded; }
        block = guarded.Continuation;
        var writeSite = element.Syntax is Microsoft.CodeAnalysis.CSharp.Syntax.ElementAccessExpressionSyntax elementSyntax &&
            CSharpOperationSemantics.IsFreshReceiver(elementSyntax.Expression, _context.Compilation)
            ? _context.FreshWriteSite(operation) : _context.Site(operation);
        if (operation is ISimpleAssignmentOperation assignment)
        {
            var right = LowerBodyValue(assignment.Value, block, depth + 1);
            if (!right.Classification.IsExact)
            { return right; }
            block = right.Continuation;
            var replaced = CreateStructWithReplacedField(operation, containing, leaf, right.Value,
                _factory.SequenceAccess(array.Value, index), block);
            _builder!.ElementStore(block, writeSite, array.Value, index,
                _context.BridgeValue(replaced, _context.Type(arrayType.ElementType)));
            return new(right.Value, block, FrontendSubsetClassification.Exact);
        }
        var old = Pin(operation, new TotalBodyValue(
            StructField(operation, containing, leaf, _factory.SequenceAccess(array.Value, index), block), block,
            FrontendSubsetClassification.Exact)).Value;
        var next = StructMutationNextValue(operation, old, block, depth, AdmitStringAppend(operation));
        if (!next.Classification.IsExact)
        { return next; }
        block = next.Continuation;
        var replacedNext = CreateStructWithReplacedField(operation, containing, leaf, next.Value,
            _factory.SequenceAccess(array.Value, index), block);
        _builder!.ElementStore(block, writeSite, array.Value, index,
            _context.BridgeValue(replacedNext, _context.Type(arrayType.ElementType)));
        return StructMutationResultValue(operation, old, next);
    }

    private TotalBodyValue ElementAccess(IArrayElementReferenceOperation access, IOperation? mutation, IrBlockId block, int depth,
        bool addressOnly = false, (IOperation Source, IrTerm Value)? tupleElement = null,
        bool lastIndex = false, bool readOnlyAddress = false, bool alreadyChecked = false)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        var array = LowerBodyValue(access.ArrayReference, block, depth + 1);
        if (!array.Classification.IsExact)
        { return Approximate(mutation ?? access, array.Continuation, array.Classification.Abstention); }
        var managedReceiver = addressOnly || mutation == null && _context.NeedsManagedValueLocation(access);
        var appends = mutation != null && AdmitStringAppend(mutation);
        var wide = mutation == null && (!addressOnly || _context.ProjectsReferenceAddress) && IsWideVectorAccess(access);
        if (managedReceiver || appends || lastIndex || wide)
        { array = Pin(access.ArrayReference, array); }
        block = array.Continuation;
        var indices = ImmutableArray.CreateBuilder<IrTerm>();
        foreach (var index in access.Indices)
        {
            if (lastIndex)
            {
                indices.Add(_factory.Binary(IrBinaryOperator.Subtract, _factory.Length(array.Value), _factory.Integer(1)));
                continue;
            }
            var lowered = LowerBodyValue(index, block, depth + 1);
            if (!lowered.Classification.IsExact)
            { return Approximate(mutation ?? access, lowered.Continuation, lowered.Classification.Abstention); }
            if (managedReceiver || appends)
            { lowered = Pin(index, lowered); }
            indices.Add(lowered.Value);
            block = lowered.Continuation;
        }
        var site = _context.Site(mutation ?? access);
        var writeSite = mutation != null && access.Syntax is Microsoft.CodeAnalysis.CSharp.Syntax.ElementAccessExpressionSyntax element &&
            CSharpOperationSemantics.IsFreshReceiver(element.Expression, _context.Compilation)
            ? _context.FreshWriteSite(mutation) : site;
        TotalBodyValue? stored = tupleElement is { } component ? new(component.Value, block, FrontendSubsetClassification.Exact) : null;
        if (mutation is ISimpleAssignmentOperation assignment)
        {
            stored = LowerBodyValue(assignment.Value, block, depth + 1);
            if (!stored.Value.Classification.IsExact)
            { return Approximate(mutation, stored.Value.Continuation, stored.Value.Classification.Abstention); }
            block = stored.Value.Continuation;
        }
        var vector = indices.Count == 1 && access.ArrayReference.Type is IArrayTypeSymbol { IsSZArray: true };
        IrTerm? outside = null;
        if (!vector)
        {
            if (alreadyChecked)
            { outside = _factory.Boolean(false); }
            else
            {
                var flag = _context.Temporary(_factory.BooleanType);
                _builder!.Havoc(block, site, IrHavocKind.Variables, IrHavocOrigin.Approximation, flag);
                outside = _factory.Variable(flag);
            }
        }
        else if (!alreadyChecked && wide)
        { outside = WideIndexOutside(access, array.Value, indices[0], ref block); }
        var guarded = alreadyChecked
            ? new TotalBodyValue(_factory.Boolean(true), block, FrontendSubsetClassification.Exact)
            : ApplyClassifiedRule(access, CSharpOperationSemantics.ElementGuard(_factory, array.Value, outside == null ? indices[0] : null, outside), block, mutation ?? access);
        if (guarded.Classification.IsExact)
        {
            block = guarded.Continuation;
            if (vector && indices[0].Type != _factory.IntegerType)
            { indices[0] = _factory.Cast(_factory.IntegerType, indices[0]); }
            var elementType = ((IArrayTypeSymbol)access.ArrayReference.Type!).ElementType;
            var modeled = vector && (CSharpOperationSemantics.IsScalar(elementType) || _context.KnownScalarType(elementType) != null ||
                CSharpOperationSemantics.IsModeledStruct(elementType) ||
                _context.ConcreteArray(access.ArrayReference) is { } knownArray && CSharpOperationSemantics.IsScalar(knownArray.ElementType)) &&
                _factory.GetTypeInfo(array.Value.Type).ElementType == _context.Type(elementType);
            var source = (mutation as ISimpleAssignmentOperation)?.Value ?? tupleElement?.Source;
            if (source != null && stored is { } asking &&
                StoreAsksObject(_context.ConcreteArray(access.ArrayReference)?.ElementType ?? elementType, source,
                    exactArray: _context.ConcreteArray(access.ArrayReference) != null))
            { block = AskObject(mutation ?? access, asking.Value, block); }
            if (!alreadyChecked && (addressOnly && !readOnlyAddress || stored != null) && !modeled && CSharpOperationSemantics.ArrayStoreNeedsCompatibility(elementType))
            {
                var mismatch = _context.Temporary(_factory.BooleanType);
                _builder!.Havoc(block, site, IrHavocKind.Variables, IrHavocOrigin.Approximation, mismatch);
                block = ApplyGuard(access, new TotalScalarRule(_factory.Boolean(true),
                    [new(IrExceptionKind.Unknown, _factory.Variable(mismatch))], FrontendSubsetClassification.Exact), block);
            }
            if (addressOnly)
            { return new(guarded.Value, block, guarded.Classification); }
            if (stored is { } value)
            {
                if ((modeled || vector && CSharpOperationSemantics.IsModeledStruct(elementType)) &&
                    value.Value.Type == _context.Type(elementType) &&
                    _factory.GetTypeInfo(array.Value.Type).ElementType == value.Value.Type)
                { _builder!.ElementStore(block, writeSite, array.Value, indices[0], value.Value); }
                else
                { ElementWrite(block, writeSite, array.Value); }
                return new(value.Value, block, FrontendSubsetClassification.Exact);
            }
            TotalBodyValue old;
            if (_context.PinnedOperand(access) is { } previous)
            { old = new(previous, block, FrontendSubsetClassification.Exact); }
            else if (modeled && !ApproximateElementReads)
            {
                var read = _factory.SequenceAccess(array.Value, indices[0]);
                if (managedReceiver)
                { _context.RecordManagedValueLocation(access, read); }
                old = Pin(access, new(read, block, FrontendSubsetClassification.Exact));
            }
            else
            {
                var current = _context.Temporary(_context.Type(elementType));
                _builder!.Havoc(block, site, IrHavocKind.Variables, IrHavocOrigin.Approximation, current);
                old = new(_factory.Variable(current), block, FrontendSubsetClassification.Exact);
            }
            if (mutation == null)
            { return old; }
            TotalBodyValue next;
            if (mutation is IIncrementOrDecrementOperation increment)
            {
                var rule = IncrementRule(increment, old.Value, block);
                next = ApplyClassifiedRule(mutation, rule, block);
            }
            else if (appends)
            {
                var held = Pin(access, old);
                next = AppendString((ICompoundAssignmentOperation)mutation, held.Value, held.Continuation, depth);
            }
            else
            {
                var compound = (ICompoundAssignmentOperation)mutation;
                var right = LowerBodyValue(compound.Value, block, depth + 1);
                if (!right.Classification.IsExact)
                { return Approximate(mutation, right.Continuation, right.Classification.Abstention); }
                var rule = CompoundRule(compound, old.Value, right.Value, right.Continuation);
                next = ApplyClassifiedRule(mutation, rule, right.Continuation);
            }
            if (next.Classification.IsExact)
            {
                if (modeled && next.Value.Type == old.Value.Type)
                { _builder!.ElementStore(next.Continuation, writeSite, array.Value, indices[0], next.Value); }
                else
                { ElementWrite(next.Continuation, writeSite, array.Value); }
                next = mutation is IIncrementOrDecrementOperation { IsPostfix: true } ? new(old.Value, next.Continuation, next.Classification) : next;
            }
            guarded = next;
        }
        return guarded;
    }

    private void ElementWrite(IrBlockId block, OperationId site, IrTerm array)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        RepositoryParameterGuard.ThrowIfInvalid(site.IsDefault, nameof(site));
        array = RepositoryParameterGuard.NotNull(array, nameof(array));
        if (_factory.GetTypeInfo(array.Type).Kind == IrTypeKind.Sequence)
        { _builder!.Write(block, site, IrWriteRegion.Element, array); }
        else
        { _builder!.Write(block, site, IrWriteRegion.Element); }
    }

    private static bool IsSharpProofApi(INamespaceSymbol? space)
    {
        while (space is { IsGlobalNamespace: false, ContainingNamespace.IsGlobalNamespace: false })
        { space = space.ContainingNamespace; }
        return space is { IsGlobalNamespace: false, Name: "SharpProof" };
    }

    private TotalBodyValue UnmodeledStructRead(IOperation operation, IOperation receiver, IrBlockId block, int depth)
    {
        if (receiver is not IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance } &&
            !IsUnmodeledStructThis(receiver))
        {
            var lowered = LowerBodyValue(receiver, block, depth + 1);
            if (!lowered.Classification.IsExact)
            { return Approximate(operation, lowered.Continuation, lowered.Classification.Abstention); }
            block = lowered.Continuation;
        }
        return UnknownStructValue(operation, block);
    }

    private TotalBodyValue UnknownStructValue(IOperation operation, IrBlockId block)
    {
        var value = _context.Temporary(_context.Type(operation.Type));
        _builder!.Havoc(block, _context.Site(operation), IrHavocKind.Variables, IrHavocOrigin.Approximation, value);
        return new(_factory.Variable(value), block, FrontendSubsetClassification.Exact);
    }

    // The owner a field read resolves against: the explicitly lowered
    // receiver, or the implicit this receiver for a non-captured this field.
    private IrTerm? FieldReadOwner(IrTerm? receiver, bool implicitThis, bool captured)
    { return receiver ?? (implicitThis && !captured ? _context.ReceiverValue() : null); }

    private TotalBodyValue FieldRead(IOperation operation, IFieldSymbol field, IOperation? instance,
        IrBlockId block, int depth, bool captured = false)
    { RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block)); return FieldRead(operation, field, instance, block, depth, captured, out _); }

    private TotalBodyValue FieldRead(IOperation operation, IFieldSymbol field, IOperation? instance,
        IrBlockId block, int depth, bool captured, out IrTerm? receiver)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        receiver = null;
        var implicitThis = IsImplicitThis(instance);
        if (!implicitThis && !field.IsStatic)
        {
            if (instance == null)
            { return Approximate(operation, block, FrontendAbstention.UnsupportedOperationKind); }
            var lowered = LowerBodyValue(instance, block, depth + 1);
            if (!lowered.Classification.IsExact)
            { return Approximate(operation, lowered.Continuation, lowered.Classification.Abstention); }
            receiver = lowered.Value;
            if (_context.NeedsManagedValueLocation(operation))
            {
                lowered = Pin(instance, lowered);
                receiver = lowered.Value;
            }
            block = lowered.Continuation;
        }
        if (FieldReadOwner(receiver, implicitThis, captured) is { } structOwner && !ApproximateElementReads &&
            CSharpOperationSemantics.IsReadableStructStorage(field.ContainingType) && FieldMember(field) is { } structMember)
        {
            var structRead = new TotalBodyValue(StructGuardedRead(field.ContainingType, structMember, structOwner), block,
                FrontendSubsetClassification.Exact);
            return PinElementReads ? Pin(operation, structRead) : structRead;
        }
        // A struct value is never a null reference, so its read cannot fault.
        if (CSharpOperationSemantics.IsReadableStructStorage(field.ContainingType))
        { receiver = null; }
        if (FieldReadOwner(receiver, implicitThis, captured) is { } owner && !ApproximateElementReads &&
            !SymbolEqualityComparer.Default.Equals(UnorderedInitializerReceiver, field.OriginalDefinition) &&
            FieldMember(field) is { } member)
        {
            var read = ApplyRule(operation, CSharpOperationSemantics.FieldRead(_factory, _factory.PureOpaque(member, AsObject(owner)), receiver), block);
            if (_context.NeedsManagedValueLocation(operation) && operation is IFieldReferenceOperation &&
                (!field.IsReadOnly || implicitThis && (_context.Target.MethodKind == MethodKind.Constructor || _context.Target.IsInitOnly) &&
                    SymbolEqualityComparer.Default.Equals(_context.Target.ContainingType, field.ContainingType)))
            { _context.RecordManagedValueLocation(operation, _factory.PureOpaque(member, AsObject(owner))); }
            return PinElementReads && read.Classification.IsExact ? Pin(operation, read) : read;
        }
        var value = _context.Temporary(_context.Type(field.Type));
        _builder!.Havoc(block, field.IsStatic ? _context.StaticReadSite(operation) :
            captured ? _context.CapturedFieldReadSite(operation) : _context.Site(operation),
            IrHavocKind.Variables, IrHavocOrigin.Approximation, value);
        return ApplyRule(operation, CSharpOperationSemantics.FieldRead(_factory, _factory.Variable(value), receiver), block);
    }

    private (IOperation Read, IMethodSymbol Initializer, IrVarId Ready, HashSet<IOperation> Observations)? _deferredRead;
    private IObjectCreationOperation? _pendingConstructor;
    private IInvocationOperation? _valuePrefixHelper;

    internal void ConfirmConstructorObservation(IOperation operation, IrProgram program)
    {
        if (operation != _pendingConstructor || _valuePrefixHelper is not { } helper)
        { return; }
        var identity = CompilerIdentityBridge.InternSymbol(_factory, helper.TargetMethod);
        var expected = _factory.GetOperationInfo(_context.Site(helper)).SourceSpan;
        if (expected != null && program.Blocks.SelectMany(block => block.Instructions).OfType<IrCallInstruction>().Any(call =>
            _factory.GetMemberInfo(call.Member).Identity == identity &&
            IrOpaqueCallSite.Effects(_factory, call.Operation) == IrOpaqueCallEffects.All &&
            _factory.GetOperationInfo(call.Operation).SourceSpan is { } actual &&
            actual.Document == expected.Document && actual.Start == expected.Start && actual.Length == expected.Length))
        { _pendingConstructor = null; }
    }

    internal void PlanFieldInitialization(IMemberReferenceOperation read, HashSet<IOperation> observations, IrBlockId entry,
        IInvocationOperation? valuePrefixHelper = null)
    {
        var field = read switch
        {
            IFieldReferenceOperation { Field.ContainingType.TypeKind: TypeKind.Class } direct
                when CSharpOperationSemantics.IsStaticFieldReadAfterInitialization(direct.Field) => direct.Field,
            IPropertyReferenceOperation { Arguments.IsEmpty: true } property
                when CanReadInitializedProperty(property.Property) &&
                    property.Property.ContainingType.TypeKind is TypeKind.Struct or TypeKind.Class
                => InitializedGetterField(property),
            _ => null
        };
        if (field != null)
        { PlanDeferredInitialization(read, field.ContainingType, observations, entry, valuePrefixHelper); }
        else if (read is IPropertyReferenceOperation { Arguments.IsEmpty: true, Property.IsStatic: true } computed &&
            CanReadInitializedProperty(computed.Property) &&
            computed.Property.ContainingType.TypeKind is TypeKind.Class or TypeKind.Struct)
        { PlanDeferredInitialization(read, computed.Property.ContainingType, observations, entry, valuePrefixHelper); }
    }

    internal bool IsConsumedDeferredInitialization(IOperation operation)
    {
        return _deferredRead is { } deferred && deferred.Read == operation && deferred.Observations.Count == 0 && _pendingConstructor == null;
    }

    internal void PlanDeferredInitialization(IOperation read, INamedTypeSymbol owner, HashSet<IOperation> observations, IrBlockId entry,
        IInvocationOperation? valuePrefixHelper = null)
    {
        if (!IsValueUse(read) || IsInitializedOwnType(owner) || FieldInitializationFree(read, owner) ||
            Calls?.TryTakeLeadingInitializer(owner) is not { } initializer)
        { return; }
        var ready = _context.Temporary(_factory.BooleanType);
        _builder!.Assign(entry, _context.Site(read), ready, _factory.Boolean(false));
        _deferredRead = (read, initializer, ready, observations);
        _valuePrefixHelper = valuePrefixHelper;
    }

    private IrBlockId InitializeDeferredRead(IrBlockId block, bool optional)
    {
        var (read, initializer, ready, _) = _deferredRead!.Value;
        var site = _context.Site(read);
        var condition = _factory.Unary(IrUnaryOperator.Not, _factory.Variable(ready));
        if (optional)
        {
            var choice = _context.Temporary(_factory.BooleanType);
            _builder!.Havoc(block, site, IrHavocKind.Variables, IrHavocOrigin.Approximation, choice);
            condition = _factory.Binary(IrBinaryOperator.AndAlso, condition, _factory.Variable(choice));
        }
        var run = _builder!.CreateBlock("field:initialize");
        var done = _builder.CreateBlock("field:ready");
        _builder.Branch(block, site, condition, run, done);
        var initialized = EmitOpaqueCall(read, initializer, [], run, null, IrOpaqueCallEffects.All);
        if (optional)
        { _builder.Assign(initialized.Continuation, site, ready, _factory.Boolean(true)); }
        _builder.Goto(initialized.Continuation, site, done);
        return done;
    }

    private IrBlockId CompleteDeferredRead(IrBlockId block, INamedTypeSymbol initializedOwner)
    {
        var completed = InitializeDeferredRead(block, optional: false);
        _deferredRead = null;
        _initializedAtEntry = initializedOwner;
        return completed;
    }

    private IFieldSymbol? InitializedGetterField(IPropertyReferenceOperation property)
    {
        return BodyFreeGetterField(property, CSharpOperationSemantics.IsStaticFieldReadAfterInitialization);
    }

    private IFieldSymbol? BodyFreeGetterField(IPropertyReferenceOperation property, Func<IFieldSymbol, bool> admits)
    {
        return BodyGetterField(property) == null
            ? CSharpOperationSemantics.GetterField(property.Property, admits: admits)
            : null;
    }

    // A [ThreadStatic] field read is admitted as a value use of per-thread
    // storage (see the static field path in TryLowerStorageAndOperator).
    // A static property whose getter returns only such a field, or whose
    // auto-property backing field is one, shares that admission.
    private IFieldSymbol? ThreadStaticGetterField(IPropertyReferenceOperation property)
    {
        return AllowOpaqueCalls && IsValueUse(property)
            ? BodyFreeGetterField(property,
                field => CSharpOperationSemantics.IsThreadStaticValueRead(field, _context.Target.ContainingAssembly))
            : null;
    }

    // A property whose getter returns only a volatile field shares the
    // volatile field read path, including its synchronization snapshot.
    // GetterField requires the returned field's static-ness to match the
    // property's, and an auto-property backing field is never volatile.
    private IFieldSymbol? VolatileGetterField(IPropertyReferenceOperation property)
    {
        return BodyFreeGetterField(property, static field => field.IsVolatile);
    }

    private static bool CanReadInitializedProperty(IPropertySymbol property)
    {
        return property.RefKind == RefKind.None && !property.IsExtern && property.GetAttributes().IsEmpty &&
            property.GetMethod is { } getter && getter.GetAttributes().IsEmpty;
    }

    // A getter known to return just its field shares the field's initialization
    // boundary. Leave explicit type constructors to the source getter path,
    // which also handles the getter's own contracts.
    private TotalBodyValue? TryReadInitializedField(IMemberReferenceOperation operation, IFieldSymbol field,
        IrBlockId block, int depth)
    {
        var owner = field.ContainingType;
        if (FieldInitializationFree(operation, owner) || IsInitializedOwnType(owner))
        { return FieldRead(operation, field, null, block, depth); }
        if (operation is IPropertyReferenceOperation { Property: var property } && !CanReadInitializedProperty(property))
        { return null; }
        if (IsInitializedAtEntry(owner))
        { return FieldRead(operation, field, null, block, depth); }
        if (IsConsumedDeferredInitialization(operation))
        {
            block = CompleteDeferredRead(block, owner);
            return FieldRead(operation, field, null, block, depth);
        }
        if (IsDeferredInitialization(operation))
        { return null; }
        var initializer = TakeUnknownOrLeadingInitializer(owner, operation, includeGuarded: true,
            consultUnknown: operation is IFieldReferenceOperation);
        if (initializer == null)
        { return null; }
        var initialized = EmitOpaqueCall(operation, initializer, [], block, null, IrOpaqueCallEffects.All);
        return FieldRead(operation, field, null, initialized.Continuation, depth);
    }

    private bool FieldInitializationFree(IOperation operation, INamedTypeSymbol owner)
    {
        // A nested member read triggers initialization of its declaring
        // type. The enclosing type matters only if the declaring type's own
        // initializer actually accesses it. Property operations reaching
        // this predicate have already resolved to the field their getter
        // returns, so they share the field boundary.
        return TypeInitializationFree?.Invoke(owner) == true ||
            operation is IMemberReferenceOperation && Calls?.HasNoNestedFieldInitialization(owner) == true;
    }

    private TotalBodyValue? InitializedStaticRead(IOperation operation, IrBlockId block)
    {
        var field = operation switch
        {
            IFieldReferenceOperation { Field.IsStatic: true } read when !CSharpOperationSemantics.IsSupportedFieldRead(read.Field) => read.Field,
            IPropertyReferenceOperation { Property.IsStatic: true, Arguments.Length: 0 } property when BodyGetterField(property) == null =>
                CSharpOperationSemantics.StaticGetOnlyAutoPropertyField(property.Property),
            _ => null
        };
        if (field == null || ShadowCallSkeleton || InitializedStatic?.Invoke(field) is not { } value ||
            !CanMaterialize(value, _context.Type(field.Type), 0))
        { return null; }
        var count = 0;
        return new(Materialize(operation, value, ref block, ref count), block, FrontendSubsetClassification.Exact);
    }

    private TotalBodyValue? ImmutableStaticRead(IOperation operation, IrBlockId block)
    {
        var field = operation switch
        {
            IFieldReferenceOperation { Field.IsStatic: true, Instance: null } read when !CSharpOperationSemantics.IsSupportedFieldRead(read.Field) => read.Field,
            IPropertyReferenceOperation { Property.IsStatic: true, Arguments.Length: 0 } property when BodyGetterField(property) == null =>
                CSharpOperationSemantics.StaticGetOnlyAutoPropertyField(property.Property),
            _ => null
        };
        if (field == null || ShadowCallSkeleton ||
            !(CSharpOperationSemantics.IsReferenceDomain(field.Type) || CSharpOperationSemantics.IsNestedVector(field.Type)) ||
            ImmutableStatic?.Invoke(field) != true)
        { return null; }
        var value = _context.Temporary(_context.Type(field.Type));
        _builder!.Havoc(block, _context.ImmutableStaticReadSite(operation), IrHavocKind.Variables, IrHavocOrigin.Approximation, value);
        return new(_factory.Variable(value), block, FrontendSubsetClassification.Exact);
    }

    private bool CanMaterialize(InitializedValue value, IrTypeId type, int depth)
    {
        var representable = depth <= 8 && _context.Type(value.Type) == type;
        if (representable && value.Fields is { } fields)
        {
            return CSharpOperationSemantics.IsModeledStruct(value.Type) && fields.All(pair =>
                FieldMember(pair.Field) is { } member && _factory.GetMemberInfo(member).ReturnType is var returned &&
                CanMaterialize(pair.Value, returned, depth + 1));
        }
        return representable && (value.Scalar == null
            ? CSharpOperationSemantics.IsReferenceDomain(value.Type)
            : CSharpOperationSemantics.IsScalar(value.Type) &&
                CSharpOperationSemantics.Literal(_factory, value.Type, value.Scalar).Type == type);
    }

    private IrTerm Materialize(IOperation operation, InitializedValue value, ref IrBlockId block, ref int count)
    {
        var type = _context.Type(value.Type);
        if (value.Fields is not { } fields)
        { return value.Scalar == null ? _factory.Null(type) : CSharpOperationSemantics.Literal(_factory, value.Type, value.Scalar); }
        _factory.RegisterValueStructType(type);
        var target = _context.Temporary(type);
        _builder!.Allocate(block, _context.InitializedStaticSite(operation, count++), type, target);
        var created = _factory.Variable(target);
        foreach (var (field, content) in fields)
        {
            var stored = Materialize(operation, content, ref block, ref count);
            RepositoryParameterGuard.ThrowIfInvalid(!StoreInitializer(field, created, operation, stored, block, fresh: true), nameof(value));
        }
        return created;
    }

    internal static bool IsDynamicInstanceField(IFieldSymbol field)
    {
        return field.Type.TypeKind == TypeKind.Dynamic && HasModeledFieldStorage(field);
    }

    private IFieldSymbol? BodyGetterField(IPropertyReferenceOperation property)
    {
        property = RepositoryParameterGuard.NotNull(property, nameof(property));
        var field = CSharpOperationSemantics.GetterField(property.Property, CSharpOperationSemantics.IsBaseAccess(property.Instance),
            AllowOpaqueCalls && !ShadowCallSkeleton && property.Instance != null && property.Type?.TypeKind == TypeKind.Dynamic
                ? IsDynamicInstanceField : null);
        var owner = property.Property.ContainingType;
        return field == null || property.Property.IsStatic || !CSharpOperationSemantics.IsModeledStruct(owner) ||
            owner.StaticConstructors.All(static constructor => constructor.IsImplicitlyDeclared) ||
            SymbolEqualityComparer.Default.Equals(_context.Target.ContainingType, owner) || FieldInitializationFree(property, owner)
            ? field : null;
    }

    private IrTerm StructGuardedRead(ITypeSymbol? owner, IrMemberId member, IrTerm value)
    {
        RepositoryParameterGuard.ThrowIfInvalid(member.IsDefault, nameof(member));
        value = RepositoryParameterGuard.NotNull(value, nameof(value));
        var read = _factory.PureOpaque(member, AsObject(value));
        return !CSharpOperationSemantics.IsReadableStructStorage(owner) ? read : _factory.Conditional(
            _factory.Binary(IrBinaryOperator.Equal, value, _factory.Null(value.Type)),
            CSharpOperationSemantics.DefaultValue(_factory, read.Type), read);
    }

    internal bool StoreInitializer(IFieldSymbol field, IrTerm receiver, IOperation initializer, IrTerm value, IrBlockId block,
        bool zeroInitialization = false, bool fresh = false)
    {
        field = RepositoryParameterGuard.NotNull(field, nameof(field));
        receiver = RepositoryParameterGuard.NotNull(receiver, nameof(receiver));
        initializer = RepositoryParameterGuard.NotNull(initializer, nameof(initializer));
        value = RepositoryParameterGuard.NotNull(value, nameof(value));
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        var site = zeroInitialization || fresh ? _context.FreshWriteSite(initializer)
            : _context.Target.MethodKind == MethodKind.Constructor &&
                receiver is IrVariableTerm targetVariable && _context.Receiver is { } self && targetVariable.Variable == self.Current
                ? _context.ConstructorWriteSite(initializer) : _context.Site(initializer);
        if (CSharpOperationSemantics.IsOpenStructConstructor(_context.Target) &&
            SymbolEqualityComparer.Default.Equals(field.ContainingType, _context.Target.ContainingType))
        {
            WriteFieldEffect(block, site, receiver);
            return true;
        }
        if (!zeroInitialization && IsEffectOnlyInitializer(field) &&
            (value.Type == _context.Type(field.Type) ||
             value is IrNullTerm && field.Type is ITypeParameterSymbol { AllowsRefLikeType: false }))
        {
            WriteFieldEffect(block, site, receiver);
            return true;
        }
        if (FieldMember(field) is not { } member)
        { return false; }
        var storedType = _factory.GetMemberInfo(member).ReturnType;
        if (storedType != value.Type && value is IrNullTerm &&
            (CSharpOperationSemantics.IsReferenceDomain(field.Type) || field.Type.TypeKind == TypeKind.Dynamic ||
                CSharpOperationSemantics.IsNestedVector(field.Type)))
        { value = _factory.Null(storedType); }
        if (storedType != value.Type && field.Type.TypeKind == TypeKind.Dynamic && _factory.CanCast(storedType, value))
        { value = _factory.Cast(storedType, value); }
        if (storedType != value.Type)
        { return false; }
        _builder!.FieldStore(block, site, IrWriteRegion.Field, AsObject(receiver), member, value);
        return true;
    }

    private IFieldSymbol BoundField(IFieldSymbol field)
    {
        if (field.ContainingType is { IsReferenceType: true, IsGenericType: true } &&
            (CSharpOperationSemantics.IsReferenceDomain(field.Type) || CSharpOperationSemantics.IsNestedVectorField(field) ||
                _context.KnownScalarType(field.Type) != null) &&
            _context.RuntimeType(field.ContainingType) is INamedTypeSymbol constructed &&
            !SymbolEqualityComparer.Default.Equals(constructed, field.ContainingType))
        {
            return constructed.GetMembers(field.Name).OfType<IFieldSymbol>().Single(candidate => SymbolEqualityComparer.Default.Equals(candidate.OriginalDefinition, field.OriginalDefinition));
        }
        return field;
    }

    private static bool IsEffectOnlyInitializer(IFieldSymbol field)
    {
        // The initializer still evaluates normally, including calls and
        // faults. These values have no field slot, so record the receiver
        // write without inventing a value for later reads.
        return !field.IsStatic && field.ContainingType.IsReferenceType &&
            (CSharpOperationSemantics.ModeledNullableUnderlying(field.Type) != null ||
                !field.IsVolatile &&
                (field.Type is { TypeKind: TypeKind.Struct, IsRefLikeType: false } &&
                    CSharpOperationSemantics.IsOpaqueDomain(field.Type) && !CSharpOperationSemantics.IsModeledStruct(field.Type) ||
                 field.Type is ITypeParameterSymbol { AllowsRefLikeType: false })) &&
            CSharpOperationSemantics.HasIndependentFieldStorage(field);
    }

    internal bool CanStoreInitializer(IFieldSymbol field)
    {
        field = BoundField(RepositoryParameterGuard.NotNull(field, nameof(field)));
        return IsEffectOnlyInitializer(field) || HasModeledFieldStorage(field);
    }

    private static bool HasModeledFieldStorage(IFieldSymbol field)
    {
        return !field.IsStatic && HasStorageOwnerType(field.ContainingType) &&
            CSharpOperationSemantics.HasIndependentFieldStorage(field) &&
            (CSharpOperationSemantics.IsScalar(field.Type) || CSharpOperationSemantics.IsReferenceDomain(field.Type) ||
                field.Type.TypeKind == TypeKind.Dynamic && field.ContainingType.IsReferenceType && !field.IsVolatile ||
                CSharpOperationSemantics.IsNestedVectorField(field) || CSharpOperationSemantics.IsModeledStruct(field.Type));
    }

    // Opaque member reads project one field from an opaque receiver, so
    // they do not need the containing struct modeled whole (see
    // CSharpOperationSemantics.IsReadableStructStorage). Stores keep
    // HasModeledFieldStorage above.
    private static bool HasReadableFieldStorage(IFieldSymbol field)
    {
        return !field.IsStatic && !field.IsVolatile && !field.IsFixedSizeBuffer &&
            CSharpOperationSemantics.IsReadableStructStorage(field.ContainingType) &&
            CSharpOperationSemantics.HasIndependentFieldStorage(field) &&
            (CSharpOperationSemantics.IsScalar(field.Type) || CSharpOperationSemantics.IsReferenceDomain(field.Type) ||
                CSharpOperationSemantics.IsNestedVectorField(field) || CSharpOperationSemantics.IsModeledStruct(field.Type));
    }

    private IrMemberId? FieldMember(IFieldSymbol field)
    {
        field = BoundField(field);
        if (!HasModeledFieldStorage(field) && !HasReadableFieldStorage(field))
        { return null; }
        var definition = field.OriginalDefinition;
        return _factory.GetOrCreateMember(CompilerIdentityBridge.InternSymbol(_factory, definition), _factory.ObjectType,
            s_fieldSiteNames.GetValue(definition, static read => IrFieldSites.Prefix + CompilerIdentityBridge.CreateSymbolDisplay(read)),
            _context.Type(field.Type), false);
    }

    private IrTerm AsObject(IrTerm receiver)
    { return receiver.Type == _factory.ObjectType ? receiver : _factory.Cast(_factory.ObjectType, receiver); }

    private bool IsMutableField(IFieldReferenceOperation field, bool allowUnknownInitializer = false, bool allowAnyInstance = false)
    { return IsMutableField(field.Field, field.Instance, allowUnknownInitializer, access: field, allowAnyInstance: allowAnyInstance); }

    // Shared backing-field admission for auto-property increment and
    // compound mutations dispatched to FieldMutation: an auto getter, a
    // mutable backing field, and any receiver instance for reference-type
    // containers. The reference-type formulation replaces the former
    // `TypeKind != TypeKind.Struct` check: SetterField admits an instance
    // backing field only for a reference-type containing type (pinned
    // CSharpOperationSemantics.Fields.cs SetterField guard, Roslyn 4.14),
    // so the two formulations agree on every reachable backing, and a
    // static backing takes IsMutableField's static arm, where
    // allowAnyInstance is unused. Lifted increments pass simpleAssignment
    // through IsMutableField exactly as the field increment dispatch does.
    private IFieldSymbol? BackingPropertyMutationField(IPropertyReferenceOperation target, bool liftedIncrement = false)
    {
        return CSharpOperationSemantics.SetterField(target.Property, readsValue: true) is { } backing &&
            IsMutableField(backing, target.Instance,
                allowUnknownInitializer: HasNoPropertyAttributes(target.Property),
                liftedIncrement: liftedIncrement, access: target,
                allowAnyInstance: backing.ContainingType.IsReferenceType)
            ? backing : null;
    }

    private bool IsMutableField(IFieldSymbol field, IOperation? instance, bool allowUnknownInitializer = false, bool liftedIncrement = false,
        IOperation? access = null, bool allowAnyInstance = false)
    {
        field = BoundField(field);
        if (field.IsStatic)
        {
            return instance == null && (CSharpOperationSemantics.IsSupportedFieldRead(field) &&
                    CSharpOperationSemantics.IsSupportedFieldWrite(field, _context.Target.ContainingAssembly) ||
                CSharpOperationSemantics.IsStaticFieldReadAfterInitialization(field) &&
                    (IsInitializedStaticWrite(field) ||
                        allowUnknownInitializer && (MayWriteUnknownInitializedStatic(field) || MayWriteLeadingStatic(access, field))));
        }
        // The any-instance conjunct uses the general reference-type rule
        // rather than enumerating the struct exclusion: this arm is only
        // evaluated after the write conjunct above, which for an instance
        // field already requires a reference-type containing type (pinned
        // CSharpOperationSemantics.Fields.cs IsSupportedFieldWrite
        // instance arm, Roslyn 4.14), and a struct containing type is
        // never a reference type, so the two formulations agree on every
        // evaluation that reaches this conjunct. Struct places therefore
        // keep falling through to the modeled-struct place arms.
        return CSharpOperationSemantics.IsSupportedFieldRead(field) &&
            CSharpOperationSemantics.IsSupportedFieldWrite(field, _context.Target.ContainingAssembly, simpleAssignment: liftedIncrement) &&
            (allowAnyInstance ? field.ContainingType.IsReferenceType :
                IsImplicitThis(instance) || instance is IParameterReferenceOperation or ILocalReferenceOperation ||
                liftedIncrement && instance is IPropertyReferenceOperation { Type.IsReferenceType: true });
    }

    private bool IsInitializedOwnType(INamedTypeSymbol owner)
    { return !_context.UncheckedTypeInitialization && SymbolEqualityComparer.Default.Equals(_context.Target.ContainingType, owner); }

    private bool IsInitializedAtEntry(INamedTypeSymbol owner)
    { return SymbolEqualityComparer.Default.Equals(owner, _initializedAtEntry); }

    // Unknown (explicit .cctor) initializers may run at the access; otherwise a
    // beforefieldinit initializer may be taken only when this access is the
    // planned leading (or, optionally, guarded) initialization, which then
    // marks the owner initialized at entry. Shared by field/property reads,
    // writes, mutations, volatile reads, and reference-return address checks.
    // A null access selects the unknown-only sites (volatile writes, events,
    // pointer expressions), which never take a leading initializer or mark.
    private IMethodSymbol? TakeUnknownOrLeadingInitializer(INamedTypeSymbol owner, IOperation? access,
        bool includeGuarded, bool consultUnknown = true)
    {
        var initializer = consultUnknown ? UnknownStaticInitializer?.Invoke(owner) : null;
        if (initializer == null && access != null &&
            (includeGuarded ? IsLeadingInitialization(access) : access == LeadingInitialization))
        {
            initializer = Calls?.TryTakeLeadingInitializer(owner);
            if (initializer != null && access == LeadingInitialization)
            { _initializedAtEntry = owner; }
        }
        return initializer;
    }

    private static bool HasNoPropertyAttributes(IPropertySymbol property)
    {
        return property.GetAttributes().IsEmpty &&
            (property.GetMethod == null || property.GetMethod.GetAttributes().IsEmpty) &&
            (property.SetMethod == null || property.SetMethod.GetAttributes().IsEmpty);
    }

    // The CFG captures the location, reads it once, then assigns only on
    // the null branch. The read has already checked type initialization.
    internal bool IsThreadStaticCoalescingStore(IFieldReferenceOperation target)
    {
        target = RepositoryParameterGuard.NotNull(target, nameof(target));
        var field = target.Field;
        if (!AllowOpaqueCalls || ShadowCallSkeleton || field.IsReadOnly ||
            !CSharpOperationSemantics.IsThreadStaticValueRead(field, _context.Target.ContainingAssembly))
        { return false; }
        var syntax = target.Syntax;
        while (syntax.Parent is Microsoft.CodeAnalysis.CSharp.Syntax.ParenthesizedExpressionSyntax parenthesized)
        { syntax = parenthesized; }
        return syntax.Parent is Microsoft.CodeAnalysis.CSharp.Syntax.AssignmentExpressionSyntax assignment &&
            assignment.RawKind == (int)Microsoft.CodeAnalysis.CSharp.SyntaxKind.CoalesceAssignmentExpression &&
            assignment.Left == syntax;
    }

    private bool MayWriteLeadingStatic(IOperation? access, IFieldSymbol field, bool simpleAssignment = false)
    {
        field = BoundField(field);
        return !ShadowCallSkeleton && field.IsStatic &&
            CSharpOperationSemantics.IsStaticFieldWriteAfterInitialization(field, _context.Target.ContainingAssembly, simpleAssignment) &&
            (IsInitializedAtEntry(field.ContainingType) ||
                access == LeadingInitialization && Calls?.CanTakeLeadingInitializer(field.ContainingType) == true);
    }

    private bool IsStaticConstructorAutoPropertyStore(IPropertyReferenceOperation property, out IFieldSymbol? backing)
    {
        backing = null;
        if (ShadowCallSkeleton || property.Instance != null || !property.Arguments.IsEmpty ||
            _context.Target is not { MethodKind: MethodKind.StaticConstructor, IsImplicitlyDeclared: false } ||
            CSharpOperationSemantics.StaticGetOnlyAutoPropertyField(property.Property) is not { } field ||
            !IsInitializedOwnType(field.ContainingType) ||
            field.ContainingType.TypeKind is not (TypeKind.Class or TypeKind.Struct) ||
            !CSharpOperationSemantics.IsStaticFieldReadAfterInitialization(field))
        { return false; }
        backing = BoundField(field);
        return true;
    }

    internal bool IsCapturableStaticPropertyStore(IPropertyReferenceOperation property)
    {
        property = RepositoryParameterGuard.NotNull(property, nameof(property));
        if (ShadowCallSkeleton || property.Instance != null || !property.Arguments.IsEmpty || !property.Property.IsStatic)
        { return false; }
        if (IsStaticConstructorAutoPropertyStore(property, out _))
        { return true; }
        if (CSharpOperationSemantics.SetterField(property.Property) is { } setField)
        {
            return CSharpOperationSemantics.IsSupportedFieldWrite(BoundField(setField), _context.Target.ContainingAssembly, simpleAssignment: true) ||
                IsInitializedStaticWrite(setField, simpleAssignment: true) ||
                HasNoPropertyAttributes(property.Property) &&
                    (MayWriteUnknownInitializedStatic(setField, simpleAssignment: true) ||
                        MayWriteLeadingStatic(property, setField, simpleAssignment: true));
        }
        return property.Property.SetMethod != null &&
            (IsInitializedOwnType(property.Property.ContainingType) ||
                TypeInitializationFree?.Invoke(property.Property.ContainingType) == true ||
                Calls?.MayRunUnknownInitializer(property.Property.ContainingType) == true ||
                property == LeadingInitialization && Calls?.CanTakeLeadingInitializer(property.Property.ContainingType) == true);
    }

    internal bool IsInitializedStaticWrite(IFieldSymbol field, bool simpleAssignment = false)
    {
        field = BoundField(RepositoryParameterGuard.NotNull(field, nameof(field)));
        if (ShadowCallSkeleton || !field.IsStatic)
        { return false; }
        if (field.IsReadOnly)
        {
            return simpleAssignment && _context.Target is { MethodKind: MethodKind.StaticConstructor, IsImplicitlyDeclared: false } &&
                IsInitializedOwnType(field.ContainingType) && field.ContainingType.TypeKind == TypeKind.Class &&
                !field.IsImplicitlyDeclared && CSharpOperationSemantics.IsReferenceDomain(field.Type) &&
                CSharpOperationSemantics.IsStaticFieldReadAfterInitialization(field);
        }
        return CSharpOperationSemantics.IsStaticFieldWriteAfterInitialization(field, _context.Target.ContainingAssembly, simpleAssignment) &&
            (TypeInitializationFree?.Invoke(field.ContainingType) == true || IsInitializedOwnType(field.ContainingType) ||
                Calls?.HasNoNestedFieldInitialization(field.ContainingType) == true);
    }

    private bool MayWriteUnknownInitializedStatic(IFieldSymbol field, bool simpleAssignment = false)
    {
        field = BoundField(field);
        return !ShadowCallSkeleton && field.IsStatic && UnknownStaticInitializer != null &&
            field.ContainingType.StaticConstructors.Any(static constructor => !constructor.IsImplicitlyDeclared) &&
            CSharpOperationSemantics.IsStaticFieldWriteAfterInitialization(field, _context.Target.ContainingAssembly, simpleAssignment);
    }

    private TotalBodyValue FieldMutation(IOperation operation, IFieldReferenceOperation field, IrBlockId block, int depth,
        bool captured = false, CaptureId? capturedId = null)
    { RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block)); return FieldMutation(operation, field, field.Field, field.Instance, block, depth, captured, capturedId); }

    private TotalBodyValue FieldMutation(IOperation operation, IOperation access, IFieldSymbol field, IOperation? instance,
        IrBlockId block, int depth, bool captured = false, CaptureId? capturedId = null)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        if (field.IsStatic && !ShadowCallSkeleton && !CSharpOperationSemantics.IsSupportedFieldRead(field) &&
            TypeInitializationFree?.Invoke(field.ContainingType) != true &&
            !(access is IMemberReferenceOperation memberAccess && FieldInitializationFree(memberAccess, field.ContainingType)) &&
            !IsInitializedOwnType(field.ContainingType) &&
            !IsInitializedAtEntry(field.ContainingType))
        {
            var initializer = TakeUnknownOrLeadingInitializer(field.ContainingType, access, includeGuarded: false);
            if (initializer == null)
            { return Approximate(operation, block, FrontendAbstention.UnsupportedOperationKind); }
            block = EmitOpaqueCall(operation, initializer, [], block, null, IrOpaqueCallEffects.All).Continuation;
        }
        TotalBodyValue old;
        IrTerm? receiver;
        if (captured && capturedId is { } captureId && instance is { } receiverOperation &&
            _context.PinnedOperand(receiverOperation) is { } pinnedReceiver)
        {
            // The capture definition already pinned the receiver and read the
            // old value into the capture variable before the RHS ran. Reuse
            // both instead of re-evaluating the receiver (mirrors the
            // captured-read threading in PropertyMutation).
            receiver = pinnedReceiver;
            old = new(_factory.Variable(_context.Capture(captureId, field.Type)), block, FrontendSubsetClassification.Exact);
        }
        else
        {
            old = FieldRead(access, field, instance, block, depth, captured, out receiver);
        }
        if (!old.Classification.IsExact)
        { return Approximate(operation, old.Continuation, old.Classification.Abstention); }
        TotalBodyValue next;
        if (operation is IIncrementOrDecrementOperation { IsLifted: true } lifted)
        { next = LiftedMemberIncrement(lifted, old.Value, old.Continuation); }
        else if (operation is IIncrementOrDecrementOperation increment)
        {
            var rule = IncrementRule(increment, old.Value, old.Continuation);
            next = ApplyClassifiedRule(operation, rule, old.Continuation);
        }
        else if (!captured && access is IFieldReferenceOperation && !field.IsStatic &&
            operation is ICompoundAssignmentOperation update && IsDelegateUpdate(update))
        {
            var held = Pin(access, old);
            if (receiver != null)
            { receiver = Pin(instance!, receiver, held.Continuation); }
            var right = LowerBodyValue(update.Value, held.Continuation, depth + 1);
            if (!right.Classification.IsExact)
            { return Approximate(operation, right.Continuation, right.Classification.Abstention); }
            next = ApplyDelegateUpdate(update, held.Value, right);
        }
        else if ((!captured || IsImplicitThis(instance)) && AdmitStringAppend(operation))
        {
            var held = Pin(access, old);
            if (receiver != null)
            { receiver = Pin(instance!, receiver, held.Continuation); }
            next = AppendString((ICompoundAssignmentOperation)operation, held.Value, held.Continuation, depth);
        }
        else
        {
            var compound = (ICompoundAssignmentOperation)operation;
            var held = old;
            if (receiver != null && !IsImplicitThis(instance) &&
                instance is not (IParameterReferenceOperation or ILocalReferenceOperation))
            {
                // A computed receiver (field, element, property or call) was
                // evaluated once by the read above. Pin it and the old value
                // before the RHS so the store still targets that location.
                held = Pin(access, old);
                receiver = Pin(instance!, receiver, held.Continuation);
            }
            var right = LowerBodyValue(compound.Value, held.Continuation, depth + 1);
            if (!right.Classification.IsExact)
            { return Approximate(operation, right.Continuation, right.Classification.Abstention); }
            var rule = CompoundRule(compound, held.Value, right.Value, right.Continuation);
            next = ApplyClassifiedRule(operation, rule, right.Continuation);
        }
        if (next.Classification.IsExact)
        {
            var stored = ApplyRule(operation, CSharpOperationSemantics.FieldWrite(_factory, next.Value, receiver), next.Continuation);
            var region = FieldStoreWriteRegion(field, instance);
            Store(stored.Continuation, ReceiverWriteSite(operation, instance), region, field,
                receiver ?? (captured ? null : ImplicitReceiver(instance)), next.Value);
            next = operation is IIncrementOrDecrementOperation { IsPostfix: true }
                ? new(old.Value, stored.Continuation, FrontendSubsetClassification.Exact)
                : new(next.Value, stored.Continuation, FrontendSubsetClassification.Exact);
        }
        return next;
    }

    private TotalBodyValue FieldWrite(ISimpleAssignmentOperation assignment,
        IFieldReferenceOperation field, IrBlockId block, int depth, bool captured = false)
    { RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block)); return FieldWrite(assignment, field.Field, field.Instance, block, depth, captured, field); }

    private TotalBodyValue FieldWrite(ISimpleAssignmentOperation assignment,
        IFieldSymbol field, IOperation? instance, IrBlockId block, int depth, bool captured = false, IOperation? targetAccess = null)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        if (CSharpOperationSemantics.IsOpenStructConstructor(_context.Target) &&
            CSharpOperationSemantics.IsConstructorReadOnlyStore(field, instance, _context.Target, _context.Target.ContainingAssembly))
        {
            var value = LowerBodyValue(assignment.Value, block, depth + 1);
            if (value.Classification.IsExact)
            { WriteFieldEffect(value.Continuation, _context.Site(assignment), _context.ReceiverValue()); }
            return value;
        }
        IrTerm? receiver = null;
        var implicitThis = IsImplicitThis(instance);
        if (!field.IsStatic && !implicitThis)
        {
            if (instance == null)
            { return Approximate(assignment, block, FrontendAbstention.UnsupportedOperationKind); }
            var lowered = LowerBodyValue(instance, block, depth + 1);
            if (!lowered.Classification.IsExact)
            { return Approximate(assignment, lowered.Continuation, lowered.Classification.Abstention); }
            receiver = lowered.Value;
            block = lowered.Continuation;
        }
        var right = LowerBodyValue(assignment.Value, block, depth + 1);
        if (!right.Classification.IsExact)
        { return right; }
        var storeBlock = right.Continuation;
        if (field.IsStatic && !ShadowCallSkeleton && !IsInitializedOwnType(field.ContainingType) &&
            !(captured && targetAccess is IFieldReferenceOperation target && IsThreadStaticCoalescingStore(target)) &&
            !IsInitializedAtEntry(field.ContainingType) &&
            !CSharpOperationSemantics.IsSupportedFieldWrite(BoundField(field), _context.Target.ContainingAssembly, simpleAssignment: true) &&
            !IsInitializedStaticWrite(field, simpleAssignment: true))
        {
            var initializer = TakeUnknownOrLeadingInitializer(field.ContainingType,
                targetAccess ?? assignment.Target, includeGuarded: false);
            if (initializer == null)
            { return Approximate(assignment, storeBlock, FrontendAbstention.UnsupportedOperationKind); }
            storeBlock = EmitOpaqueCall(assignment, initializer, [], storeBlock, null, IrOpaqueCallEffects.All).Continuation;
        }
        var result = ApplyRule(assignment,
            CSharpOperationSemantics.FieldWrite(_factory, right.Value, receiver), storeBlock);
        var region = FieldStoreWriteRegion(field, instance);
        Store(result.Continuation, ReceiverWriteSite(assignment, instance), region, field,
            receiver ?? ImplicitReceiver(instance), right.Value);
        return result;
    }

    private IFieldSymbol? AutoPropertyStoreField(IPropertyReferenceOperation target)
    {
        var property = target.Property;
        var assembly = _context.Target.ContainingAssembly;
        if (CSharpOperationSemantics.SetterField(property) is { } set)
        { return CSharpOperationSemantics.IsAutoPropertyValueStore(set = BoundField(set), assembly) ? set : null; }
        if (CSharpOperationSemantics.InitSetterField(property) is { } init)
        { return CSharpOperationSemantics.IsAutoPropertyValueStore(init = BoundField(init), assembly, readOnlyStore: true) ? init : null; }
        return CSharpOperationSemantics.GetOnlyAutoPropertyField(property) is { } getOnly &&
            _context.Target is { MethodKind: MethodKind.Constructor, IsStatic: false } constructor &&
            SymbolEqualityComparer.Default.Equals(constructor.ContainingType.OriginalDefinition, property.ContainingType.OriginalDefinition) &&
            target.Instance is IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance } &&
            CSharpOperationSemantics.IsAutoPropertyValueStore(getOnly = BoundField(getOnly), assembly, readOnlyStore: true)
            ? getOnly : null;
    }

    private IrTerm? ImplicitReceiver(IOperation? instance)
    { return IsImplicitThis(instance) ? _context.ReceiverValue() : null; }

    private static IrWriteRegion FieldStoreWriteRegion(IFieldSymbol field, IOperation? instance)
    {
        return field.IsStatic ? IrWriteRegion.Static :
            instance is IParameterReferenceOperation ? IrWriteRegion.Parameter : IrWriteRegion.Field;
    }

    private void Store(IrBlockId block, OperationId site, IrWriteRegion region, IFieldSymbol field, IrTerm? receiver, IrTerm value)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        RepositoryParameterGuard.ThrowIfInvalid(site.IsDefault, nameof(site));
        if (receiver != null && region is IrWriteRegion.Field or IrWriteRegion.Parameter && FieldMember(field) is { } member)
        {
            var storedType = _factory.GetMemberInfo(member).ReturnType;
            if (storedType != value.Type && value is IrNullTerm &&
                (CSharpOperationSemantics.IsReferenceDomain(field.Type) || field.Type.TypeKind == TypeKind.Dynamic ||
                    CSharpOperationSemantics.IsNestedVector(field.Type)))
            { value = _factory.Null(storedType); }
            if (storedType == value.Type)
            {
                _builder!.FieldStore(block, site, region, AsObject(receiver), member, value);
                return;
            }
        }
        if (field.IsStatic)
        { _builder!.Write(block, site, IrWriteRegion.Static); }
        else
        { WriteFieldEffect(block, site, receiver); }
    }

    private void WriteFieldEffect(IrBlockId block, OperationId site, IrTerm? receiver)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        RepositoryParameterGuard.ThrowIfInvalid(site.IsDefault, nameof(site));
        if (receiver != null && _factory.GetTypeInfo(receiver.Type).Kind == IrTypeKind.Reference)
        { _builder!.Write(block, site, IrWriteRegion.Field, receiver); }
        else
        { _builder!.Write(block, site, IrWriteRegion.Field); }
    }

    private OperationId ReceiverWriteSite(IOperation operation, IOperation? instance)
    {
        if (IsImplicitThis(instance))
        {
            return FreshReceiver ? _context.FreshWriteSite(operation)
                : _context.Target.MethodKind == MethodKind.Constructor ? _context.ConstructorWriteSite(operation)
                : _context.Site(operation);
        }
        return instance != null && CSharpOperationSemantics.IsFreshReceiver(instance.Syntax, _context.Compilation)
            ? _context.FreshWriteSite(operation) : _context.Site(operation);
    }

    private GuardedExpression? StringEqualsClause(IInvocationOperation invocation, TotalParameterState state, int depth)
    {
        if (invocation is { Instance: { } instance, Arguments.Length: 1 } &&
            CSharpOperationSemantics.IsStringInstanceEqualsCall(invocation.TargetMethod))
        {
            var receiver = LowerClause(instance, state, depth + 1);
            var argument = LowerClause(invocation.Arguments[0].Value, state, depth + 1);
            return Compose(invocation, receiver, argument,
                CSharpOperationSemantics.StringInstanceEquals(_factory, receiver.Value, argument.Value));
        }
        if (!CSharpOperationSemantics.IsStringEqualsCall(invocation.TargetMethod) || invocation.Arguments.Length != 2)
        { return null; }
        var arguments = ImmutableArray.CreateBuilder<GuardedExpression>(2);
        arguments.Count = 2;
        foreach (var argument in invocation.Arguments)
        {
            var parameter = argument.Parameter ?? throw new InvalidOperationException("A string equality argument has no parameter.");
            arguments[parameter.Ordinal] = LowerClause(argument.Value, state, depth + 1);
        }
        var classification = First([arguments[0].Classification, arguments[1].Classification]);
        return classification.IsExact
            ? new(_factory.Binary(IrBinaryOperator.StringEquals, arguments[0].Value, arguments[1].Value),
                And(arguments[0].SafeCondition, arguments[1].SafeCondition), classification)
            : Failed(invocation, classification.Abstention);
    }

    private GuardedExpression Compose(IOperation operation, GuardedExpression receiver, GuardedExpression argument, TotalScalarRule rule)
    {
        rule = RepositoryParameterGuard.ValidateInitialized(rule, rule.Value is null, nameof(rule), "Value must be initialized.");
        var classification = First([receiver.Classification, argument.Classification]);
        if (!classification.IsExact)
        { return Failed(operation, classification.Abstention); }
        var safe = And(receiver.SafeCondition, argument.SafeCondition);
        foreach (var fault in rule.Throws)
        { safe = And(safe, Not(fault.Condition)); }
        return new(rule.Value, safe, rule.Classification);
    }

    private GuardedExpression Compose(IOperation operation, ImmutableArray<GuardedExpression> children)
    {
        var classification = First([.. children.Select(value => value.Classification)]);
        if (!classification.IsExact)
        {
            return Failed(operation, classification.Abstention);
        }
        var rule = CSharpOperationSemantics.Apply(_factory, operation, [.. children.Select(value => value.Value)],
            _context.Compilation?.Options.CheckOverflow);
        if (!rule.Classification.IsExact)
        {
            return Failed(operation, rule.Classification.Abstention);
        }
        IrTerm safe = _factory.Boolean(true);
        foreach (var child in children)
        {
            safe = And(safe, child.SafeCondition);
        }
        foreach (var fault in rule.Throws)
        {
            safe = And(safe, Not(fault.Condition));
        }
        return new(rule.Value, safe, rule.Classification);
    }

    private TotalBodyValue ApplyBody(IOperation operation, ImmutableArray<TotalBodyValue> children)
    {

        var block = children[children.Length - 1].Continuation;
        var classification = First([.. children.Select(value => value.Classification)]);
        if (!classification.IsExact)
        {
            return Approximate(operation, block, classification.Abstention);
        }
        if (IsNonThrowingOpaqueOperator(operation))
        { return new(Unknown(operation, block, _context.Type(operation.Type)), block, FrontendSubsetClassification.Exact); }
        if (DecimalOperator(operation, block) is { } computed)
        { return computed; }
        if (AllowOpaqueCalls && operation is IConversionOperation native && NativeIntegerConversion(native, children[0].Value, block) is { } converted)
        { return converted; }
        if (operation is IConversionOperation conversion && CSharpOperationSemantics.IsOpaqueFloatingConversion(conversion))
        {
            var unknown = _context.Temporary(_context.Type(conversion.Type));
            _builder!.Havoc(block, _context.Site(conversion), IrHavocKind.Variables, IrHavocOrigin.Approximation, unknown);
            return new(_factory.Variable(unknown), block, FrontendSubsetClassification.Exact);
        }
        if (operation is IConversionOperation changing && ValueChangingConversion(changing, block) is { } changed)
        { return changed; }
        var rule = CSharpOperationSemantics.Apply(_factory, operation, [.. children.Select(value => value.Value)],
            _context.Compilation?.Options.CheckOverflow);
        return ApplyClassifiedRule(operation, rule, block);
    }

    internal TotalBodyValue LowerScalarCall(IInvocationOperation invocation, TotalScalarCallModel model, IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        if (model.StringConcatenation && (CSharpOperationSemantics.IsConcatenationOperand(invocation.Syntax) ||
            CSharpOperationSemantics.IsStringOnlyInterpolationHole(invocation) || IsSplicedHole(invocation)))
        { return Approximate(invocation, block, FrontendAbstention.UnsupportedOperationKind); }
        var preconditions = MetadataCallee?.Invoke(invocation.TargetMethod);
        var arguments = ImmutableArray.CreateBuilder<IrTerm>(model.ParameterCount);
        arguments.Count = model.ParameterCount;
        foreach (var argument in invocation.Arguments)
        {
            var lowered = LowerBodyValue(argument.Value, block, depth + 1);
            if (!lowered.Classification.IsExact)
            { return lowered; }
            var parameter = argument.Parameter ?? throw new InvalidOperationException("A scalar call argument has no parameter.");
            arguments[parameter.Ordinal] = preconditions == null ? lowered.Value : Pin(argument, lowered.Value, lowered.Continuation);
            block = lowered.Continuation;
        }
        var boundArguments = arguments.ToImmutable();
        if (preconditions != null)
        { MetadataPreconditions!(invocation, preconditions, boundArguments, block); }
        RecordScalarEffects(invocation, invocation.TargetMethod, model, boundArguments, block);
        var rule = model.Apply(boundArguments);
        if (model.StringConcatenation && rule.Classification.IsExact)
        { return CaptureStringConcatenation(invocation, boundArguments, block); }
        return ApplyClassifiedRule(invocation, rule, block, beforeThrow: model.ExceptionResourceEffects
            ? thrown => thrown.IsDefault ? throw new ArgumentOutOfRangeException(nameof(thrown))
                : ScalarExceptionResourceEffects(invocation, boundArguments, thrown) : null);
    }

    internal IrBlockId ScalarExceptionResourceEffects(IInvocationOperation operation, ImmutableArray<IrTerm> values, IrBlockId block)
    {
        RepositoryParameterGuard.RequireInitialized(values.IsDefault, nameof(values), "Array must be initialized.");
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        if (!ShadowCallSkeleton)
        {
            if (operation.TargetMethod.GetDocumentationCommentId() == "M:System.Math.Abs(System.Int32)" &&
                values.Length == 1 && values[0].Type == _factory.IntegerType)
            {
                var site = _factory.CreateOperation(IrOpaqueCallSite.ScalarExceptionInitialization("MathAbsInt32"),
                    _factory.GetOperationInfo(_context.Site(operation)).SourceSpan);
                var initialize = _context.Temporary(_factory.BooleanType);
                _builder!.Havoc(block, site, IrHavocKind.Variables, IrHavocOrigin.Approximation, initialize);
                var runtime = _builder.CreateBlock("scalar:fault-resource-effects");
                var done = _builder.CreateBlock("scalar:fault-resource-ready");
                _builder.Branch(block, site, _factory.Variable(initialize), runtime, done);
                var initialized = EmitOpaqueCall(operation, operation.TargetMethod, values, runtime, null, IrOpaqueCallEffects.All).Continuation;
                _builder.Goto(initialized, site, done);
                return done;
            }
            return EmitOpaqueCall(operation, operation.TargetMethod, values, block, null, IrOpaqueCallEffects.All).Continuation;
        }
        var throws = _context.Temporary(_factory.BooleanType);
        _builder!.Havoc(block, _context.OpaqueCallSite(operation, IrOpaqueCallEffects.All,
            CompilerIdentityBridge.CreateSymbolDisplay(operation.TargetMethod)),
            IrHavocKind.Variables, IrHavocOrigin.Approximation, throws);
        return ApplyGuard(operation, new TotalScalarRule(_factory.Boolean(false),
            [new(IrExceptionKind.Unknown, _factory.Variable(throws))], FrontendSubsetClassification.Exact), block);
    }

    internal void RecordScalarEffects(IOperation operation, IMethodSymbol method, TotalScalarCallModel model,
        ImmutableArray<IrTerm> arguments, IrBlockId block)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        method = RepositoryParameterGuard.NotNull(method, nameof(method));
        operation = RepositoryParameterGuard.NotNull(operation, nameof(operation));
        if (model.Effects == IrOpaqueCallEffects.None)
        { return; }
        if (ShadowCallSkeleton)
        {
            var unknown = _context.Temporary(_factory.BooleanType);
            _builder!.Havoc(block, _context.OpaqueCallSite(operation, model.Effects, CompilerIdentityBridge.CreateSymbolDisplay(method)), IrHavocKind.Variables, IrHavocOrigin.Approximation, unknown);
            return;
        }
        RepositoryParameterGuard.RequireInitialized(arguments.IsDefault, nameof(arguments), "Array must be initialized.");

        var member = OpaqueCallMember(method, arguments, null, out var display);
        _builder!.CallSnapshot(block, _context.OpaqueCallSite(operation, model.Effects, display), null, member, null, arguments);
    }

    private const int SmallestMaximumArrayLength = 0x7FEFFFFF;

    private IrBlockId ExceedsMaximumArrayLength(IOperation operation, IOperation size, IrTerm length, IrBlockId block)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        if (size.ConstantValue is { HasValue: true, Value: int i and <= SmallestMaximumArrayLength } ||
            size.ConstantValue is { HasValue: true, Value: uint u and <= (uint)SmallestMaximumArrayLength } ||
            size.ConstantValue is { HasValue: true, Value: long l and <= SmallestMaximumArrayLength } ||
            size.ConstantValue is { HasValue: true, Value: ulong ul and <= (ulong)SmallestMaximumArrayLength })
        { return block; }
        var info = _factory.GetTypeInfo(length.Type);
        var limit = info.Signed
            ? _factory.Integer(length.Type, (long)SmallestMaximumArrayLength)
            : _factory.Integer(length.Type, (ulong)SmallestMaximumArrayLength);
        return MayFault(operation, _factory.Binary(IrBinaryOperator.GreaterThan, length, limit),
            IrOpaqueCallSite.BeyondMaximumArrayLength, block);
    }

    private IrBlockId MayFault(IOperation operation, IrTerm beyond, string label, IrBlockId block)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        var site = _context.Site(operation);
        var uncertain = _builder!.CreateBlock(label);
        var thrown = _builder.CreateBlock("throw");
        var normal = _builder.CreateBlock("normal");
        _builder.Branch(block, site, beyond, uncertain, normal);
        var fails = _context.Temporary(_factory.BooleanType);
        _builder.Havoc(uncertain, _context.OpaqueCallSite(operation, IrOpaqueCallEffects.Throws, label),
            IrHavocKind.Variables, IrHavocOrigin.Approximation, fails);
        _builder.Branch(uncertain, site, _factory.Variable(fails), thrown, normal);
        _builder.Throw(thrown, site, IrExceptionKind.Unknown,
            ExceptionTarget?.Invoke(IrExceptionKind.Unknown, site) ?? _exceptionalExit);
        return normal;
    }

    private TotalBodyValue ApplyClassifiedRule(IOperation operation, TotalScalarRule rule, IrBlockId block,
        IOperation? abstentionOperation = null, Func<IrBlockId, IrBlockId>? beforeThrow = null)
    {
        rule = RepositoryParameterGuard.ValidateInitialized(rule, rule.Value is null, nameof(rule), "Value must be initialized.");

        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        return rule.Classification.IsExact ? ApplyRule(operation, rule, block, beforeThrow)
            : Approximate(abstentionOperation ?? operation, block, rule.Classification.Abstention);
    }

    private IrBlockId ApplyGuard(IOperation operation, TotalScalarRule rule, IrBlockId block)
    {
        return CompactIr ? ApplyFaults(operation, rule.Throws, block) : ApplyRule(operation, rule, block).Continuation;
    }

    private TotalBodyValue ApplyRule(IOperation operation, TotalScalarRule rule, IrBlockId block,
        Func<IrBlockId, IrBlockId>? beforeThrow = null)
    {
        rule = RepositoryParameterGuard.ValidateInitialized(rule, rule.Value is null, nameof(rule), "Value must be initialized.");

        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        block = ApplyFaults(operation, rule.Throws, block, beforeThrow);
        return Capture(operation, new(rule.Value, block, rule.Classification));
    }

    private IrBlockId ApplyFaults(IOperation operation, ImmutableArray<TotalThrow> faults, IrBlockId block,
        Func<IrBlockId, IrBlockId>? beforeThrow = null)
    {
        foreach (var fault in faults)
        {
            var thrown = _builder!.CreateBlock("throw");
            var normal = _builder.CreateBlock("normal");
            var site = _context.Site(operation);
            _builder.Branch(block, site, fault.Condition, thrown, normal);
            thrown = beforeThrow?.Invoke(thrown) ?? thrown;
            _builder.Throw(thrown, site, fault.Kind, ExceptionTarget?.Invoke(fault.Kind, site) ?? _exceptionalExit);
            block = normal;
        }
        return block;
    }

    private TotalBodyValue Lazy(IBinaryOperation operation, IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        if (operation.OperatorMethod != null || operation.IsLifted)
        {
            if (AllowOpaqueCalls && !ShadowCallSkeleton && !operation.IsLifted &&
                operation.OperatorMethod is { } combine &&
                LazyUserOperator(operation, combine, block, depth) is { } userLazy)
            { return userLazy; }
            return Approximate(operation, block, FrontendAbstention.UserDefinedOperator);
        }
        var left = LowerBodyValue(operation.LeftOperand, block, depth + 1);
        if (!left.Classification.IsExact)
        {
            return left;
        }
        var rightBlock = _builder!.CreateBlock("lazy:right");
        var skipped = _builder.CreateBlock("lazy:skip");
        var join = _builder.CreateBlock("lazy:join");
        var target = _context.Temporary(_factory.BooleanType);
        var site = _context.Site(operation);
        var isAnd = operation.OperatorKind == BinaryOperatorKind.ConditionalAnd;
        _builder.Branch(left.Continuation, site, left.Value, isAnd ? rightBlock : skipped, isAnd ? skipped : rightBlock);
        _builder.Assign(skipped, site, target, _factory.Boolean(!isAnd));
        _builder.Goto(skipped, site, join);
        var right = LowerBodyValue(operation.RightOperand, rightBlock, depth + 1);
        _builder.Assign(right.Continuation, site, target, right.Value);
        _builder.Goto(right.Continuation, site, join);
        return new(_factory.Variable(target), join, right.Classification);
    }

    private TotalBodyValue Conditional(IOperation operation, IOperation conditionOperation, IOperation whenTrue,
        IOperation whenFalse, IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        var condition = LowerBodyValue(conditionOperation, block, depth + 1);
        if (!condition.Classification.IsExact)
        {
            return Approximate(operation, condition.Continuation, condition.Classification.Abstention);
        }
        var trueBlock = _builder!.CreateBlock("conditional:true");
        var falseBlock = _builder.CreateBlock("conditional:false");
        var join = _builder.CreateBlock("conditional:join");
        var target = _context.Temporary(_context.Type(operation.Type));
        var site = _context.Site(operation);
        _builder.Branch(condition.Continuation, site, condition.Value, trueBlock, falseBlock);
        var first = LowerBodyValue(whenTrue, trueBlock, depth + 1);
        _builder.Assign(first.Continuation, site, target, first.Value);
        _builder.Goto(first.Continuation, site, join);
        var second = LowerBodyValue(whenFalse, falseBlock, depth + 1);
        _builder.Assign(second.Continuation, site, target, second.Value);
        _builder.Goto(second.Continuation, site, join);
        return new(_factory.Variable(target), join, First([first.Classification, second.Classification]));
    }

    private TotalBodyValue Increment(IIncrementOrDecrementOperation operation, IrVarId target, IrBlockId block)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        RepositoryParameterGuard.ThrowIfInvalid(target.IsDefault, nameof(target));
        var old = Capture(operation, new(_factory.Variable(target), block, FrontendSubsetClassification.Exact));
        var rule = IncrementRule(operation, old.Value, old.Continuation);
        if (!rule.Classification.IsExact)
        { return Approximate(operation, block, rule.Classification.Abstention); }
        var next = ApplyRule(operation, rule, old.Continuation);
        var mutation = _builder!.Assign(next.Continuation, _context.Site(operation), target, next.Value);
        _builder.Write(next.Continuation, mutation.Operation, IrWriteRegion.Local);
        return operation.IsPostfix ? new(old.Value, next.Continuation, next.Classification) : next;
    }

    private TotalBodyValue Compound(ICompoundAssignmentOperation operation, IrVarId target, IrBlockId block, int depth,
        IFlowCaptureReferenceOperation? capturedTarget = null)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        RepositoryParameterGuard.ThrowIfInvalid(target.IsDefault, nameof(target));
        if (CSharpOperationSemantics.IsStringAppend(operation))
        { return StringAppend(operation, target, block, depth, capturedTarget); }
        if (operation.OperatorMethod is { } userOperator)
        {
            var called = UserCompound(operation, userOperator, block, depth) ??
                Approximate(operation, block, FrontendAbstention.UnsupportedMutation);
            if (called.Classification.IsExact)
            { StoreLocal(operation, operation.Target, target, called); }
            return called;
        }
        var oldSource = capturedTarget == null ? target : _context.Capture(capturedTarget.Id, capturedTarget.Type);
        var old = Capture(operation, new(_factory.Variable(oldSource), block, FrontendSubsetClassification.Exact));
        var right = LowerBodyValue(operation.Value, old.Continuation, depth + 1);
        if (!right.Classification.IsExact)
        {
            return Approximate(operation, right.Continuation, right.Classification.Abstention);
        }
        var result = IsLocalDelegateUpdate(operation, capturedTarget)
            ? ApplyDelegateUpdate(operation, old.Value, right)
            : ApplyClassifiedRule(operation, CompoundRule(operation, old.Value, right.Value, right.Continuation), right.Continuation);
        if (!result.Classification.IsExact)
        { return result; }
        var mutation = _builder!.Assign(result.Continuation, _context.Site(operation), target, result.Value);
        _builder.Write(result.Continuation, mutation.Operation, IrWriteRegion.Local);
        return result;
    }

    private TotalBodyValue? UserCompound(ICompoundAssignmentOperation operation, IMethodSymbol method, IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        if (operation.IsLifted ||
            operation.InConversion is { Exists: true, IsIdentity: false } ||
            operation.OutConversion is { Exists: true, IsIdentity: false } ||
            method.MethodKind != MethodKind.UserDefinedOperator || !method.IsStatic || method.IsAbstract || method.IsVirtual ||
            ReturnsByRefOrReadonly(method) || method.Parameters.Length != 2 ||
            method.Parameters.Any(static parameter => parameter.RefKind is not (RefKind.None or RefKind.In)) ||
            !SymbolEqualityComparer.Default.Equals(method.Parameters[0].Type, operation.Target.Type) ||
            !SymbolEqualityComparer.Default.Equals(method.Parameters[1].Type, operation.Value.Type) ||
            !SymbolEqualityComparer.Default.Equals(method.ReturnType, operation.Target.Type))
        { return null; }
        return method.DeclaringSyntaxReferences.IsEmpty
            ? MetadataCallee?.Invoke(method) == null
                ? MetadataOperatorCall(operation, method, operation.Target, operation.Value, null, block, depth)
                : null
            : SourceOperator?.Invoke(operation, method, [operation.Target, operation.Value], block, depth);
    }

    private bool IsDelegateUpdate(ICompoundAssignmentOperation operation)
    {
        return AllowOpaqueCalls && RootBody?.Invoke() != false && InConstructionInitializer?.Invoke() != true &&
            operation is
            {
                OperatorKind: BinaryOperatorKind.Add or BinaryOperatorKind.Subtract, OperatorMethod: null,
                IsLifted: false, Type.TypeKind: TypeKind.Delegate
            } && operation.InConversion is not { Exists: true, IsIdentity: false } &&
            operation.OutConversion is not { Exists: true, IsIdentity: false } &&
            SymbolEqualityComparer.Default.Equals(operation.Type, operation.Value.Type);
    }

    private bool IsLocalDelegateUpdate(ICompoundAssignmentOperation operation, IFlowCaptureReferenceOperation? capturedTarget)
    {
        if (!IsDelegateUpdate(operation))
        { return false; }

        var local = capturedTarget == null ? (operation.Target as ILocalReferenceOperation)?.Local
            : _context.StorageCaptureSymbol(capturedTarget.Id) as ILocalSymbol;
        if (local is not { RefKind: RefKind.None } || !SymbolEqualityComparer.Default.Equals(local.ContainingSymbol, _context.Target))
        { return false; }
        var captured = _context.OwnerCapturedStorage(Spend, Calls);
        return !captured.IsDefault && !captured.Contains(local, SymbolEqualityComparer.Default);
    }

    private TotalBodyValue ApplyDelegateUpdate(ICompoundAssignmentOperation operation, IrTerm old, TotalBodyValue right)
    {
        return old.Type == right.Value.Type
            ? UpdateDelegate(operation, old, right.Value, right.Continuation)
            : ApplyClassifiedRule(operation, CompoundRule(operation, old, right.Value, right.Continuation), right.Continuation);
    }

    private TotalBodyValue UpdateDelegate(ICompoundAssignmentOperation operation, IrTerm old, IrTerm right, IrBlockId block)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        if (right is IrNullTerm)
        { return new(old, block, FrontendSubsetClassification.Exact); }

        var add = operation.OperatorKind == BinaryOperatorKind.Add;
        var site = _context.Site(operation);
        var empty = _factory.Null(old.Type);
        var leftNull = _factory.Binary(IrBinaryOperator.Equal, old, empty);
        var rightNull = _factory.Binary(IrBinaryOperator.Equal, right, empty);
        var unchanged = _builder!.CreateBlock("delegate:null");
        var update = _builder.CreateBlock("delegate:update");
        var join = _builder.CreateBlock("delegate:join");
        var result = _context.Temporary(old.Type);
        _builder.Branch(block, site, Or(leftNull, rightNull), unchanged, update);
        _builder.Assign(unchanged, site, result, add ? _factory.Conditional(leftNull, right, old) : old);
        _builder.Goto(unchanged, site, join);

        var display = add ? "delegate-combine" : "delegate-remove";
        var member = _factory.GetOrCreateMemberSnapshot(CompilerIdentityBridge.InternSymbol(_factory, operation.Type!),
            old.Type, display, _factory.BooleanType, true, [old.Type, right.Type]);
        _builder.CallSnapshot(update, _context.OpaqueCallSite(operation, IrOpaqueCallEffects.All, display),
            null, member, null, [old, right]);
        var throws = Unknown(operation, update, _factory.BooleanType);
        var value = Unknown(operation, update, old.Type);
        var combined = add ? _factory.Conditional(_factory.Binary(IrBinaryOperator.Equal, value, empty), old, value) : value;
        var normal = ApplyRule(operation, new TotalScalarRule(combined, [new(IrExceptionKind.Unknown, throws)],
            FrontendSubsetClassification.Exact), update);
        _builder.Assign(normal.Continuation, site, result, normal.Value);
        _builder.Goto(normal.Continuation, site, join);
        return new(_factory.Variable(result), join, FrontendSubsetClassification.Exact);
    }

    private TotalBodyValue Capture(IOperation operation, TotalBodyValue value, OperationId? site = null)
    {
        if (value.Value is IrNullTerm)
        { return value; }
        var target = _context.Temporary(value.Value.Type);
        _builder!.Assign(value.Continuation, site ?? _context.Site(operation), target, value.Value);
        return new(_factory.Variable(target), value.Continuation, value.Classification, value.ConcatenationOperands);
    }

    private bool TryLeaf(IOperation operation, TotalParameterState state, out IrTerm? value)
    {
        if (operation is IBinaryOperation { OperatorKind: BinaryOperatorKind.Divide or BinaryOperatorKind.Remainder } &&
            operation.ConstantValue.HasValue && CSharpOperationSemantics.IsScalar(operation.Type))
        {
            value = CSharpOperationSemantics.Literal(_factory, operation.Type, operation.ConstantValue.Value);
            return true;
        }
        value = operation.ConstantValue.HasValue && CSharpOperationSemantics.IsOpaqueDomain(operation.Type) &&
            !CSharpOperationSemantics.IsPointerType(operation.Type) ? null : operation switch
        {
            ILiteralOperation literal => CSharpOperationSemantics.Literal(_factory, literal.Type, literal.ConstantValue.Value),
            IDefaultValueOperation when _context.KnownScalarType(operation.Type) is { } scalar =>
                CSharpOperationSemantics.Literal(_factory, scalar, null),
            IDefaultValueOperation when _context.SpecializesToNullDefault(operation.Type) =>
                _factory.Null(_context.Type(operation.Type)),
            IDefaultValueOperation when AllowOpaqueCalls && operation.Type?.TypeKind == TypeKind.Dynamic ||
                _context.SupportsNestedVector(operation) =>
                _factory.Null(_context.Type(operation.Type)),
            IConversionOperation when IsDefaultLiteral(operation) &&
                (AllowOpaqueCalls && operation.Type?.TypeKind == TypeKind.Dynamic ||
                    _context.SupportsNestedVector(operation) || _context.SpecializesToNullDefault(operation.Type)) =>
                _factory.Null(_context.Type(operation.Type)),
            IDefaultValueOperation when !CSharpOperationSemantics.IsOpaqueDomain(operation.Type) =>
                CSharpOperationSemantics.Literal(_factory, operation.Type!, null),
            IDefaultValueOperation when CSharpOperationSemantics.IsModeledStruct(operation.Type) ||
                CSharpOperationSemantics.IsPointerType(operation.Type) =>
                _factory.Null(_context.Type(operation.Type)),
            IConversionOperation when CSharpOperationSemantics.IsModeledStruct(operation.Type) && IsDefaultLiteral(operation) =>
                _factory.Null(_context.Type(operation.Type)),
            IConversionOperation conversion when CSharpOperationSemantics.IsPointerType(operation.Type) &&
                conversion is { OperatorMethod: null, IsTryCast: false, Conversion.IsUserDefined: false } &&
                (IsDefaultLiteral(conversion) ||
                    conversion.Operand is ILiteralOperation { ConstantValue: { HasValue: true, Value: null } }) =>
                _factory.Null(_context.Type(operation.Type)),
            IParameterReferenceOperation parameter => _factory.Variable(_context.Variable(parameter.Parameter, state)),
            ILocalReferenceOperation local when local.Local.HasConstantValue => CSharpOperationSemantics.Literal(_factory, local.Type!, local.Local.ConstantValue),
            ILocalReferenceOperation local when local.Local.RefKind == RefKind.None => _factory.Variable(_context.Variable(local.Local)),
            IFlowCaptureReferenceOperation capture => _factory.Variable(_context.Capture(capture.Id, capture.Type)),
            IFieldReferenceOperation field when field.Field.HasConstantValue => CSharpOperationSemantics.Literal(_factory, field.Type!, field.Field.ConstantValue),
            IInstanceReferenceOperation self when IsImplicitThis(self) => _context.ThisValue(state),
            IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.PatternInput } when _patternInput != null => _patternInput,
            _ => null
        };
        return value != null;
    }

    private static bool IsDefaultLiteral(IOperation operation)
    {
        return operation is IConversionOperation { OperatorMethod: null, Operand: IDefaultValueOperation } literal &&
            literal.Language == LanguageNames.CSharp &&
            Microsoft.CodeAnalysis.CSharp.CSharpExtensions.GetConversion(literal).IsDefaultLiteral;
    }

    internal bool TryReferenceArgumentStorage(IOperation variable, out IrVarId target)
    {
        variable = RepositoryParameterGuard.NotNull(variable, nameof(variable));
        target = default;
        var symbol = variable is ILocalReferenceOperation local ? (ISymbol)local.Local : (variable as IParameterReferenceOperation)?.Parameter;
        return symbol != null && (RootClosure == null || !RootClosure.Captures.Contains(symbol, SymbolEqualityComparer.Default)) &&
            TryStorage(variable, out target);
    }

    private bool TryStorage(IOperation operation, out IrVarId target)
    {
        target = operation switch
        {
            IParameterReferenceOperation parameter when _context.HasParameterStorage(parameter.Parameter) => _context.Variable(parameter.Parameter),
            ILocalReferenceOperation local when local.Local.RefKind == RefKind.None => _context.Variable(local.Local),
            _ => default
        };
        return !target.IsDefault;
    }

    private FrontendAbstention Reject(IOperation operation, int depth)
    {
        if (depth >= 256)
        { return FrontendAbstention.ExpressionDepthLimit; }
        if (operation is IParameterReferenceOperation parameter && !_context.ReadsParameter(parameter.Parameter))
        { return FrontendAbstention.UnsupportedOperationKind; }
        if (RoslynVersionCompatibility.CheckDispatch(operation, _context.Compilation) == CompilerSupport.Unsupported)
        { return FrontendAbstention.UnsupportedInvocationShape; }
        var known = CSharpOperationSemantics.Operations.TryGetValue(operation.Kind, out var decision);
        var admission = decision.Admission;
        if (!known || admission == TotalOperationAdmission.Invalid)
        { return known ? FrontendAbstention.InvalidOperation : FrontendAbstention.UnknownOperationKind; }
        if (admission == TotalOperationAdmission.Incomplete)
        {
            if ((operation is not IPropertyReferenceOperation property || !CSharpOperationSemantics.IsLength(property) &&
                    !(property is { Instance: { } owner, Arguments.Length: 0 } &&
                        CSharpOperationSemantics.GetterField(property.Property, CSharpOperationSemantics.IsBaseAccess(owner)) is { } backing &&
                        FieldMember(backing) != null)) &&
                (operation is not IInstanceReferenceOperation self ||
                    !(IsImplicitThis(self) && _context.ThisValue() != null || self.ReferenceKind == InstanceReferenceKind.PatternInput && _patternInput != null)))
            { return FrontendAbstention.UnsupportedOperationKind; }
        }
        if (operation.ConstantValue is { HasValue: true, Value: string text } && !Utf16WellFormedness.IsWellFormed(text))
        { return FrontendAbstention.UnsupportedOperationKind; }
        var type = operation is ISimpleAssignmentOperation { Type: null } untyped ? untyped.Target.Type : operation.Type;
        return CSharpOperationSemantics.IsValueDomain(type) ||
            operation is IParameterReferenceOperation input && _context.IsAdmittedArrayParameter(input.Parameter) ||
            operation is ISimpleAssignmentOperation { IsRef: false, Target: IParameterReferenceOperation arrayTarget } &&
                _context.IsWritableArrayReference(arrayTarget.Parameter) ||
            operation is IFieldReferenceOperation field &&
                (CSharpOperationSemantics.IsNestedVectorField(field.Field) ||
                    field.Field.IsStatic && !field.Field.IsVolatile &&
                    CSharpOperationSemantics.HasIndependentFieldStorage(field.Field) &&
                    CSharpOperationSemantics.IsNestedVector(field.Field.Type)) ||
            operation is ILocalReferenceOperation local &&
                (CSharpOperationSemantics.IsJaggedPatternLocal(local.Local) || CSharpOperationSemantics.IsNestedVectorLocal(local.Local) ||
                    CSharpOperationSemantics.IsMixedArrayLocal(local.Local)) ||
            operation is ISimpleAssignmentOperation { IsRef: false, Target: ILocalReferenceOperation declaration } &&
                (CSharpOperationSemantics.IsNestedVectorLocal(declaration.Local) || CSharpOperationSemantics.IsMixedArrayLocal(declaration.Local)) ||
            operation is ISimpleAssignmentOperation { IsRef: false, Target: IFieldReferenceOperation or IPropertyReferenceOperation or IArrayElementReferenceOperation } &&
                CSharpOperationSemantics.IsNestedVector(type) ||
            operation is ISimpleAssignmentOperation { IsRef: false, Target: IParameterReferenceOperation nestedParameter } &&
                CSharpOperationSemantics.IsJaggedArrayInput(nestedParameter.Parameter) ||
            operation is IFlowCaptureReferenceOperation && _context.SupportsArray(operation) ||
            operation is IConversionOperation { OperatorMethod: null, IsTryCast: false, Conversion.IsIdentity: true } &&
                _context.AcceptsAdmittedArray(type) ||
            (operation is IDefaultValueOperation || IsDefaultLiteral(operation)) &&
                (AllowOpaqueCalls && type?.TypeKind == TypeKind.Dynamic || _context.SupportsNestedVector(operation)) ||
            (CSharpOperationSemantics.IsNestedVector(type) || CSharpOperationSemantics.IsMixedArrayType(type)) &&
                operation is IArrayElementReferenceOperation or ISimpleAssignmentOperation { IsRef: false, Target: IArrayElementReferenceOperation } ||
            CSharpOperationSemantics.IsJaggedResultExpression(operation) && CSharpOperationSemantics.HasJaggedReturn(_context.Target) ||
            operation is IParameterReferenceOperation { Parameter: { RefKind: RefKind.None, Type.TypeKind: TypeKind.Dynamic } } ||
            operation is ISimpleAssignmentOperation { IsRef: false, Target: IParameterReferenceOperation { Parameter: { RefKind: RefKind.None, Type.TypeKind: TypeKind.Dynamic } } } ||
            operation is IParameterReferenceOperation output && _context.IsDynamicOutput(output.Parameter) ||
            operation is ISimpleAssignmentOperation { IsRef: false, Target: IParameterReferenceOperation target } &&
                _context.IsDynamicOutput(target.Parameter) ||
            AllowOpaqueCalls && operation is IFlowCaptureReferenceOperation { Type.TypeKind: TypeKind.Dynamic } capture &&
                !_context.IsStoreTargetCapture(capture.Id) ||
            type?.TypeKind == TypeKind.Dynamic && AllowOpaqueCalls &&
                operation is ILocalReferenceOperation { Local.RefKind: RefKind.None } or
                    IFlowCaptureReferenceOperation or
                    IArrayElementReferenceOperation or
                    ISimpleAssignmentOperation { IsRef: false, Target: IFieldReferenceOperation } or
                    ISimpleAssignmentOperation { IsRef: false, Target: ILocalReferenceOperation { Local.RefKind: RefKind.None } } or
                    ISimpleAssignmentOperation { IsRef: false, Target: IArrayElementReferenceOperation } or
                    ISimpleAssignmentOperation { IsRef: false, Target: IFlowCaptureReferenceOperation } or
                    ISimpleAssignmentOperation { IsRef: false, Target: IDiscardOperation } or
                    IConditionalOperation or
                    IDefaultValueOperation or
                    IFieldReferenceOperation { Field.HasConstantValue: true, ConstantValue: { HasValue: true, Value: null } } ||
            operation is ILiteralOperation { ConstantValue.HasValue: true, ConstantValue.Value: null }
            ? FrontendAbstention.None : FrontendAbstention.UnsupportedType;
    }

    private GuardedExpression Failed(IOperation operation, FrontendAbstention reason)
    {
        return new(Default(operation.Type), _factory.Boolean(false), FrontendSubsetClassification.Abstain(reason));
    }
    private GuardedExpression Exact(IrTerm value)
    {
        return new(value, _factory.Boolean(true), FrontendSubsetClassification.Exact);
    }
    private TotalBodyValue Approximate(IOperation operation, IrBlockId block, FrontendAbstention reason)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        _context.ApproximationObserver?.Invoke(operation);
        var target = _context.Temporary(_context.Type(operation.Type));
        _builder!.Havoc(block, _context.Site(operation), IrHavocKind.Variables, IrHavocOrigin.Approximation, target);
        return new(_factory.Variable(target), block, FrontendSubsetClassification.Abstain(reason));
    }
    private IrTerm? BuiltInPattern(IPatternOperation pattern, ITypeSymbol input, IrTerm value, int depth, IrBlockId? block = null)
    {
        Spend?.Invoke();
        if (depth >= 256 || !SymbolEqualityComparer.Default.Equals(pattern.InputType, input) ||
            !SymbolEqualityComparer.Default.Equals(pattern.NarrowedType, input))
        { return null; }

        if (pattern is IDiscardPatternOperation)
        { return _factory.Boolean(true); }

        if ((CSharpOperationSemantics.IsReferenceDomain(input) || CSharpOperationSemantics.IsAdmittedArray(input) ||
                CSharpOperationSemantics.IsMixedArrayType(input) || input.TypeKind == TypeKind.Dynamic ||
                CSharpOperationSemantics.IsPointerType(input)) &&
            pattern is IConstantPatternOperation { Value.ConstantValue: { HasValue: true, Value: null } })
        { return _factory.Binary(IrBinaryOperator.Equal, value, _factory.Null(value.Type)); }

        if (input.SpecialType == SpecialType.System_String &&
            pattern is IConstantPatternOperation { Value.ConstantValue: { HasValue: true, Value: string text } } &&
            Utf16WellFormedness.IsWellFormed(text) && _factory.GetTypeInfo(value.Type).Kind == IrTypeKind.String)
        { return _factory.Binary(IrBinaryOperator.StringEquals, value, CSharpOperationSemantics.Literal(_factory, input, text)); }

        if (block is { } current && input.SpecialType == SpecialType.System_String && value.Type == _factory.StringType &&
            pattern is IListPatternOperation
            {
                LengthSymbol: IPropertySymbol
                {
                    IsStatic: false, MetadataName: "Length", Parameters.Length: 0,
                    ContainingType.SpecialType: SpecialType.System_String, Type.SpecialType: SpecialType.System_Int32
                }
            } list && (list.DeclaredSymbol == null || list is
            {
                Parent: IIsPatternOperation, DeclaredSymbol: ILocalSymbol { Type.SpecialType: SpecialType.System_String }
            }))
        { return StringListPattern(list, value, current, depth); }

        if (block is { } arrayBlock && input is IArrayTypeSymbol
            {
                IsSZArray: true,
                ElementType.SpecialType: SpecialType.System_Int32 or SpecialType.System_Char or SpecialType.System_Boolean
            } array &&
            pattern is IListPatternOperation arrayList &&
            (arrayList.DeclaredSymbol == null || arrayList is { Parent: IIsPatternOperation, DeclaredSymbol: ILocalSymbol }) &&
            _factory.GetTypeInfo(value.Type).ElementType == _context.Type(array.ElementType))
        { return ScalarArrayListPattern(arrayList, array.ElementType, value, arrayBlock, depth); }

        if (pattern is IConstantPatternOperation constant &&
            CSharpOperationSemantics.IsScalar(input) &&
            CSharpOperationSemantics.ScalarPatternConstant(_factory, constant.Value, input, value.Type) is { } literal)
        { return _factory.Binary(IrBinaryOperator.Equal, value, literal); }

        if (pattern is IRelationalPatternOperation relational &&
            CSharpOperationSemantics.IsScalar(input) &&
            relational.OperatorKind is BinaryOperatorKind.LessThan or BinaryOperatorKind.LessThanOrEqual or
                BinaryOperatorKind.GreaterThan or BinaryOperatorKind.GreaterThanOrEqual &&
            input.SpecialType != SpecialType.System_Boolean &&
            CSharpOperationSemantics.ScalarPatternConstant(_factory, relational.Value, input, value.Type) is { } bound &&
            CSharpOperationSemantics.TryBinary(relational.OperatorKind, out var comparison))
        { return _factory.Binary(comparison, value, bound); }

        if (pattern is INegatedPatternOperation negated)
        {
            var inner = BuiltInPattern(negated.Pattern, input, value, depth + 1, block);
            return inner is null ? null : Not(inner);
        }

        if (pattern is IBinaryPatternOperation { OperatorKind: BinaryOperatorKind.And or BinaryOperatorKind.Or } binary)
        {
            var left = BuiltInPattern(binary.LeftPattern, input, value, depth + 1, block);
            if (left is null)
            { return null; }
            var right = BuiltInPattern(binary.RightPattern, input, value, depth + 1, block);
            if (right is null)
            { return null; }
            return binary.OperatorKind == BinaryOperatorKind.And ? And(left, right) : Or(left, right);
        }

        return null;
    }

    private IrTerm? ScalarArrayListPattern(IListPatternOperation list, ITypeSymbol elementType, IrTerm value, IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        var slice = -1;
        for (var index = 0; index < list.Patterns.Length; index++)
        {
            Spend?.Invoke();
            if (list.Patterns[index] is not ISlicePatternOperation part)
            { continue; }
            if (part.Pattern != null || slice >= 0)
            { return null; }
            slice = index;
        }
        var count = list.Patterns.Length - (slice < 0 ? 0 : 1);
        var nonNull = _factory.Binary(IrBinaryOperator.NotEqual, value, _factory.Null(value.Type));
        var length = _factory.Length(value);
        var enough = _factory.Binary(slice < 0 ? IrBinaryOperator.Equal : IrBinaryOperator.GreaterThanOrEqual,
            length, _factory.Integer(count));
        var matches = And(nonNull, enough);
        List<(IOperation Item, ILocalSymbol Local, IrTerm Element)>? bindings = null;
        for (var index = 0; index < list.Patterns.Length; index++)
        {
            var item = list.Patterns[index];
            if (item is IDiscardPatternOperation or ISlicePatternOperation)
            { continue; }
            var position = slice < 0 || index < slice
                ? _factory.Integer(index)
                : _factory.Binary(IrBinaryOperator.Subtract, length, _factory.Integer(list.Patterns.Length - index));
            var element = ApproximateElementReads
                ? Unknown(item, block, _context.Type(elementType))
                : _factory.SequenceAccess(value, position);
            if (list.Parent is IIsPatternOperation &&
                item is IDeclarationPatternOperation { DeclaredSymbol: ILocalSymbol local } &&
                SymbolEqualityComparer.Default.Equals(local.Type, elementType))
            {
                bindings ??= [];
                bindings.Add((item, local, element));
                continue;
            }
            var test = BuiltInPattern(item, elementType, element, depth + 1);
            if (test == null)
            { return null; }
            matches = And(matches, test);
        }
        if (bindings != null)
        {
            foreach (var (item, local, element) in bindings)
            { BindPatternLocal(item, local, _factory.Conditional(matches, element, Default(elementType)), block); }
        }
        return matches;
    }

    private IrTerm? StringListPattern(IListPatternOperation list, IrTerm value, IrBlockId block, int depth,
        ISlicePatternOperation? boundSlice = null)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        var slice = false;
        var testsCharacters = false;
        List<(IOperation Item, ILocalSymbol Local)>? bindings = null;
        foreach (var item in list.Patterns)
        {
            Spend?.Invoke();
            switch (item)
            {
                case IDiscardPatternOperation:
                    break;
                case ISlicePatternOperation part when !slice && (part.Pattern == null || part == boundSlice):
                    slice = true;
                    break;
                case IDeclarationPatternOperation { DeclaredSymbol: ILocalSymbol { Type.SpecialType: SpecialType.System_Char } local }
                    when boundSlice == null && list.Parent is IIsPatternOperation &&
                    list.IndexerSymbol is IPropertySymbol chars && CSharpOperationSemantics.IsStringCharsIndexer(chars):
                    bindings ??= [];
                    bindings.Add((item, local));
                    break;
                case var character when IsCharacterListTest(character, depth + 1) &&
                    list.IndexerSymbol is IPropertySymbol indexer && CSharpOperationSemantics.IsStringCharsIndexer(indexer):
                    testsCharacters = true;
                    break;
                default:
                    return null;
            }
        }
        var count = list.Patterns.Length - (slice ? 1 : 0);
        var nonNull = _factory.Binary(IrBinaryOperator.NotEqual, value, _factory.Null(value.Type));
        var length = _factory.Binary(slice ? IrBinaryOperator.GreaterThanOrEqual : IrBinaryOperator.Equal,
            _factory.Length(value), _factory.Integer(count));
        var matches = And(nonNull, length);
        if (testsCharacters && boundSlice == null)
        { matches = And(matches, Unknown(list, block, _factory.BooleanType)); }
        if (bindings != null)
        {
            foreach (var (item, local) in bindings)
            {
                var character = Unknown(item, block, _context.Type(local.Type));
                BindPatternLocal(item, local, _factory.Conditional(matches, character, Default(local.Type)), block);
            }
        }
        return matches;
    }

    private bool IsCharacterListTest(IPatternOperation pattern, int depth)
    {
        Spend?.Invoke();
        return depth < 256 && (pattern is IConstantPatternOperation { Value.ConstantValue: { HasValue: true, Value: char } } ||
            pattern is IRelationalPatternOperation
            {
                OperatorKind: BinaryOperatorKind.LessThan or BinaryOperatorKind.LessThanOrEqual or
                    BinaryOperatorKind.GreaterThan or BinaryOperatorKind.GreaterThanOrEqual,
                Value.ConstantValue: { HasValue: true, Value: char }
            } ||
            pattern is INegatedPatternOperation negated && IsCharacterListTest(negated.Pattern, depth + 1) ||
            pattern is IBinaryPatternOperation { OperatorKind: BinaryOperatorKind.And or BinaryOperatorKind.Or } binary &&
            IsCharacterListTest(binary.LeftPattern, depth + 1) && IsCharacterListTest(binary.RightPattern, depth + 1));
    }

    internal static bool? NullPatternPolarity(IPatternOperation pattern)
    {
        return pattern switch
        {
            IConstantPatternOperation { Value.ConstantValue: { HasValue: true, Value: null } } => true,
            INegatedPatternOperation { Pattern: IConstantPatternOperation { Value.ConstantValue: { HasValue: true, Value: null } } } => false,
            _ => null
        };
    }

    private IrTerm Default(ITypeSymbol? type)
    {
        return CSharpOperationSemantics.IsValueDomain(type) && !CSharpOperationSemantics.IsOpaqueDomain(type)
            ? CSharpOperationSemantics.Literal(_factory, type, null) : _factory.Boolean(false);
    }
    private IrTerm And(IrTerm first, IrTerm second)
    {
        return _factory.Binary(IrBinaryOperator.AndAlso, first, second);
    }
    private IrTerm Or(IrTerm first, IrTerm second)
    {
        return _factory.Binary(IrBinaryOperator.OrElse, first, second);
    }
    private IrTerm Not(IrTerm value)
    {
        return _factory.Unary(IrUnaryOperator.Not, value);
    }
    private static FrontendSubsetClassification First(ImmutableArray<FrontendSubsetClassification> classifications)
    {
        RepositoryParameterGuard.RequireInitialized(classifications.IsDefault, nameof(classifications), "Array must be initialized.");
        return classifications.FirstOrDefault(value => !value.IsExact).Decision == FrontendSubsetDecision.ClosedAbstention
            ? classifications.First(value => !value.IsExact) : FrontendSubsetClassification.Exact;
    }
}
