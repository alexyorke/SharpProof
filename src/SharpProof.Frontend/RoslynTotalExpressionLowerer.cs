using System.Runtime.CompilerServices;

namespace SharpProof.Frontend;

internal readonly struct TotalBodyValue(IrTerm value, IrBlockId continuation,
    FrontendSubsetClassification classification /* SPINT001: all values valid - every classification, including default Exact, is valid */, ImmutableArray<IrTerm> /* SPINT001: all values valid - default denotes absent optional inputs and is handled downstream */ concatenationOperands = default)
{
    internal IrTerm Value { get; } = (value ?? throw new System.ArgumentNullException(nameof(value)));
    internal IrBlockId Continuation { get; } = (continuation.IsDefault ? throw new System.ArgumentOutOfRangeException(nameof(continuation)) : continuation);
    internal FrontendSubsetClassification Classification { get; } = classification;
    internal ImmutableArray<IrTerm> ConcatenationOperands { get; } = concatenationOperands;
}

// Pure clauses compose safety; body evaluation emits the same local faults as
// ordered edges, materializing operands before later source effects.
internal sealed partial class RoslynTotalExpressionLowerer(TotalLoweringContext context,
    IrProgramBuilder? builder = null, IrBlockId /* SPINT001: all values valid - default means no exceptional exit in pure lowering */ exceptionalExit = default)
{
    private readonly TotalLoweringContext _context = ArgumentNullGuard.NotNull(context, nameof(context));
    private readonly IrFactory _factory = context.Factory;
    private readonly IrProgramBuilder? _builder = builder;
    private readonly IrBlockId _exceptionalExit = exceptionalExit;
    internal Func<IInvocationOperation, TotalParameterState, GuardedExpression?>? Intrinsic { get; init; }
    internal Func<IrExceptionKind, OperationId, IrBlockId>? ExceptionTarget { get; init; }
    internal Action? Spend { get; init; }
    internal TotalSourceCallSession? Calls { get; init; }

    // The owned Array.Empty model for an empty collection expression of the element type, as the session gives
    // an empty params array. A lowerer of regions holds it without holding the session.
    internal Func<ITypeSymbol, (IMethodSymbol Method, TotalScalarCallModel Model)?>? PrepareEmptyArray { get; init; }
    internal Func<IInvocationOperation, IrBlockId, int, TotalBodyValue?>? SourceCall { get; init; }
    // Whether a type's initializer can run with no effect a body can observe.
    internal Func<INamedTypeSymbol, bool>? TypeInitializationFree { get; init; }
    // Explicit static constructor of another type (no beforefieldinit) that a
    // static access may run as an unknown call at the access site.
    internal Func<INamedTypeSymbol, IMethodSymbol?>? UnknownStaticInitializer { get; init; }
    // Only the verifier checks a witness by replaying the reference casts of a
    // sequence widened to an interface or array base class.
    internal bool AdmitsArrayWidening { get; init; } = true;

    // Whether the body being lowered is the one being verified, rather than a
    // callee expanded into it. A shape admitted only there leaves every callee
    // as it was, an unknown call, and costs no lowering of its own.
    internal Func<bool>? RootBody { get; init; }

    // Whether the value being lowered is an initializer of a class the body
    // constructs, which is that class's code and not the body's.
    internal Func<bool>? InConstructionInitializer { get; init; }

    // Whether a constructor declared here may run as an unknown call for `[]`.
    internal Func<IMethodSymbol, bool>? SourceCollectionConstruction { get; init; }

    // Direct anonymous-body analysis checks effects only. Returning or
    // enumerating a fresh array preserves its identity and ordered stores.
    private bool CanWidenArray(IConversionOperation upcast)
    {
        // A compiler-generated enumerator can introduce a loop into a
        // replayable caller. Keep it out of inlined frames.
        var enumerator = upcast.Parent is IInvocationOperation { IsImplicit: true, TargetMethod.Name: "GetEnumerator" };
        if (AdmitsArrayWidening)
        { return !enumerator || _context.AdmitsUnknownInitializerCalls; }
        return _context.AdmitsAnonymousFunction && _context.Target.MethodKind == MethodKind.AnonymousFunction &&
            RootBody?.Invoke() == true && InConstructionInitializer?.Invoke() != true &&
            upcast.Operand is IArrayCreationOperation creation &&
            (enumerator
                ? upcast.Type?.SpecialType == SpecialType.System_Collections_IEnumerable &&
                    creation.Syntax.Parent is Microsoft.CodeAnalysis.CSharp.Syntax.ForEachStatementSyntax &&
                    creation.Type is IArrayTypeSymbol array && CSharpOperationSemantics.IsScalar(array.ElementType) &&
                    CSharpOperationSemantics.IsSupportedElementwiseArrayInitializer(creation)
                : upcast.Type is INamedTypeSymbol target && IsDirectArrayReturn(creation, target));
    }

    // The array itself is the returned object. Preserve its identity and
    // ordered writes for direct enumerable and read-only list returns.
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
        // A direct selector can expose the fresh array through its own
        // element type. Keep covariance and other interface views closed.
        return (target.OriginalDefinition.SpecialType == SpecialType.System_Collections_Generic_IEnumerable_T ||
                target.OriginalDefinition.SpecialType == SpecialType.System_Collections_Generic_IReadOnlyList_T &&
                    target.TypeArguments[0].SpecialType == SpecialType.System_String) &&
            creation.Type is IArrayTypeSymbol { ElementType.TypeKind: TypeKind.Class or TypeKind.Interface } array &&
            SymbolEqualityComparer.Default.Equals(array.ElementType, target.TypeArguments[0]) &&
            CSharpOperationSemantics.IsSupportedReferenceArrayInitializer(creation);
    }

    // A fresh outer vector returned as IEnumerable exposes its identity but
    // does not require nested array reads or a jagged local.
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

    // Whether an array of reference elements is lowered. Only the body being
    // verified holds one, so every callee with one stays an unknown call, and
    // so does a class the body constructs when its initializer holds one. An
    // array handed to a call keeps the handling the call gave it before.
    private bool AdmitReferenceArray(IOperation array)
    {
        if (RootBody?.Invoke() == false || InConstructionInitializer?.Invoke() == true)
        { return false; }
        var parent = array.Parent;
        while (parent is IConversionOperation)
        { parent = parent.Parent; }
        return parent is not IArgumentOperation;
    }

    // A user-defined operator declared in source, called with its operands.
    internal Func<IOperation, IMethodSymbol, ImmutableArray<IOperation>, IrBlockId, int, TotalBodyValue?>? SourceOperator { get; init; }

    // The value a static holds once its type's initialization, run at
    // analysis time, has finished; null when it has not, or when the code
    // being lowered may run during that initialization.
    internal Func<IFieldSymbol, InitializedValue?>? InitializedStatic { get; init; }

    // Whether a static holds an object no code can change, set by its type's
    // admitted initializer.
    internal Func<IFieldSymbol, bool>? ImmutableStatic { get; init; }

    internal Func<IPropertyReferenceOperation, IrBlockId, int, TotalBodyValue?>? SourceGetter { get; init; }
    internal Func<IObjectCreationOperation, IrBlockId, int, TotalBodyValue?>? SourceConstruction { get; init; }
    internal Func<IOperation, IPropertyReferenceOperation, IOperation, IrBlockId, int, TotalBodyValue?>? SourceSetter { get; init; }

    // A constructor whose body only reads and writes its own fields initializes
    // an object no caller can observe yet.
    internal bool FreshReceiver { get; init; }

    // Shadow skeletons record call edges only; they never take opaque calls.
    internal bool AllowObjectWidening { get; init; }
    internal bool AllowOpaqueCalls { get; init; }
    internal bool ShadowCallSkeleton { get; init; }
    internal RootParameterClosurePlan? RootClosure { get; init; }
    internal IrTerm? RootClosureFrame { get; init; }
    internal ImmutableArray<IrMemberId> RootClosureFields { get; init; } = [];

    // Element reads are approximations when the program also writes elements
    // or calls opaque code; otherwise a read is a pure function of the array.
    internal bool ApproximateElementReads { get; init; }
    internal bool PinElementReads { get; init; }
    internal Func<IMethodSymbol, bool>? DelegateBinding { get; init; }

    // An API specification narrows what an opaque call may do.
    internal Func<IMethodSymbol, IrOpaqueCallEffects?>? OpaqueEffects { get; init; }

    // A nondispatched callee in another assembly: the contract-only frame of
    // its checked clauses, and the recorder of those clauses at one call.
    internal Func<IMethodSymbol, TotalLoweringContext?>? MetadataCallee { get; init; }
    // Whether a source method has no precondition a call would have to check.
    internal Func<IMethodSymbol, TotalLoweringContext, bool>? HasNoPreconditions { get; init; }
    // The caller variable each ref or out argument of a call writes to (none
    // for a discard), when every one is a local or parameter of the caller
    // passed once outside every try region; null otherwise.
    internal Func<ImmutableArray<IArgumentOperation>, ImmutableArray<(int Ordinal, IrVarId? Local)>?>? OutArgumentStorage { get; init; }
    // How a member that takes arguments reads its receiver once they ran: from
    // Variable, or, when Unchanged, as read before them. Otherwise unknown.
    internal Func<IInvocationOperation, (IOperation? Variable, bool Unchanged)>? ReceiverAfterArguments { get; init; }
    internal Action<IOperation, TotalLoweringContext, ImmutableArray<IrTerm>, IrBlockId>? MetadataPreconditions { get; init; }

    // `this` (or `base`) of a reference-type instance member is never null.
    // The property an assignment stores to: its target, or the property a
    // captured target names.
    private IPropertyReferenceOperation? StoredProperty(ISimpleAssignmentOperation assignment)
    { return assignment.Target as IPropertyReferenceOperation ?? _context.CapturedProperty(assignment.Target); }

    internal bool IsImplicitThis(IOperation? instance)
    {
        return (instance is IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance } ||
                instance is IFlowCaptureReferenceOperation capture && _context.IsThisCapture(capture.Id)) &&
            !_context.Target.IsStatic &&
            (_context.Target.ContainingType.IsReferenceType || CSharpOperationSemantics.IsModeledStruct(_context.Target.ContainingType));
    }

    // A clause's read of a modeled field: through `this` once it is modeled,
    // else through a receiver that must not be null.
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
        if (CSharpOperationSemantics.IsModeledStruct(owner.Type))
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

    // An instance call checks its receiver after evaluating the arguments.
    internal IrBlockId CheckReceiver(IOperation operation, IrTerm receiver, IrBlockId block)
    { operation = RepositoryParameterGuard.NotNull(operation, nameof(operation)); receiver = RepositoryParameterGuard.NotNull(receiver, nameof(receiver)); RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block)); return ApplyRule(operation, CSharpOperationSemantics.FieldRead(_factory, _factory.Boolean(true), receiver), block).Continuation; }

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
            // A getter that returns a field reads that field.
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
            // A clause only describes the concatenated string; it allocates
            // nothing at run time.
            case IBinaryOperation concatenation when CSharpOperationSemantics.IsStringConcatenation(concatenation):
                {
                    var left = LowerClause(concatenation.LeftOperand, state, depth + 1);
                    var right = LowerClause(concatenation.RightOperand, state, depth + 1);
                    var classification = First([left.Classification, right.Classification]);
                    if (!classification.IsExact)
                    { return Failed(operation, classification.Abstention); }
                    // Like an emitted concatenation, dropping a constant empty
                    // operand keeps the other reference when it is non-null.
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

    // The receiver or index of a store whose target Roslyn captured before the
    // right-hand side branches. The store reads the pinned value.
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
        if (CSharpOperationSemantics.IsIntercepted(operation, _context.Compilation))
        { return Approximate(operation, block, FrontendAbstention.UnsupportedInvocationShape); }

        // Keep the temporaries for specialized cases off the recursive path
        // through ordinary operands. Each group must finish before the next
        // starts, in the same order as the lowering rules.
        return TryLowerCreationAndCollection(operation, block, depth)
            ?? TryLowerConversionAndCall(operation, block, depth)
            ?? TryLowerPropertyAndElement(operation, block, depth)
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
                arrayCreation is { Initializer: null, DimensionSizes.Length: 1 } &&
                arrayCreation.DimensionSizes[0].Type?.SpecialType == SpecialType.System_Int32 &&
                SymbolEqualityComparer.Default.Equals(arrayCreation.Type, _context.Target.ReturnType) &&
                CSharpOperationSemantics.HasFreshJaggedReturn(_context.Target)))
        { return LowerArrayCreation(operation, arrayCreation, block, depth); }
        if (depth < 256 && operation is IArrayCreationOperation initializedMatrix &&
            CSharpOperationSemantics.IsSupportedRectangularArrayInitializer(initializedMatrix))
        { return LowerRectangularArrayInitializer(initializedMatrix, block, depth); }
        if (depth < 256 && operation is IArrayCreationOperation
            {
                Type: IArrayTypeSymbol { Rank: > 1 } matrix, Initializer: null
            } rectangular && rectangular.DimensionSizes.Length == matrix.Rank && CSharpOperationSemantics.IsReferenceDomain(matrix) &&
            CSharpOperationSemantics.TryGetRectangularArrayElementWidth(matrix.ElementType, out var bytesPerElement) &&
            rectangular.DimensionSizes.All(static size => size.Type?.SpecialType == SpecialType.System_Int32))
        { return LowerRectangularArrayCreation(rectangular, block, depth, bytesPerElement); }
        if (depth < 256 && operation is IArrayCreationOperation elementwiseCreation &&
            CSharpOperationSemantics.IsSupportedElementwiseArrayInitializer(elementwiseCreation))
        {
            // The dimension is a constant equal to the element count. Lowering
            // it keeps the expression depth limit on what it was written as.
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
        // An implicit parameterless struct `new S()` emits only `initobj S`.
        if (depth < 256 && AllowOpaqueCalls && operation is IObjectCreationOperation defaultStruct &&
            CSharpOperationSemantics.IsImplicitDefaultStructCreation(defaultStruct))
        {
            var value = _context.Temporary(_context.Type(defaultStruct.Type));
            _builder!.Havoc(block, _context.Site(operation), IrHavocKind.Variables, IrHavocOrigin.Approximation, value);
            return new(_factory.Variable(value), block, FrontendSubsetClassification.Exact);
        }
        // A target-typed `new(arguments)` converts the struct it creates to its own type.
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
        if (depth < 256 && operation is IObjectCreationOperation exceptionCreation &&
            CSharpOperationSemantics.IsCoreExceptionCreation(exceptionCreation))
        { return LowerExceptionCreation(operation, exceptionCreation, block, depth); }
        if (depth < 256 && operation is IDelegateCreationOperation capturedDelegate && RootClosure?.Matches(capturedDelegate) == true)
        {
            // The root plan permits no earlier delegate-creating prelude, so
            // its frame is first exposed by this immediately returned value.
            if (_context.OwnerCapturedStorage(Spend, Calls).IsDefault)
            { return Approximate(operation, block, FrontendAbstention.UnsupportedOperationKind); }
            return RootClosureFrame is { } frame ? AllocateCapturedDelegate(operation, frame, block) : AllocateValue(operation, block);
        }
        if (depth < 256 && operation is IDelegateCreationOperation lambdaCreation &&
            AnonymousFunctionCreation.Captures(lambdaCreation, _context.Compilation, default, out var newShape, out var writesCaptures, out var unreadWrites) is { } captures)
        {
            var storage = _context.OwnerCapturedStorage(Spend, Calls);
            // A delegate that captures nothing has no closure frame, so the
            // reference-storage rules, which guard frames a capturing delegate
            // can expose, do not bear on it. An incomplete inventory still
            // refuses every conversion, as it does for capturing delegates.
            // Otherwise every captured cell the owner reads once it is exposed
            // is forgotten after a write, or the conversion is refused. A
            // lambda write that cannot rely on scalar forgetting requires the
            // owner never to touch the written variable after exposure.
            if (storage.IsDefault ||
                !unreadWrites.IsEmpty && !_context.StorageUnreadAfterExposure(unreadWrites, storage, Spend) ||
                captures && !AdmitsCapturedStorage(storage) && !_context.ForgetsCapturedReferences &&
                !_context.ReferenceStorageUnreadAfterExposure(storage, Spend) &&
                (writesCaptures || newShape || !AnonymousFunctionCreation.IsUnexposedImmediateReturn(lambdaCreation, _context.Target, Spend, default)))
            { return Approximate(operation, block, FrontendAbstention.UnsupportedOperationKind); }
            return LowerAnonymousFunctionCreation(operation, lambdaCreation, captures, block);
        }
        // A non-static local function converted to a delegate. Its captures
        // follow the lambda rules, limited to storage the owner can forget.
        if (depth < 256 && operation is IDelegateCreationOperation localGroup && _context.CaptureOwner == null &&
            AnonymousFunctionCreation.LocalFunctionGroupCaptures(localGroup, _context.Target, _context.Compilation,
                () => Spend?.Invoke(), default) is { } localCaptures)
        {
            var storage = _context.OwnerCapturedStorage(Spend, Calls);
            return storage.IsDefault || localCaptures && !AdmitsCapturedStorage(storage)
                ? Approximate(operation, block, FrontendAbstention.UnsupportedOperationKind)
                : LowerAnonymousFunctionCreation(operation, localGroup, localCaptures, block, "method-group");
        }
        if (depth < 256 && (AllowOpaqueCalls || ShadowCallSkeleton) && operation is IConversionOperation tree &&
            AnonymousFunctionCreation.Captures(tree, _context.Compilation, default) is { } treeCaptures)
        {
            var storage = _context.OwnerCapturedStorage(Spend, Calls);
            if (storage.IsDefault || treeCaptures && !AdmitsCapturedStorage(storage) && !_context.ForgetsCapturedReferences &&
                !_context.ReferenceStorageUnreadAfterExposure(storage, Spend))
            { return Approximate(operation, block, FrontendAbstention.UnsupportedOperationKind); }
            return LowerExpressionTree(tree, block);
        }
        if (depth < 256 && operation is IDelegateCreationOperation extensionGroup &&
            CSharpOperationSemantics.ClosedExtensionReceiver(extensionGroup, _context.Compilation) is { } extensionReceiver &&
            DelegateBinding?.Invoke(((IMethodReferenceOperation)extensionGroup.Target).Method) == true)
        {
            var receiver = LowerBodyValue(extensionReceiver, block, depth + 1);
            if (!receiver.Classification.IsExact)
            { return Approximate(operation, receiver.Continuation, receiver.Classification.Abstention); }
            // The first argument of a static method can be null. Erasing
            // the delegate still leaves evaluation of that argument.
            return CSharpOperationSemantics.DelegateValueIsErased(extensionGroup, _context.Compilation)
                ? new(_factory.Null(_context.Type(operation.Type)), receiver.Continuation, receiver.Classification)
                : AllocateCapturedDelegate(operation, receiver.Value, receiver.Continuation);
        }
        if (depth < 256 && operation is IDelegateCreationOperation delegateCreation &&
            (CSharpOperationSemantics.IsExplicitDelegateCreation(delegateCreation) ||
                CSharpOperationSemantics.IsInstanceMethodGroupConversion(delegateCreation) ||
                CSharpOperationSemantics.IsDispatchedMethodGroupConversion(delegateCreation)))
        { return LowerExplicitDelegateCreation(operation, delegateCreation, block, depth); }
        // A static method group or static local function. Its type's
        // initializer, if any, must be one that the caller admits for a static
        // read; otherwise, or for a static abstract/virtual interface member,
        // when unknown calls are admitted, creating the delegate is an unknown
        // call that may run type initialization.
        if (depth < 256 && operation is IDelegateCreationOperation methodGroup &&
            CSharpOperationSemantics.IsStaticMethodGroupConversion(methodGroup) &&
            ((IMethodReferenceOperation)methodGroup.Target).Method is var groupMethod &&
            groupMethod.ContainingType is var groupOwner)
        {
            if (!groupMethod.IsAbstract && !groupMethod.IsVirtual &&
                (groupOwner.StaticConstructors.Length == 0 || !ShadowCallSkeleton && TypeInitializationFree?.Invoke(groupOwner) == true))
            { return LowerAnonymousFunctionCreation(operation, methodGroup, captures: false, block, "method-group"); }
            if (AllowOpaqueCalls && !ShadowCallSkeleton)
            { return LowerInitializingMethodGroup(operation, methodGroup, block); }
        }
        return null;
    }

    private TotalBodyValue? TryLowerConversionAndCall(IOperation operation, IrBlockId block, int depth)
    {
        if (depth < 256 && operation is IConversionOperation
            {
                IsImplicit: true, IsTryCast: false, OperatorMethod: null,
                Operand: ILiteralOperation { ConstantValue: { HasValue: true, Value: null } }
            } && _context.IsAsyncJaggedResult(operation.Type))
        { return new(_factory.Null(_context.Type(operation.Type)), block, FrontendSubsetClassification.Exact); }
        if (depth < 256 && _context.ReturnsDynamicReference && operation is IConversionOperation
            {
                IsImplicit: true, IsTryCast: false, OperatorMethod: null,
                Conversion: { Exists: true, IsUserDefined: false }, Type.TypeKind: TypeKind.Dynamic,
                Operand: ILiteralOperation { ConstantValue: { HasValue: true, Value: null } }
            })
        { return new(_factory.Null(_factory.ObjectType), block, FrontendSubsetClassification.Exact); }
        if (depth < 256 && (AllowObjectWidening || AllowOpaqueCalls) && operation is IConversionOperation
            {
                IsTryCast: false, OperatorMethod: null, Conversion.IsImplicit: true,
                Operand.Type.TypeKind: TypeKind.Class or TypeKind.Interface or TypeKind.Delegate or TypeKind.Array
            } widening &&
            (widening.Type?.SpecialType == SpecialType.System_Object && widening.Conversion.IsReference ||
                (_context.ReturnsDynamicReference || _context.AdmitsDynamicCommand && widening.Operand.Type?.SpecialType == SpecialType.System_Object) &&
                widening is { IsImplicit: true, Type.TypeKind: TypeKind.Dynamic } &&
                (widening.Conversion.IsReference || widening.Conversion.IsIdentity)))
        {
            var operand = LowerBodyValue(widening.Operand, block, depth + 1);
            return !operand.Classification.IsExact
                ? Approximate(operation, operand.Continuation, operand.Classification.Abstention)
                : !_factory.CanCast(_factory.ObjectType, operand.Value)
                    ? Approximate(operation, operand.Continuation, FrontendAbstention.UnsupportedType)
                    : new(_factory.Cast(_factory.ObjectType, operand.Value), operand.Continuation, operand.Classification);
        }
        // A dynamic argument is already an object. Only its identity conversion
        // to object can bypass a runtime binder, even for an explicit cast.
        if (depth < 256 && operation is IConversionOperation
            {
                IsTryCast: false, OperatorMethod: null, Conversion.IsIdentity: true, Type.SpecialType: SpecialType.System_Object,
                Operand: IParameterReferenceOperation { Parameter: { RefKind: RefKind.None, Type.TypeKind: TypeKind.Dynamic } } dynamicArgument
            } && _context.OwnsParameter(dynamicArgument.Parameter))
        { return LowerBodyValue(dynamicArgument, block, depth + 1); }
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
            // A sequence widens to object in the portable IR. The next
            // reference cast preserves that same identity, including null.
            var reference = upcast.Operand.Type is IArrayTypeSymbol
                ? _factory.Cast(_factory.ObjectType, operand.Value) : operand.Value;
            if (_factory.CanCast(type, reference))
            { _context.CertifySequenceUpcast(operand.Value.Type, type); }
            return !_factory.CanCast(type, reference)
                ? Approximate(operation, operand.Continuation, FrontendAbstention.UnsupportedType)
                : new(_factory.Cast(type, reference), operand.Continuation, operand.Classification);
        }
        if (depth < 256 && ForEachArrayElement(operation, block, depth) is { } loopElement)
        { return loopElement; }
        if (depth < 256 && CSharpOperationSemantics.ReferenceDowncast(operation) is { } downcast)
        {
            var operand = LowerBodyValue(downcast.Operand, block, depth + 1);
            if (!operand.Classification.IsExact)
            { return Approximate(operation, operand.Continuation, operand.Classification.Abstention); }
            // Whether the value fits is its runtime type's conversion, which
            // stays unknown for objects the program did not allocate.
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
        if (depth < 256 && operation.Kind == OperationKind.None && StackAllocation(operation, block, depth) is { } stackSpan)
        { return stackSpan; }
        if (depth < 256 && operation is IConversionOperation opaqueUnboxed && OpaqueUnboxing(opaqueUnboxed, block, depth) is { } unboxedStruct)
        { return unboxedStruct; }
        if (depth < 256 && operation is IConversionOperation generic && TypeParameterConversion(generic, block, depth) is { } genericValue)
        { return genericValue; }
        if (depth < 256 && operation is IConversionOperation opaqueIdentity && OpaqueIdentityConversion(opaqueIdentity, block, depth) is { } identityValue)
        { return identityValue; }
        if (depth < 256 && operation is ITypeParameterObjectCreationOperation typeParamCreation &&
            TypeParameterCreation(typeParamCreation, block) is { } createdTypeParam)
        { return createdTypeParam; }
        // `sizeof(T)` has no user code, allocation or fault.
        if (operation is ISizeOfOperation { ConstantValue: { HasValue: true, Value: int constantSize } })
        { return Capture(operation, new(_factory.Integer(constantSize), block, FrontendSubsetClassification.Exact)); }
        if (AllowOpaqueCalls && operation is ISizeOfOperation { Type.SpecialType: SpecialType.System_Int32 } sizeOf)
        { return Capture(operation, new(SizeOf(sizeOf, block), block, FrontendSubsetClassification.Exact)); }
        // `"..."u8` loads a ReadOnlySpan<byte> over static PE RVA data: pure,
        // non-throwing and allocation-free.
        if (AllowOpaqueCalls && operation is IUtf8StringOperation { Type: { } utf8Type } &&
            CSharpOperationSemantics.IsValueDomain(utf8Type))
        { return new(Unknown(operation, block, _context.Type(utf8Type)), block, FrontendSubsetClassification.Exact); }
        if (depth < 256 && operation is IRangeOperation rangeOperation && LowerRange(rangeOperation, block, depth) is { } rangeValue)
        { return rangeValue; }
        if (depth < 256 && operation is IUnaryOperation fromEndIndex && LowerFromEndIndex(fromEndIndex, block, depth) is { } indexValue)
        { return indexValue; }
        // `typeof(X)` loads the runtime's Type object for X. It has no effect,
        // cannot throw and does not run X's type initializer. Which object it
        // is stays unknown: it may be one the program already holds.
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
        // A constructor's call to object's constructor does nothing.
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
        if (depth < 256 && operation is IInvocationOperation opaqueInvocation &&
            OpaqueCall(operation, opaqueInvocation.TargetMethod, opaqueInvocation.Instance, opaqueInvocation.Arguments, block, depth) is { } invoked)
        { return invoked; }
        return null;
    }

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
            StructMutation(operation, block, depth) is { } structMutated)
        { return structMutated; }
        if (depth < 256 && UnmodeledStructFieldStore(operation, block, depth) is { } unmodeledStored)
        { return unmodeledStored; }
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
        // A setter neither inlined nor storing a modeled backing field is opaque.
        if (depth < 256 && operation is ISimpleAssignmentOperation { IsRef: false } opaqueStore &&
            StoredProperty(opaqueStore) is { Property.SetMethod: { } setMethod } opaqueTarget &&
            CSharpOperationSemantics.SetterField(opaqueTarget.Property) == null &&
            OpaqueCall(operation, setMethod, opaqueTarget.Instance, opaqueTarget.Arguments, block, depth, opaqueStore.Value) is { } setterCalled)
        { return setterCalled; }
        if (depth < 256 && InitializedStaticRead(operation, block) is { } initializedStatic)
        { return initializedStatic; }
        if (depth < 256 && ImmutableStaticRead(operation, block) is { } immutableStatic)
        { return immutableStatic; }
        // A static auto-property, or a static getter that only returns a
        // static field of its type, whose type's initializer is admitted. The
        // getter runs that initializer, which has no effect a body can observe,
        // and then reads the field as in a type with no initializer.
        // A read in a member of the property's own type needs no admission of
        // that type's initializer: the initializer runs under the entry
        // classification of the body's root, which leaves its claims unknown
        // when the initializer has an effect. The read stays an unknown value.
        if (depth < 256 && !ShadowCallSkeleton &&
            operation is IPropertyReferenceOperation { Property.IsStatic: true, Arguments.Length: 0 } initializedProperty &&
            BodyGetterField(initializedProperty) == null &&
            CSharpOperationSemantics.GetterField(initializedProperty.Property,
                admits: CSharpOperationSemantics.IsStaticFieldReadAfterInitialization) is { } initializedBacking &&
            (TypeInitializationFree?.Invoke(initializedBacking.ContainingType) == true ||
                IsInitializedOwnType(initializedBacking.ContainingType)))
        { return FieldRead(operation, initializedBacking, null, block, depth); }
        if (depth < 256 && operation is IPropertyReferenceOperation { Instance: IUtf8StringOperation literal } literalRead &&
            Utf8LiteralRead(literalRead, literal, block, depth) is { } utf8)
        { return utf8; }
        if (depth < 256 && AllowOpaqueCalls && CSharpOperationSemantics.UnmodeledStructReadReceiver(operation) is { } structValue)
        { return UnmodeledStructRead(operation, structValue, block, depth); }
        if (depth < 256 && operation is IPropertyReferenceOperation sourceProperty &&
            BodyGetterField(sourceProperty) == null &&
            SourceGetter?.Invoke(sourceProperty, block, depth) is { } gotten)
        { return gotten; }
        if (depth < 256 && operation is IPropertyReferenceOperation { Property.GetMethod: { } getter } opaqueProperty &&
            !CSharpOperationSemantics.IsLength(opaqueProperty) &&
            BodyGetterField(opaqueProperty) == null &&
            OpaqueCall(operation, getter, opaqueProperty.Instance, opaqueProperty.Arguments, block, depth) is { } read)
        {
            // Keep the getter's initialization effects, but its normal value is
            // the immutable per-runtime-type cache. Runtime type interning erases
            // tuple names, nullable annotations and dynamic/object distinctions.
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
        if (depth < 256 && AllowOpaqueCalls && CSharpOperationSemantics.FrameworkTupleLiteral(operation) is { } tuple)
        { return LowerTupleLiteral(tuple, block, depth); }
        if (depth < 256 && AllowOpaqueCalls && operation is IDeconstructionAssignmentOperation deconstruction && Deconstruction(deconstruction, block, depth) is { } deconstructed)
        { return deconstructed; }
        // `default` is the value `default(T)` is, inside a conversion.
        var isDefault = operation is IDefaultValueOperation ||
            !operation.ConstantValue.HasValue && IsDefaultLiteral(operation);
        if (depth < 256 && (operation.ConstantValue.HasValue || AllowOpaqueCalls && isDefault) &&
            CSharpOperationSemantics.IsOpaqueDomain(operation.Type) &&
            !(isDefault && _context.KnownScalarType(operation.Type) != null) &&
            !(isDefault && _context.SpecializesToNullDefault(operation.Type)) &&
            !(isDefault && CSharpOperationSemantics.IsModeledStruct(operation.Type)))
        {
            // Opaque constants and defaults have no effects; their values remain unknown.
            var constant = _context.Temporary(_context.Type(operation.Type));
            _builder!.Havoc(block, _context.Site(operation), IrHavocKind.Variables, IrHavocOrigin.Approximation, constant);
            return new(_factory.Variable(constant), block, FrontendSubsetClassification.Exact);
        }
        if (depth < 256 && SpanElement(operation, block, depth) is { } spanElement)
        { return spanElement; }
        if (depth < 256 && operation is IInlineArrayAccessOperation inline &&
            InlineArrayRead(inline, block, depth) is { } inlineElement)
        { return inlineElement; }
        if (depth < 256 && operation is IArrayElementReferenceOperation arrayIndex &&
            ArrayIndexRead(arrayIndex, block, depth) is { } arrayIndexed)
        { return arrayIndexed; }
        if (depth < 256 && operation is IArrayElementReferenceOperation arrayRange &&
            ArrayRangeSlice(arrayRange, block, depth) is { } arraySliced)
        { return arraySliced; }
        if (depth < 256 && operation is IArrayElementReferenceOperation bounded && IsBoundedWideIndexRead(bounded))
        { return ElementAccess(bounded, null, block, depth, narrowIndex: true); }
        if (depth < 256 && operation is IArrayElementReferenceOperation element && CSharpOperationSemantics.IsModeledElementAccess(element) &&
            (ApproximateElementReads || element.ArrayReference.Type is not IArrayTypeSymbol { IsSZArray: true } single ||
                !CSharpOperationSemantics.IsScalar(single.ElementType)))
        { return ElementAccess(element, null, block, depth); }
        // Element stores need the collector's guard on element reads, so only
        // claim lowering admits them.
        if (depth < 256 && _context.CapturedArrayElement(operation) is { } capturedElement)
        {
            return _context.PinnedOperand(capturedElement) is { } capturedValue
                ? new(capturedValue, block, FrontendSubsetClassification.Exact)
                : ElementAccess(capturedElement, null, block, depth);
        }
        if (depth < 256 && AllowOpaqueCalls && operation is ISimpleAssignmentOperation { IsRef: false } store &&
            (store.Target as IArrayElementReferenceOperation ?? _context.CapturedArrayElement(store.Target)) is { } stored &&
            CSharpOperationSemantics.IsModeledElementAccess(stored))
        { return ElementAccess(stored, store, block, depth); }
        if (depth < 256 && AllowOpaqueCalls && operation is IIncrementOrDecrementOperation { Target: IArrayElementReferenceOperation incremented } &&
            CSharpOperationSemantics.IsModeledElementAccess(incremented) && incremented.Type?.IsValueType == true)
        { return ElementAccess(incremented, operation, block, depth); }
        if (depth < 256 && AllowOpaqueCalls && operation is ICompoundAssignmentOperation compoundStore &&
            (compoundStore.Target as IArrayElementReferenceOperation ?? _context.CapturedArrayElement(compoundStore.Target)) is { } compounded &&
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

    private TotalBodyValue? TryLowerStorageAndOperator(IOperation operation, IrBlockId block, int depth)
    {
        // A captured `this` is the modeled receiver; without one, as a value
        // it stays closed.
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
                TypeInitializationFree?.Invoke(owner) == true || IsInitializedOwnType(owner))
            { return FieldRead(operation, capturedRead.Field, capturedRead.Instance, block, depth, captured: true); }
            if (UnknownStaticInitializer?.Invoke(owner) is { } initializer)
            {
                var initialized = EmitOpaqueCall(operation, initializer, [], block, null, IrOpaqueCallEffects.All);
                return FieldRead(operation, capturedRead.Field, capturedRead.Instance, initialized.Continuation, depth, captured: true);
            }
        }
        // The read `a.P ??= b` makes of its target, after the receiver was evaluated where the target was captured.
        if (depth < 256 && _context.CapturedProperty(operation) is { } capturedPropertyRead)
        { return LowerBodyValue(capturedPropertyRead, block, depth + 1); }
        if (depth < 256 && operation is ISimpleAssignmentOperation { IsRef: false } capturedStore &&
            _context.CapturedField(capturedStore.Target) is { } capturedTarget &&
            (CSharpOperationSemantics.IsSupportedFieldWrite(BoundField(capturedTarget.Field), _context.Target.ContainingAssembly, simpleAssignment: true) ||
                // A constructor's or `init` accessor's store into its own readonly
                // field. A struct's `this` is a value, which this effect-only store
                // would leave unchanged, so only a class is admitted.
                capturedTarget.Field.ContainingType.IsReferenceType && CSharpOperationSemantics.IsConstructorReadOnlyStore(
                    BoundField(capturedTarget.Field), capturedTarget.Instance, _context.Target, _context.Target.ContainingAssembly) ||
                IsInitializedStaticWrite(capturedTarget.Field, simpleAssignment: true) ||
                MayWriteUnknownInitializedStatic(capturedTarget.Field, simpleAssignment: true)))
        { return FieldWrite(capturedStore, capturedTarget, block, depth, captured: true); }
        if (depth < 256 && operation is IIncrementOrDecrementOperation incrementedField &&
            (incrementedField.Target as IFieldReferenceOperation ?? _context.CapturedField(incrementedField.Target)) is { } incrementTarget &&
            IsMutableField(incrementTarget.Field, incrementTarget.Instance, allowUnknownInitializer: true,
                liftedIncrement: incrementedField.Target is IFieldReferenceOperation && IsLiftedIncrement(incrementedField)))
        { return FieldMutation(operation, incrementTarget, block, depth, captured: incrementedField.Target is not IFieldReferenceOperation); }
        // A nonvirtual auto-property's setter only stores its backing field.
        if (depth < 256 && operation is ISimpleAssignmentOperation { IsRef: false } propertyStore &&
            StoredProperty(propertyStore) is { Arguments.Length: 0 } setProperty &&
            CSharpOperationSemantics.SetterField(setProperty.Property) is { } setField &&
            (CSharpOperationSemantics.IsSupportedFieldWrite(BoundField(setField), _context.Target.ContainingAssembly, simpleAssignment: true) ||
                IsInitializedStaticWrite(setField, simpleAssignment: true)))
        { return FieldWrite(propertyStore, setField, setProperty.Instance, block, depth); }
        if (depth < 256 && operation is IIncrementOrDecrementOperation { Target: IPropertyReferenceOperation { Arguments.Length: 0 } incrementedProperty } propertyIncrement &&
            CSharpOperationSemantics.SetterField(incrementedProperty.Property, readsValue: true) is { } incrementedBacking &&
            IsMutableField(incrementedBacking, incrementedProperty.Instance, liftedIncrement: IsLiftedIncrement(propertyIncrement)))
        { return FieldMutation(operation, incrementedProperty, incrementedBacking, incrementedProperty.Instance, block, depth); }
        if (depth < 256 && operation is ICompoundAssignmentOperation { Target: IPropertyReferenceOperation { Arguments.Length: 0 } compoundedProperty } &&
            CSharpOperationSemantics.SetterField(compoundedProperty.Property, readsValue: true) is { } compoundedBacking &&
            IsMutableField(compoundedBacking, compoundedProperty.Instance))
        { return FieldMutation(operation, compoundedProperty, compoundedBacking, compoundedProperty.Instance, block, depth); }
        if (depth < 256 && operation is ICompoundAssignmentOperation compoundedField &&
            (compoundedField.Target as IFieldReferenceOperation ?? _context.CapturedField(compoundedField.Target)) is { } compoundTarget &&
            IsMutableField(compoundTarget, allowUnknownInitializer: true))
        { return FieldMutation(operation, compoundTarget, block, depth, captured: compoundedField.Target is not IFieldReferenceOperation); }
        if (depth < 256 && operation is IIncrementOrDecrementOperation or ICompoundAssignmentOperation &&
            PropertyMutation(operation, block, depth) is { } mutatedProperty)
        { return mutatedProperty; }
        if (depth < 256 && CSharpOperationSemantics.OpaqueTypeTestOperand(operation) is { } typeTestOperand)
        { return LowerOpaqueTypeTest(operation, typeTestOperand, block, depth); }
        if (depth < 256 && operation is IFieldReferenceOperation fieldRead &&
            CSharpOperationSemantics.IsSupportedFieldRead(fieldRead.Field))
        { return FieldRead(operation, fieldRead.Field, fieldRead.Instance, block, depth); }
        if (depth < 256 && operation is IFieldReferenceOperation { Field.IsVolatile: true } volatileField &&
            VolatileFieldRead(volatileField, block, depth) is { } acquired)
        { return acquired; }
        // A static of a type whose initializer is admitted, or of the caller's
        // own type (whose entry classification covers it). When another type
        // declares an explicit static constructor (no beforefieldinit), the
        // read runs it no earlier than here, so an unknown call covers it.
        if (depth < 256 && !ShadowCallSkeleton && operation is IFieldReferenceOperation { Field.IsStatic: true, Instance: null } initializedRead &&
            CSharpOperationSemantics.IsStaticFieldReadAfterInitialization(initializedRead.Field))
        {
            var owner = initializedRead.Field.ContainingType;
            if (TypeInitializationFree?.Invoke(owner) == true || IsInitializedOwnType(owner))
            { return FieldRead(operation, initializedRead.Field, null, block, depth); }
            if (UnknownStaticInitializer?.Invoke(owner) is { } initializer)
            {
                var initialized = EmitOpaqueCall(operation, initializer, [], block, null, IrOpaqueCallEffects.All);
                return FieldRead(operation, initializedRead.Field, null, initialized.Continuation, depth);
            }
        }
        if (depth < 256 && operation is IPropertyReferenceOperation { Arguments.Length: 0 } propertyRead &&
            BodyGetterField(propertyRead) is { } getterField)
        { return FieldRead(operation, getterField, propertyRead.Instance, block, depth); }
        // Roslyn's null test for `??` and `?.` on a reference compares it with
        // null; it runs no code.
        if (depth < 256 && operation is IIsNullOperation { Operand: var nullable } &&
            (CSharpOperationSemantics.IsReferenceDomain(nullable.Type) || CSharpOperationSemantics.IsJaggedReference(nullable)))
        {
            var value = LowerBodyValue(nullable, block, depth + 1);
            return value.Classification.IsExact
                ? new(_factory.Binary(IrBinaryOperator.Equal, value.Value, _factory.Null(value.Value.Type)), value.Continuation,
                    FrontendSubsetClassification.Exact)
                : value;
        }
        // `x is null` or `x is not null` over a type-parameter value, and Roslyn's null test for `??`, `?.` and `using`.
        if (depth < 256 && operation is IIsPatternOperation { Value: { Type: ITypeParameterSymbol typeParameter } nullTested } nullPattern &&
            NullPatternPolarity(nullPattern.Pattern) is { } nullWhenTrue)
        { return TypeParameterNullTest(operation, nullTested, typeParameter, nullWhenTrue, block, depth); }
        if (depth < 256 && AllowOpaqueCalls && operation is IIsNullOperation { Operand: { Type: ITypeParameterSymbol { AllowsRefLikeType: false } testedType } testedValue })
        { return TypeParameterNullTest(operation, testedValue, testedType, nullWhenTrue: true, block, depth); }
        if (depth < 256 && operation is IIsPatternOperation floatingPattern && FloatingPattern(floatingPattern, block, depth) is { } floatingMatch)
        { return floatingMatch; }
        // A switch case, switch arm or `is` test over a built-in scalar,
        // or a null test over a reference.
        if (depth < 256 && operation is IIsPatternOperation { Value: var patternInput } isPattern &&
            (CSharpOperationSemantics.IsScalar(patternInput.Type) || CSharpOperationSemantics.IsReferenceDomain(patternInput.Type) ||
                CSharpOperationSemantics.IsJaggedReference(patternInput) && NullPatternPolarity(isPattern.Pattern) != null))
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
                // A whole-list designation holds the original reference on a successful match.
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
        // The conversion can run arbitrary code. Only handle a direct non-lifted
        // conversion with no extra surrounding conversion steps.
        if (depth < 256 && AllowOpaqueCalls && SourceOperator != null && operation is IConversionOperation
            {
                IsTryCast: false, Conversion: { IsUserDefined: true, IsNullable: false },
                OperatorMethod:
                {
                    DeclaringSyntaxReferences.IsEmpty: false, IsStatic: true, ContainingType.TypeKind: TypeKind.Class or TypeKind.Struct,
                    Parameters.Length: 1, ReturnType: { IsRefLikeType: false } returnType
                } convert,
                Operand.Type: { IsRefLikeType: false } operandType
            } sourceConversion &&
            CSharpOperationSemantics.IsValueDomain(operandType) && CSharpOperationSemantics.IsValueDomain(returnType) &&
            SymbolEqualityComparer.Default.Equals(operandType, convert.Parameters[0].Type) &&
            SymbolEqualityComparer.Default.Equals(sourceConversion.Type, returnType) &&
            SourceOperator(operation, convert, [sourceConversion.Operand], block, depth) is { } userConversionCall)
        { return userConversionCall; }
        if (depth < 256 && SourceOperator != null && operation is IBinaryOperation
            {
                OperatorMethod: { DeclaringSyntaxReferences.IsEmpty: false } sourceBinary, IsLifted: false,
                OperatorKind: not (BinaryOperatorKind.ConditionalAnd or BinaryOperatorKind.ConditionalOr)
            } binaryOperator &&
            SourceOperator(operation, sourceBinary, [binaryOperator.LeftOperand, binaryOperator.RightOperand], block, depth) is { } sourceBinaryCall)
        { return sourceBinaryCall; }
        if (depth < 256 && SourceOperator != null && operation is IUnaryOperation
            {
                OperatorMethod: { DeclaringSyntaxReferences.IsEmpty: false } sourceUnary, IsLifted: false
            } unaryOperator &&
            SourceOperator(operation, sourceUnary, [unaryOperator.Operand], block, depth) is { } sourceUnaryCall)
        { return sourceUnaryCall; }
        if (depth < 256 && operation is IBinaryOperation { OperatorMethod: { } operatorMethod, IsLifted: false } userOperator &&
            !CSharpOperationSemantics.IsUnmodeledDelegateEquality(userOperator) &&
            MetadataOperatorCall(userOperator, operatorMethod, block, depth) is { } operatorCall)
        { return operatorCall; }
        if (depth < 256 && operation is IConversionOperation
            {
                IsTryCast: false, Conversion: { IsUserDefined: true, IsNullable: false }, OperatorMethod: { } conversionMethod
            } userConversion &&
            MetadataConversionCall(userConversion, conversionMethod, block, depth) is { } metadataConversion)
        { return metadataConversion; }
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
            var parts = operation is IFlowCaptureReferenceOperation capture
                ? _context.ConcatenationOperands(capture.Id) : default;
            return Capture(operation, new(leaf!, block, FrontendSubsetClassification.Exact, parts));
        }
        switch (operation)
        {
            case IParenthesizedOperation parenthesized:
                return LowerBodyValue(parenthesized.Operand, block, depth + 1);
            case ISimpleAssignmentOperation { IsRef: false, Target: IDiscardOperation } assignment:
                // A discard evaluates its RHS with all calls and faults intact.
                // It contributes no storage write of its own.
                return LowerBodyValue(assignment.Value, block, depth + 1);
            // Only a simple store goes through a captured variable: a compound
            // assignment reads its target before its right-hand side.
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
                    CSharpOperationSemantics.IsConstructorReadOnlyStore(BoundField(field.Field), field.Instance, _context.Target,
                        _context.Target.ContainingAssembly):
                return FieldWrite(assignment, field, block, depth);
            case ISimpleAssignmentOperation { IsRef: false, Target: IPropertyReferenceOperation { Arguments.Length: 0 } property } assignment
                when (CSharpOperationSemantics.GetOnlyAutoPropertyField(property.Property) ??
                        CSharpOperationSemantics.StructAutoPropertyField(property.Property)) is { } backing &&
                    CSharpOperationSemantics.IsConstructorReadOnlyStore(BoundField(backing), property.Instance, _context.Target,
                        _context.Target.ContainingAssembly):
                return FieldWrite(assignment, BoundField(backing), property.Instance, block, depth);
            // A compound assignment whose right-hand side branches. C# reads the
            // variable first, so Roslyn captures its value before the branches
            // and stores through that capture after them: the captured value is
            // the old one, and the variable the capture names takes the result.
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
            case ICaughtExceptionOperation { Type.TypeKind: TypeKind.Class } caught:
                return CaughtException(caught, block);
            default:
                return Approximate(operation, block, FrontendAbstention.UnsupportedOperationKind);
        }
    }

    // Reflection can replace reference-valued frame fields. Scalar owner cells
    // are admitted here; reference cells need the owner never to read them
    // after exposure, or to forget them (see ForgettableCapturedReferences).
    private static bool AdmitsCapturedStorage(ImmutableArray<ISymbol> storage)
    {
        return !storage.IsDefault && storage.All(static symbol => CSharpOperationSemantics.IsScalar(
            symbol is ILocalSymbol local ? local.Type : ((IParameterSymbol)symbol).Type));
    }

    // Evaluates value here: a later element store must not change it.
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
        var site = operation is IDelegateCreationOperation
        {
            Target: IMethodReferenceOperation { Instance: null, Method.IsStatic: true }
        } creation && CSharpOperationSemantics.IsExplicitDelegateCreation(creation) &&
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

    // A static method group whose owner's type initializer is not modeled:
    // creating the delegate may run it, which is an unknown call that may do
    // anything and throw anything, yielding an unknown delegate reference.
    private TotalBodyValue LowerInitializingMethodGroup(IOperation operation, IDelegateCreationOperation creation, IrBlockId block)
    {
        const string boundary = "method-group-init";
        var site = _context.OpaqueCallSite(operation, IrOpaqueCallEffects.All, boundary);
        var throws = _context.Temporary(_factory.BooleanType);
        var member = _factory.GetOrCreateMember(_factory.CreateIdentity(), _factory.ObjectType,
            IrOpaqueCallSite.MemberName(boundary), _factory.BooleanType, true);
        _builder!.Call(block, site, null, member, null);
        var value = _context.Temporary(_context.Type(creation.Type));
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
        // The compiler splices this chain into an enclosing `+` chain, or into an
        // interpolation whose holes are all strings, which then decides the
        // overload and the allocation. A cast-wrapped chain lowered on its own
        // here was not collected by that concatenation (e.g. a CFG capture).
        var spliced = CSharpOperationSemantics.IsConcatenationOperand(operation.Syntax) || IsSplicedHole(operation);
        if (spliced && operation.Parent != null && CSharpOperationSemantics.IdentityCastConcatenation(operation.Parent) != null)
        { return Approximate(operation, block, FrontendAbstention.UnsupportedOperationKind); }
        var leaves = ImmutableArray.CreateBuilder<IOperation>();
        var handled = CollectSplicedOperands(operation, depth, leaves);
        // A CFG-captured part of an enclosing concatenation defers its allocation.
        var deferred = operation.Parent is IFlowCaptureOperation && spliced;
        return ConcatenateLeaves(operation, leaves.ToImmutable(), block, depth, deferred, handled);
    }

    private bool IsSplicedHole(IOperation operation)
    {
        return CSharpOperationSemantics.IsSplicedHole(operation.Syntax,
            _context.Compilation ?? operation.SemanticModel?.Compilation);
    }

    // The operands the compiler concatenates for a `+` chain or a string-only
    // interpolation, in order. It splices a nested `+`, an identity cast to
    // string, and a string-only interpolation (directly or as a hole) into the
    // enclosing concatenation, so their operands join this one. Probed: a
    // `+` or an interpolation in a hole, and a cast, flatten the same way.
    //
    // Returns whether it splices an interpolation of more than four parts.
    // Probed: the compiler builds that one through an interpolated string
    // handler, counting parts before it drops constant null or empty holes, so
    // its result is a new string even when one operand is left.
    private bool CollectSplicedOperands(IOperation current, int nesting, ImmutableArray<IOperation>.Builder leaves)
    {
        Spend?.Invoke();
        if (nesting < 256 && CSharpOperationSemantics.IsEmittedConcatenation(current) && !current.ConstantValue.HasValue)
        {
            var binary = (IBinaryOperation)current;
            var left = CollectSplicedOperands(binary.LeftOperand, nesting + 1, leaves);
            var right = CollectSplicedOperands(binary.RightOperand, nesting + 1, leaves);
            return left || right;
        }
        else if (nesting < 256 && CSharpOperationSemantics.IdentityCastConcatenation(current) is { } castConcatenation)
        { return CollectSplicedOperands(castConcatenation, nesting + 1, leaves); }
        else if (nesting < 256 && current is IInterpolatedStringOperation { ConstantValue.HasValue: false } interpolated &&
            CSharpOperationSemantics.StringOnlyInterpolationOperands(interpolated) is { IsDefault: false } operands)
        {
            var handled = interpolated.Parts.Length > 4;
            foreach (var operand in operands)
            { handled |= CollectSplicedOperands(operand, nesting + 1, leaves); }
            return handled;
        }
        else
        { leaves.Add(current); }
        return false;
    }

    // String.Concat over the leaves in order, as the compiler emits it for a
    // `+` chain or for an interpolated string whose holes are all strings.
    private TotalBodyValue ConcatenateLeaves(IOperation operation, ImmutableArray<IOperation> leaves, IrBlockId block, int depth,
        bool deferred, bool handled, IrTerm? prefix = null)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        RepositoryParameterGuard.RequireInitialized(leaves.IsDefault, nameof(leaves), "Array must be initialized.");
        if (handled && HasSourceHandler(_context.Compilation ?? operation.SemanticModel?.Compilation))
        { return Approximate(operation, block, FrontendAbstention.UnsupportedInvocationShape); }
        // A handler can fail while appending a prefix, before a later hole
        // with control flow that the CFG has already evaluated into a capture.
        if (handled && leaves.Skip(2).Any(HasHoistedValue))
        { return Approximate(operation, block, FrontendAbstention.UnsupportedControlFlow); }
        var operands = ImmutableArray.CreateBuilder<IrTerm>();
        var constant = ImmutableArray.CreateBuilder<string>();
        if (prefix != null)
        { operands.Add(prefix); }
        for (var index = 0; index < leaves.Length; index++)
        {
            var leaf = leaves[index];
            // An effectful hole runs only after the handler has appended all
            // earlier strings. A fault here must precede a fault in the hole.
            if (handled && index >= 2 && !leaf.ConstantValue.HasValue &&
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
                operands.Add(value.Value);
            }
        }
        FlushConstant();
        // The compiler merges adjacent constants and drops constant null/empty
        // strings before choosing a fixed overload or creating a params array.
        // Admitted nonconstant chains retain an operand after constant coalescing.
        // A deferred prefix leaves its allocation to the chain's root, which
        // cannot tell that the prefix used a handler.
        if (operands.Count > MaximumConcatenationOperands || operands.Count == 0 || deferred && handled)
        { return Approximate(operation, block, FrontendAbstention.UnsupportedOperationKind); }
        var buffered = handled || operands.Count > 4;
        // A deferred prefix only carries its operands to the root.
        if (buffered && !deferred)
        { return BufferedConcatenation(operation, operands.ToImmutable(), block); }
        // The compiler emits one non-constant operand as `operand ?? ""`, not
        // as String.Concat: a distinct empty operand keeps its own reference.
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
        // A CFG-captured prefix remains part of the emitter's flattened chain.
        // Its value may be carried, but its allocation is deferred to the root.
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

    // Five or more operands reach String.Concat in an array or a span, and a
    // long interpolation builds its string in a handler. Both create a new
    // string whenever it has a character, even when one operand is nonempty,
    // which a chain of two-operand concatenations does not express, so neither
    // its content nor its identity is modeled.
    private TotalBodyValue BufferedConcatenation(IOperation operation, ImmutableArray<IrTerm> operands, IrBlockId block)
    {
        RepositoryParameterGuard.RequireInitialized(operands.IsDefault, nameof(operands), "Array must be initialized.");
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        var site = _context.Site(operation);
        var allocation = _builder!.CreateBlock("concat:allocate");
        var join = _builder.CreateBlock("concat:join");
        // With no character it may still allocate the operand array or rent the
        // handler's pooled buffer, so whether it allocates then is unknown.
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
        return Capture(operation, new(_factory.Conditional(
            _factory.Binary(IrBinaryOperator.Equal, result, _factory.Null(_factory.StringType)), _factory.String(""), result),
            join, FrontendSubsetClassification.Exact));
    }

    // Bounds the term built for one chain.
    private const int MaximumConcatenationOperands = 64;

    // String.Concat rejects a result longer than the runtime's maximum string
    // length with OutOfMemoryException, whatever memory is free. It returns an
    // operand unchanged unless two are nonempty, so the check belongs on the
    // allocating path. That exception has no modeled kind, so a longer total
    // may fault as an approximation: no proof can rely on the concatenation,
    // and no concrete refutation is drawn from it.
    private const int MaximumStringLength = 0x3FFFFFDF;

    private IrBlockId ExceedsMaximumStringLength(IOperation operation, ImmutableArray<IrTerm> operands, IrBlockId block,
        int reserved = 0, string label = "concat:beyond-maximum-length")
    {
        // Each prefix total stays within the limit until one operand exceeds
        // the remainder, so the subtraction cannot wrap before that disjunct.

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
        // A modeled field keeps its value, so the increment is computed.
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
    // Evaluate the expanded span's elements in order. The receiver check is
    // part of the call, after the last separator, even for a null receiver.
    // The span is temporary and never becomes a value in the caller's heap.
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

    // The address returned by GetArrayDataReference goes straight to Box.
    // Keep the array alive across evaluation of the handle. The runtime owns
    // the layout and all reads through that address, including failure paths.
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
            CSharpOperationSemantics.IsIntercepted(address, _context.Compilation) ||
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

    // A metadata call, or a dispatched source call, that is neither inlined nor
    // modeled. Its result is unknown, it may throw an exception of unknown
    // type, and its effects are unknown; the worker treats its site as a
    // possible allocation, write and lock. A writable argument must name
    // validated storage or be an out discard. A class
    // receiver, including a type parameter that may be a reference, is
    // null-checked; an unmodeled struct receiver is an opaque value, so a
    // mutation through `this` is unobservable. A member of a mutable modeled
    // struct, or an interface member it may implement, that is not readonly
    // could change the place it is called on, so it is not called opaquely on
    // anything but a value C# copies first. Nonvirtual
    // source callees stay with inlining.
    // A setter takes the assigned value last; the assignment's value is it.
    private TotalBodyValue? OpaqueCall(IOperation operation, IMethodSymbol method, IOperation? instance,
        ImmutableArray<IArgumentOperation> arguments, IrBlockId block, int depth, IOperation? assigned = null,
        ImmutableArray<(int Ordinal, IrVarId? Local)> validatedReferences = default, bool sourceAccessor = false)
    {
        var dispatched = method.IsVirtual || method.IsAbstract || method.IsOverride || method.ContainingType.TypeKind == TypeKind.Interface;
        var recordClone = IsRecordClone(method);
        // A statically bound metadata call such as Deserialize<dynamic>
        // returns the same object as Deserialize<object>. Its effects and
        // result remain unknown, and its arguments still run in order.
        var dynamicResult = method is
        {
            IsStatic: true, ReturnType.TypeKind: TypeKind.Dynamic,
            OriginalDefinition.ReturnType: ITypeParameterSymbol { TypeParameterKind: TypeParameterKind.Method }
        } && _context.UsesAsyncDynamicStorage;
        if (!AllowOpaqueCalls || !method.DeclaringSyntaxReferences.IsEmpty && !dispatched && !sourceAccessor && !recordClone ||
            IsSharpProofApi(method.ContainingNamespace) ||
            method.ReturnsByRef || method.ReturnsByRefReadonly || method.IsStatic != (instance == null) ||
            instance != null && !CSharpOperationSemantics.IsValueDomain(instance.Type) ||
            !method.ReturnsVoid && !dynamicResult && !CSharpOperationSemantics.IsValueDomain(method.ReturnType) &&
                !(operation is IInvocationOperation && _context.IsAsyncJaggedResult(method.ReturnType)) ||
            assigned != null && !CSharpOperationSemantics.IsValueDomain(assigned.Type))
        { return null; }
        var hasOutParameter = false;
        foreach (var parameter in method.Parameters)
        {
            if (parameter.RefKind == RefKind.None)
            { continue; }
            if (parameter.RefKind == RefKind.Out)
            { hasOutParameter = true; }
            var admittedRef = parameter.RefKind == RefKind.Out ||
                parameter.RefKind is RefKind.Ref or RefKind.In && !validatedReferences.IsDefault ||
                parameter.RefKind is RefKind.Ref or RefKind.In && CSharpOperationSemantics.IsInterpolatedStringHandler(parameter.Type) &&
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
            invalidArgument |= argument.Parameter == null ||
                argument.ArgumentKind is not (ArgumentKind.Explicit or ArgumentKind.DefaultValue) && !expanded;
            hasExpandedArray |= expanded;
        }
        if (invalidArgument || MayMutateStructPlace(method, instance))
        { return null; }
        // A clause over a `params` parameter could read the elements, which
        // are not stored.
        if (hasExpandedArray &&
            (IsForkJoinJoin(method) ||
                !dispatched && MetadataCallee?.Invoke(method) != null))
        { return null; }
        // The dispatch retry already checked every reference argument, including
        // forwarded reference cells. Ordinary out calls require isolated storage.
        var outputs = validatedReferences.IsDefault ? ImmutableArray<(int Ordinal, IrVarId? Local)>.Empty : validatedReferences;
        if (validatedReferences.IsDefault && hasOutParameter)
        {
            if (OutArgumentStorage?.Invoke(arguments) is not { } storage)
            { return null; }
            outputs = storage;
        }
        IrTerm? receiver = null;
        if (instance != null && !IsImplicitThis(instance))
        {
            var lowered = LowerBodyValue(instance, block, depth + 1);
            if (!lowered.Classification.IsExact)
            { return Approximate(operation, lowered.Continuation, lowered.Classification.Abstention); }
            receiver = validatedReferences.IsDefault && !sourceAccessor ? lowered.Value : Pin(instance, lowered.Value, lowered.Continuation);
            block = lowered.Continuation;
        }
        // Requires over a callee with writable parameters are not checked here.
        var preconditions = dispatched || sourceAccessor || recordClone || !outputs.IsEmpty ? null : MetadataCallee?.Invoke(method);
        var values = ImmutableArray.CreateBuilder<IrTerm>(arguments.Length + (assigned != null ? 1 : 0));
        values.Count = arguments.Length + (assigned != null ? 1 : 0);
        // The elements of an expanded `params` array come after every other
        // argument, though the compiler gives the array the whole call's syntax.
        var ordered = OrderOpaqueArguments(arguments);
        for (var step = 0; step < arguments.Length; step++)
        {
            var index = ordered == null ? step : ordered[step];
            var argument = arguments[index];
            // The callee never reads an out argument: it gets a placeholder.
            if (argument.Parameter!.RefKind == RefKind.Out)
            {
                // An out argument supplies a location. Evaluate its address here
                // so a null or bounds fault precedes later arguments and the opaque call.
                if (!validatedReferences.IsDefault && HeapArgumentAddress(argument.Value, block, depth + 1) is { } address)
                {
                    if (!address.Classification.IsExact)
                    { return address; }
                    block = address.Continuation;
                }
                values[index] = CSharpOperationSemantics.DefaultValue(_factory, _context.Type(argument.Parameter.Type));
                continue;
            }
            // Read a ref or in variable after later arguments have run.
            // A temporary or readonly field is evaluated here as usual.
            if (argument.Parameter.RefKind is RefKind.Ref or RefKind.In or RefKind.RefReadOnlyParameter &&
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
        // A dispatch through a generic readonly field can run on a
        // default struct. Its null representation must not force a fault.
        // The unknown call includes the possible fault for a null object.
        if (receiver != null && _context.SpecializeSourceType(instance!.Type) is { } receiverType &&
            (receiverType.IsReferenceType || validatedReferences.IsDefault && receiverType is ITypeParameterSymbol { IsValueType: false }))
        { block = CheckReceiver(operation, receiver, block); }
        var loweredValues = values.MoveToImmutable();
        // The callee checks its clauses on entry, after the receiver check.
        if (preconditions != null &&
            ByParameter(method, arguments, loweredValues, assigned != null) is { } byParameter)
        { MetadataPreconditions!(operation, preconditions, byParameter, block); }
        // A source dispatch may write through an alias and then throw.
        // Forget validated storage before either exit can reach a handler.
        if (!validatedReferences.IsDefault)
        {
            return EmitOpaqueCall(operation, method, loweredValues, block, null, IrOpaqueCallEffects.All,
                exposedOutputs: validatedReferences);
        }
        // A dispatched call may run an override the specification does not describe.
        var call = EmitOpaqueCall(operation, method, loweredValues, block, assigned != null ? loweredValues[loweredValues.Length - 1] : null,
            (dispatched || sourceAccessor || recordClone ? null : OpaqueEffects?.Invoke(method)) ?? IrOpaqueCallEffects.All);
        ForgetOutputs(operation, call.Continuation, outputs);
        return call;
    }

    // Compiler-synthesized `<Clone>$` on a sealed record class is non-virtual.
    // Admit it as an opaque call only when no declared copy constructor in the
    // record hierarchy carries preconditions that would be bypassed.
    private bool IsRecordClone(IMethodSymbol method)
    {
        if (!method.IsImplicitlyDeclared || method.Name != "<Clone>$" || !method.Parameters.IsEmpty ||
            method.ContainingType is not { TypeKind: TypeKind.Class, IsRecord: true } owner)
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

    private static int[]? OrderOpaqueArguments(ImmutableArray<IArgumentOperation> arguments)
    {
        if (arguments.Length <= 1)
        { return null; }
        var inOrder = true;
        var previousExpanded = IsExpandedArray(arguments[0]);
        var previousStart = arguments[0].Syntax.SpanStart;
        for (var index = 1; index < arguments.Length; index++)
        {
            var currentExpanded = IsExpandedArray(arguments[index]);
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
            var leftExpanded = IsExpandedArray(arguments[left]);
            var rightExpanded = IsExpandedArray(arguments[right]);
            var byExpanded = leftExpanded.CompareTo(rightExpanded);
            if (byExpanded != 0)
            { return byExpanded; }
            var bySpan = arguments[left].Syntax.SpanStart.CompareTo(arguments[right].Syntax.SpanStart);
            return bySpan != 0 ? bySpan : left.CompareTo(right);
        });
        return order;
    }

    internal TotalBodyValue? LowerDispatchedReferenceCall(IInvocationOperation invocation,
        ImmutableArray<(int Ordinal, IrVarId? Local)> validatedReferences, IrBlockId block, int depth)
    {
        invocation = RepositoryParameterGuard.NotNull(invocation, nameof(invocation));
        RepositoryParameterGuard.RequireInitialized(validatedReferences.IsDefault, nameof(validatedReferences), "Array must be initialized.");
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        return OpaqueCall(invocation, invocation.TargetMethod, invocation.Instance, invocation.Arguments, block, depth, validatedReferences: validatedReferences);
    }

    // Forget every variable passed by reference at this point. A
    // discard or temporary has no caller variable to invalidate.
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

    // The fork-join resource analysis reads this join itself, and only when the
    // body does not lower (CompilerCallableLowerer), so it stays refused.
    private bool IsForkJoinJoin(IMethodSymbol method)
    {
        return method is { Name: "WhenAll", ContainingType.Name: "Task" } &&
            ResourceForkJoinPlan.TryCreate(_context.Target, _context.Compilation, default) != null;
    }

    // An explicit reference-element array initializer or collection expression
    // passed as an argument to an opaque or unexpanded call in the verified body.
    internal TotalBodyValue? TryLowerReferenceArrayArgument(IArgumentOperation argument, IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        argument = RepositoryParameterGuard.NotNull(argument, nameof(argument));
        if (!AllowOpaqueCalls || RootBody?.Invoke() == false || InConstructionInitializer?.Invoke() == true ||
            argument.ArgumentKind == ArgumentKind.ParamArray)
        { return null; }
        var value = CSharpOperationSemantics.OpaqueArgument(argument.Value);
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

    // The array the compiler builds for the elements of a `params` call.
    private static bool IsExpandedArray(IArgumentOperation argument)
    {
        return argument is
        {
            ArgumentKind: ArgumentKind.ParamArray, Parameter.IsParams: true,
            Value: IArrayCreationOperation { Type: IArrayTypeSymbol { IsSZArray: true }, Initializer: not null }
        };
    }

    // Each element is evaluated as an argument is, then the callee gets a fresh
    // array the caller cannot reach. The elements are not stored in it: a call
    // that may write already forgets every array and object.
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

    // A user-defined binary operator declared in another assembly is a call
    // to its static operator method: both operands are evaluated left to
    // right, then the method runs with them as its two by-value arguments
    // (C# 12.4.4). Its effects are those of any other metadata call, bounded
    // by an API specification when one exists. A source operator, a lifted
    // operator, a short-circuiting `&&` or `||` over user-defined `true` and
    // `false`, and a static abstract (generic math) operator stay closed.
    private TotalBodyValue? MetadataOperatorCall(IBinaryOperation operation, IMethodSymbol method, IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        if (operation.IsLifted ||
            operation.OperatorKind is BinaryOperatorKind.ConditionalAnd or BinaryOperatorKind.ConditionalOr)
        { return null; }
        return MetadataOperatorCall(operation, method, operation.LeftOperand, operation.RightOperand,
            MetadataCallee, block, depth);
    }

    // The call of the operator method on `left` and `right`, binding its
    // preconditions when `callee` is given.
    private TotalBodyValue? MetadataOperatorCall(IOperation operation, IMethodSymbol method, IOperation left, IOperation right,
        Func<IMethodSymbol, TotalLoweringContext?>? callee, IrBlockId block, int depth)
    {
        if (!AllowOpaqueCalls ||
            method.MethodKind != MethodKind.UserDefinedOperator || !method.IsStatic || method.IsAbstract || method.IsVirtual ||
            !method.DeclaringSyntaxReferences.IsEmpty || IsSharpProofApi(method.ContainingNamespace) ||
            method.ReturnsByRef || method.ReturnsByRefReadonly || method.Parameters.Length != 2 ||
            method.Parameters.Any(parameter => parameter.RefKind != RefKind.None || !CSharpOperationSemantics.IsValueDomain(parameter.Type)) ||
            !CSharpOperationSemantics.IsValueDomain(method.ReturnType))
        { return null; }
        // Operands are already in parameter order. Pin each value where it
        // was evaluated since the right operand may overwrite the left.
        var preconditions = callee?.Invoke(method);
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
        return EmitOpaqueCall(operation, method, arguments, block, null,
            OpaqueEffects?.Invoke(method) ?? IrOpaqueCallEffects.All);
    }

    // A user-defined conversion declared in another assembly, implicit or
    // explicit, is a call to its static conversion method: the operand is
    // evaluated, then the method runs with it as its one by-value argument
    // (C# 12.4.3, 10.5). `"name"` as an `XName` is `XName.op_Implicit("name")`.
    // Its result and effects are those of any other metadata call, bounded by
    // an API specification when one exists, and its result may be null. No
    // obligation of the conversion is recorded, as PrepareMetadataCallee
    // prepares no conversion: its clauses stay unchecked. A
    // source conversion, a lifted one, one whose operand or result needs a
    // standard conversion around the call, a static abstract (generic math)
    // conversion and one over a by-reference struct stay closed.
    private TotalBodyValue? MetadataConversionCall(IConversionOperation operation, IMethodSymbol method, IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        if (!AllowOpaqueCalls ||
            method.MethodKind != MethodKind.Conversion || !method.IsStatic || method.IsAbstract || method.IsVirtual ||
            !method.DeclaringSyntaxReferences.IsEmpty || IsSharpProofApi(method.ContainingNamespace) ||
            method.ReturnsByRef || method.ReturnsByRefReadonly || method.Parameters.Length != 1 ||
            method.Parameters[0] is not { RefKind: RefKind.None, Type: { IsRefLikeType: false } parameterType } ||
            method.ReturnType.IsRefLikeType ||
            operation.Operand.Type is not { IsRefLikeType: false } operandType ||
            operation.Type is not { IsRefLikeType: false } resultType ||
            // A lifted user-defined conversion skips the method when the nullable operand is empty.
            CompilerIdentityBridge.GetNullableUnderlyingType(operandType) != null && CompilerIdentityBridge.GetNullableUnderlyingType(parameterType) == null ||
            !CSharpOperationSemantics.IsValueDomain(parameterType) || !CSharpOperationSemantics.IsValueDomain(method.ReturnType) ||
            !CSharpOperationSemantics.IsValueDomain(operandType) || !CSharpOperationSemantics.IsValueDomain(resultType))
        { return null; }
        var lowered = LowerBodyValue(operation.Operand, block, depth + 1);
        if (!lowered.Classification.IsExact)
        { return Approximate(operation, lowered.Continuation, lowered.Classification.Abstention); }
        var exactInput = SymbolEqualityComparer.Default.Equals(operandType, parameterType);
        var exactOutput = SymbolEqualityComparer.Default.Equals(resultType, method.ReturnType);
        var argument = exactInput ? lowered.Value : Fresh(operation, _context.Type(parameterType), lowered.Continuation);
        var effects = exactInput && exactOutput ? OpaqueEffects?.Invoke(method) ?? IrOpaqueCallEffects.All : IrOpaqueCallEffects.All;
        var called = EmitOpaqueCall(operation, method, [argument], lowered.Continuation, null, effects);
        return exactOutput ? called
            : Capture(operation, new(Fresh(operation, _context.Type(resultType), called.Continuation), called.Continuation, FrontendSubsetClassification.Exact));
    }

    // A value held where it was evaluated, so a later argument cannot change
    // what a precondition reads. A null literal cannot change.
    private IrTerm Pin(IOperation source, IrTerm value, IrBlockId block)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        if (value is IrNullTerm)
        { return value; }
        var pinned = _context.Temporary(value.Type);
        _builder!.Assign(block, _context.Site(source), pinned, value);
        return _factory.Variable(pinned);
    }

    // Call values indexed by the callee's parameter ordinals, a setter's value
    // last; null unless each parameter has exactly one.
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

    // A symbol fixes its member name, so one string per symbol is shared.
    private static readonly ConditionalWeakTable<IMethodSymbol, string> s_opaqueCallNames = new();
    private static readonly ConditionalWeakTable<IFieldSymbol, string> s_fieldSiteNames = new();

    // Every opaque effect call uses the same compiler-owned member signature.
    // A null result override maps the return type at its original interning position.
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

    // The call itself is only an effect site; its result and whether it
    // throws are approximation havocs, so no refutation may depend on them. An
    // assignment's value is the assigned one.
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
        // Framework-only primitive Default getters can supply an observed replay
        // value. Their symbolic exception, allocation and heap effects stay opaque.
        var primitive = CSharpOperationSemantics.DefaultComparerElement(operation) is { } element ? _context.RuntimeType(element) : null;
        if (CSharpOperationSemantics.IsComparisonIntegerType(primitive))
        { site = _factory.CreateOperation(IrOpaqueCallSite.DefaultComparerReplay(primitive!.SpecialType.ToString()), _factory.GetOperationInfo(site).SourceSpan); }
        var member = OpaqueCallMember(method, values, resultType, out var display);
        _builder!.CallSnapshot(block, _context.OpaqueCallSite(operation, effects, display, inductiveRoot), null, member, null, values);
        // The callee may store into any subset of these variables and
        // then throw. Filters, catches and finally blocks see those writes.
        if (!exposedOutputs.IsDefault)
        { ForgetOutputs(operation, block, exposedOutputs); }
        ImmutableArray<TotalThrow> faults = [];
        if ((effects & IrOpaqueCallEffects.Throws) != 0)
        {
            var throws = _context.Temporary(_factory.BooleanType);
            _builder.Havoc(block, site, IrHavocKind.Variables, IrHavocOrigin.Approximation, throws);
            faults = [new(IrExceptionKind.Unknown, _factory.Variable(throws))];
        }
        IrTerm result = assigned ?? _factory.Boolean(false);
        if (!method.ReturnsVoid)
        {
            var target = _context.Temporary(resultType);
            _builder.Havoc(block, site, IrHavocKind.Variables, IrHavocOrigin.Approximation, target);
            result = _factory.Variable(target);
        }
        // A fresh havoc masked to the nonnegative Int32 domain represents every
        // possible concrete Count without adding an unowned proof assumption.
        // It has no relation to other reads or collection contents.
        if (CSharpOperationSemantics.IsNonnegativeCollectionCount(method))
        { result = _factory.Binary(IrBinaryOperator.BitwiseAnd, result, _factory.Integer(int.MaxValue)); }
        return ApplyRule(operation, new TotalScalarRule(result, faults, FrontendSubsetClassification.Exact), block);
    }

    // A forwarding source constructor runs its core base constructor, which
    // then stands in for it here.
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
        // Arguments have already been evaluated and pinned. A compiler-known
        // nonnull message cannot take the resource path; omit that unreachable
        // effect site so syntactic advisory summaries retain the same boundary.
        var message = operation.Arguments.Single(argument => argument.Parameter?.Ordinal == ordinal).Value;
        if (message.ConstantValue is { HasValue: true, Value: string })
        { return block; }
        var runtime = _builder!.CreateBlock("exception:resource-message");
        var done = _builder.CreateBlock("exception:initialized");
        _builder.Branch(block, _context.Site(operation),
            _factory.Binary(IrBinaryOperator.Equal, values[ordinal], _factory.Null(_factory.StringType)), runtime, done);
        // Resource managers can invoke user culture callbacks. Neither catalog
        // facts about ordinary construction nor a fresh receiver certify their
        // effects, exception set, allocation or termination.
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

    // `new T(arguments)` with a metadata constructor (or an unexpanded source
    // constructor fallback) evaluates its arguments in order, allocates the
    // object when building a reference class, and runs the constructor as an
    // opaque call, which may throw. A struct or `System.String` construction
    // produces a fresh unknown of its type without emitting a definite
    // allocation (`new string(...)` may return `string.Empty` without
    // allocating, while the opaque call's `Allocates` effect prevents false
    // zero-allocation proofs).
    internal TotalBodyValue? LowerOpaqueConstruction(IObjectCreationOperation creation, IrBlockId block, int depth,
        bool allowSource = false, ImmutableArray<(int Ordinal, IrVarId? Local)> readOnly = default)
    {
        creation = RepositoryParameterGuard.NotNull(creation, nameof(creation));
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        var structValue = allowSource
            ? creation.Type is { IsValueType: true, TypeKind: TypeKind.Struct }
            : CSharpOperationSemantics.IsOpaqueStructCreation(creation);
        var stringValue = !allowSource && CSharpOperationSemantics.IsOpaqueStringCreation(creation);
        var opaqueResult = structValue || stringValue;
        if (!AllowOpaqueCalls || creation.Constructor is not { } constructor ||
            !allowSource && !constructor.DeclaringSyntaxReferences.IsEmpty ||
            creation.Initializer is { Initializers.IsEmpty: false } || creation.Type is not { } type ||
            !opaqueResult && (!type.IsReferenceType || !CSharpOperationSemantics.IsValueDomain(type) ||
                _factory.GetTypeInfo(_context.Type(type)).Kind != IrTypeKind.Reference) ||
            IsSharpProofApi(constructor.ContainingNamespace) ||
            constructor.Parameters.Any(parameter => parameter.RefKind != RefKind.None &&
                (readOnly.IsDefaultOrEmpty || parameter.RefKind is not (RefKind.In or RefKind.RefReadOnlyParameter))))
        { return null; }
        var hasExpandedArray = false;
        var invalidArgument = false;
        foreach (var argument in creation.Arguments)
        {
            var expanded = IsExpandedArray(argument);
            invalidArgument |= argument.Parameter == null ||
                argument.ArgumentKind is not (ArgumentKind.Explicit or ArgumentKind.DefaultValue) && !expanded;
            hasExpandedArray |= expanded;
        }
        var preconditions = allowSource || !readOnly.IsDefaultOrEmpty ? null : MetadataCallee?.Invoke(constructor);
        if (invalidArgument || hasExpandedArray && preconditions != null)
        { return null; }
        var values = ImmutableArray.CreateBuilder<IrTerm>(creation.Arguments.Length);
        values.Count = creation.Arguments.Length;
        var ordered = OrderOpaqueArguments(creation.Arguments);
        for (var step = 0; step < creation.Arguments.Length; step++)
        {
            var index = ordered == null ? step : ordered[step];
            var argument = creation.Arguments[index];
            if (!readOnly.IsDefaultOrEmpty &&
                argument.Parameter!.RefKind is RefKind.In or RefKind.RefReadOnlyParameter &&
                FindOutputLocal(readOnly, argument.Parameter.Ordinal) is { } variable)
            {
                values[index] = _factory.Variable(variable);
                continue;
            }
            if (TotalSourceCallSession.IsEmptyParamsArray(argument))
            {
                if (Calls?.PrepareEmptyParamsArray(argument, _context) is { } prepared &&
                    prepared.Model.Apply([]) is { Classification.IsExact: true, Throws.IsEmpty: true } empty)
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
            values[index] = preconditions == null ? lowered.Value : Pin(argument.Value, lowered.Value, lowered.Continuation);
            block = lowered.Continuation;
        }
        // The constructor checks its clauses on entry, before it can run.
        if (preconditions != null &&
            ByParameter(constructor, creation.Arguments, values.ToImmutable(), assigned: false) is { } byParameter)
        { MetadataPreconditions!(creation, preconditions, byParameter, block); }
        // A rejected implicit source constructor may initialize its type before
        // any instance exists. Its unknown completion precedes allocation.
        var valueSnapshot = values.ToImmutable();
        var deferAllocation = !allowSource && constructor.IsImplicitlyDeclared && !constructor.ContainingType.DeclaringSyntaxReferences.IsEmpty;
        var created = deferAllocation || opaqueResult
            ? new TotalBodyValue(_factory.Boolean(true), block, FrontendSubsetClassification.Exact)
            : AllocateValue(creation, block);
        var member = OpaqueCallMember(constructor, valueSnapshot, _factory.BooleanType, out var display);
        var effects = deferAllocation || allowSource ? IrOpaqueCallEffects.All : OpaqueEffects?.Invoke(constructor) ?? IrOpaqueCallEffects.All;
        _builder!.CallSnapshot(created.Continuation, _context.OpaqueCallSite(creation, effects, display), null, member, null, valueSnapshot);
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
        if (!readOnly.IsDefaultOrEmpty)
        { ForgetOutputs(creation, completion.Continuation, readOnly); }
        if (!deferAllocation)
        { return completion; }
        var deferred = AllocateValue(creation, completion.Continuation);
        // Allocation establishes CLR zeroes before instance initialization. The
        // opaque constructor already includes that initialization, so its result
        // must not acquire default-field facts from this delayed allocation.
        _builder.CallSnapshot(deferred.Continuation, _context.OpaqueCallSite(creation, IrOpaqueCallEffects.Writes, display + ":initialized-state"), null, member, null, valueSnapshot);
        return deferred;
    }

    // `s[i]` reads the string, then the index, then faults on a null string
    // or an index outside [0, Length). The character's value is not modeled.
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
        var continuation = ApplyRule(access, guard, index.Continuation).Continuation;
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
        var continuation = ApplyRule(access, guard, receiver.Continuation).Continuation;
        // The character's value is not modeled. Its null and bounds faults are.
        var value = _context.Temporary(_context.Type(access.Type));
        _builder!.Havoc(continuation, _context.Site(access), IrHavocKind.Variables, IrHavocOrigin.Approximation, value);
        return new(_factory.Variable(value), continuation, FrontendSubsetClassification.Exact);
    }

    // Only heap locations need work before the next argument. Take the
    // address without reading the value that an out parameter replaces.
    internal TotalBodyValue? HeapArgumentAddress(IOperation location, IrBlockId block, int depth)
    {
        location = RepositoryParameterGuard.NotNull(location, nameof(location));
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        if (location is IArrayElementReferenceOperation element)
        { return ElementAccess(element, null, block, depth, addressOnly: true); }
        if (location is not IFieldReferenceOperation { Instance: ILocalReferenceOperation or IParameterReferenceOperation } field)
        { return null; }
        var receiver = LowerBodyValue(field.Instance, block, depth);
        return receiver.Classification.IsExact
            ? new TotalBodyValue(receiver.Value, CheckReceiver(field, receiver.Value, receiver.Continuation), receiver.Classification)
            : receiver;
    }

    // An element read, store, increment or compound assignment. The array and
    // indexes evaluate first. A store evaluates its value before the null and
    // bounds checks; an increment or compound assignment checks first. The
    // element read is an approximation, and every store is an Element write.
    private TotalBodyValue ElementAccess(IArrayElementReferenceOperation access, IOperation? mutation, IrBlockId block, int depth,
        bool addressOnly = false, bool narrowIndex = false, (IOperation Source, IrTerm Value)? tupleElement = null,
        bool lastIndex = false)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        var array = LowerBodyValue(access.ArrayReference, block, depth + 1);
        if (!array.Classification.IsExact)
        { return Approximate(mutation ?? access, array.Continuation, array.Classification.Abstention); }
        var managedReceiver = addressOnly || mutation == null && _context.NeedsManagedValueLocation(access);
        // Hold the original array while the right-hand side runs. Its length
        // cannot change, even when the expression reassigns the receiver.
        var appends = mutation != null && AdmitStringAppend(mutation);
        if (managedReceiver || appends || lastIndex)
        { array = Pin(access.ArrayReference, array); }
        block = array.Continuation;
        var indices = ImmutableArray.CreateBuilder<IrTerm>();
        foreach (var index in access.Indices)
        {
            // The pinned array's length is immutable. ElementGuard checks the
            // receiver before evaluating this index and the upper bound.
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
            indices.Add(narrowIndex ? _factory.Cast(_factory.IntegerType, lowered.Value) : lowered.Value);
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
        IrTerm? outside = null;
        if (indices.Count != 1 || access.ArrayReference.Type is IArrayTypeSymbol { IsSZArray: false })
        {
            var flag = _context.Temporary(_factory.BooleanType);
            _builder!.Havoc(block, site, IrHavocKind.Variables, IrHavocOrigin.Approximation, flag);
            outside = _factory.Variable(flag);
        }
        var guard = CSharpOperationSemantics.ElementGuard(_factory, array.Value, outside == null ? indices[0] : null, outside);
        var guarded = ApplyClassifiedRule(access, guard, block, mutation ?? access);
        if (guarded.Classification.IsExact)
        {
            block = guarded.Continuation;
            if (outside == null && indices[0].Type != _factory.IntegerType)
            { indices[0] = _factory.Cast(_factory.IntegerType, indices[0]); }
            var elementType = ((IArrayTypeSymbol)access.ArrayReference.Type!).ElementType;
            // A scalar element of a single-dimensional array is stored with its
            // value; other stores are effect sites only.
            var modeled = outside == null && (CSharpOperationSemantics.IsScalar(elementType) || _context.KnownScalarType(elementType) != null ||
                _context.ConcreteArray(access.ArrayReference) is { } knownArray && CSharpOperationSemantics.IsScalar(knownArray.ElementType)) &&
                _factory.GetTypeInfo(array.Value.Type).ElementType == _context.Type(elementType);
            var source = (mutation as ISimpleAssignmentOperation)?.Value ?? tupleElement?.Source;
            if (source != null && stored is { } asking &&
                StoreAsksObject(_context.ConcreteArray(access.ArrayReference)?.ElementType ?? elementType, source,
                    exactArray: _context.ConcreteArray(access.ArrayReference) != null))
            { block = AskObject(mutation ?? access, asking.Value, block); }
            if ((addressOnly || stored != null) && !modeled && CSharpOperationSemantics.ArrayStoreNeedsCompatibility(elementType))
            {
                // A covariant array may reject a store or a writable address.
                var mismatch = _context.Temporary(_factory.BooleanType);
                _builder!.Havoc(block, site, IrHavocKind.Variables, IrHavocOrigin.Approximation, mismatch);
                block = ApplyRule(access, new TotalScalarRule(_factory.Boolean(true),
                    [new(IrExceptionKind.Unknown, _factory.Variable(mismatch))], FrontendSubsetClassification.Exact), block).Continuation;
            }
            if (addressOnly)
            { return new(guarded.Value, block, guarded.Classification); }
            if (stored is { } value)
            {
                // A store of a modeled struct names its array too, so a store
                // into one this body allocated is not taken for a write to
                // state the caller can see. Such an array aliases no array of
                // another element type: value types have no array covariance.
                // Reads of its elements stay approximations.
                if ((modeled || outside == null && CSharpOperationSemantics.IsModeledStruct(elementType)) &&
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

    // A store whose value is not modeled names its array when it is one
    // dimensional. It still forgets memory, since arrays of different
    // element types can be one object, but replay can then tell a store
    // into an array this body allocated from a write a caller can see.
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

    // Contract and attribute APIs are specifications, never opaque calls.
    private static bool IsSharpProofApi(INamespaceSymbol? space)
    {
        while (space is { IsGlobalNamespace: false, ContainingNamespace.IsGlobalNamespace: false })
        { space = space.ContainingNamespace; }
        return space is { IsGlobalNamespace: false, Name: "SharpProof" };
    }

    // The receiver runs for its effects and faults; the value read is unknown.
    // A struct's `this` is never null.
    private TotalBodyValue UnmodeledStructRead(IOperation operation, IOperation receiver, IrBlockId block, int depth)
    {
        if (receiver is not IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance })
        {
            var lowered = LowerBodyValue(receiver, block, depth + 1);
            if (!lowered.Classification.IsExact)
            { return Approximate(operation, lowered.Continuation, lowered.Classification.Abstention); }
            block = lowered.Continuation;
        }
        var value = _context.Temporary(_context.Type(operation.Type));
        _builder!.Havoc(block, _context.Site(operation), IrHavocKind.Variables, IrHavocOrigin.Approximation, value);
        return new(_factory.Variable(value), block, FrontendSubsetClassification.Exact);
    }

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
        if ((receiver ?? (implicitThis && !captured ? _context.ReceiverValue() : null)) is { } structOwner && !ApproximateElementReads &&
            CSharpOperationSemantics.IsModeledStruct(field.ContainingType) && FieldMember(field) is { } structMember)
        {
            var structRead = new TotalBodyValue(StructGuardedRead(field.ContainingType, structMember, structOwner), block,
                FrontendSubsetClassification.Exact);
            return PinElementReads ? Pin(operation, structRead) : structRead;
        }
        if (CSharpOperationSemantics.IsModeledStruct(field.ContainingType))
        { receiver = null; }
        if ((receiver ?? (implicitThis && !captured ? _context.ReceiverValue() : null)) is { } owner && !ApproximateElementReads &&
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

    // A read of a readonly static, or of a static get-only auto-property,
    // that its type's initialization set to a value known at analysis time.
    // The read runs that initialization, which has no effect a body can
    // observe. A struct value is a fresh immutable object holding its fields:
    // C# cannot tell two struct values with equal fields apart.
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

    // A read of a readonly static, or of a static get-only auto-property,
    // whose type's admitted initializer stored an object no code can change,
    // such as a boxed constant. The read runs that initializer, which has no
    // effect a body can observe, so it is not an ambient read. The object
    // itself is not modeled: the read yields an unknown reference, which may
    // be null, since a callable the initializer itself runs may read the
    // static before it is set.
    private TotalBodyValue? ImmutableStaticRead(IOperation operation, IrBlockId block)
    {
        var field = operation switch
        {
            IFieldReferenceOperation { Field.IsStatic: true, Instance: null } read when !CSharpOperationSemantics.IsSupportedFieldRead(read.Field) => read.Field,
            IPropertyReferenceOperation { Property.IsStatic: true, Arguments.Length: 0 } property when BodyGetterField(property) == null =>
                CSharpOperationSemantics.StaticGetOnlyAutoPropertyField(property.Property),
            _ => null
        };
        if (field == null || ShadowCallSkeleton || !CSharpOperationSemantics.IsReferenceDomain(field.Type) ||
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
            // CanMaterialize admitted only values the fields can hold.
            RepositoryParameterGuard.ThrowIfInvalid(!StoreInitializer(field, created, operation, stored, block, fresh: true), nameof(value));
        }
        return created;
    }

    // The field a getter call reads, when the call can be read as that field.
    // Calling an instance member of a value type runs the type's initializer
    // (ECMA-335 II.10.5.3.1); a class's instance members do not. So a struct
    // getter is a plain read only when that initializer has no effect, or
    // when the caller belongs to the struct and has run it already. Any other
    // struct getter is inlined, which checks initialization.
    private IFieldSymbol? BodyGetterField(IPropertyReferenceOperation property)
    {
        property = RepositoryParameterGuard.NotNull(property, nameof(property));
        var field = CSharpOperationSemantics.GetterField(property.Property, CSharpOperationSemantics.IsBaseAccess(property.Instance));
        var owner = property.Property.ContainingType;
        return field == null || property.Property.IsStatic || !CSharpOperationSemantics.IsModeledStruct(owner) ||
            owner.StaticConstructors.All(static constructor => constructor.IsImplicitlyDeclared) ||
            SymbolEqualityComparer.Default.Equals(_context.Target.ContainingType, owner) || TypeInitializationFree?.Invoke(owner) == true
            ? field : null;
    }

    // A field of a modeled struct value. Null is default(S), whose fields
    // hold their defaults; a struct value is never a null receiver.
    private IrTerm StructGuardedRead(ITypeSymbol? owner, IrMemberId member, IrTerm value)
    {
        RepositoryParameterGuard.ThrowIfInvalid(member.IsDefault, nameof(member));
        value = RepositoryParameterGuard.NotNull(value, nameof(value));
        var read = _factory.PureOpaque(member, AsObject(value));
        return !CSharpOperationSemantics.IsModeledStruct(owner) ? read : _factory.Conditional(
            _factory.Binary(IrBinaryOperator.Equal, value, _factory.Null(value.Type)),
            CSharpOperationSemantics.DefaultValue(_factory, read.Type), read);
    }

    // A scalar or reference instance field of a class: its reads and stores
    // are modeled through an object-typed receiver. A zeroing or fresh store
    // writes an object nothing else has seen yet, which is not an effect.
    internal bool StoreInitializer(IFieldSymbol field, IrTerm receiver, IOperation initializer, IrTerm value, IrBlockId block,
        bool zeroInitialization = false, bool fresh = false)
    {
        field = RepositoryParameterGuard.NotNull(field, nameof(field));
        receiver = RepositoryParameterGuard.NotNull(receiver, nameof(receiver));
        initializer = RepositoryParameterGuard.NotNull(initializer, nameof(initializer));
        value = RepositoryParameterGuard.NotNull(value, nameof(value));
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        var site = zeroInitialization || fresh ? _context.FreshWriteSite(initializer) : _context.Site(initializer);
        if (!zeroInitialization && IsNullableInitializer(field) && value.Type == _context.Type(field.Type))
        {
            WriteFieldEffect(block, site, receiver);
            return true;
        }
        if (FieldMember(field) is not { } member || _factory.GetMemberInfo(member).ReturnType != value.Type)
        { return false; }
        _builder!.FieldStore(block, site, IrWriteRegion.Field, AsObject(receiver), member, value);
        return true;
    }

    private IFieldSymbol BoundField(IFieldSymbol field)
    {
        // A field declared as T[] or C<T> is a slot on the closed owner.
        // Only bind a plain T when its value representation is known.
        if (field.ContainingType is { IsReferenceType: true, IsGenericType: true } &&
            (CSharpOperationSemantics.IsReferenceDomain(field.Type) || _context.KnownScalarType(field.Type) != null) &&
            _context.RuntimeType(field.ContainingType) is INamedTypeSymbol constructed &&
            !SymbolEqualityComparer.Default.Equals(constructed, field.ContainingType))
        {
            return constructed.GetMembers(field.Name).OfType<IFieldSymbol>().Single(candidate => SymbolEqualityComparer.Default.Equals(candidate.OriginalDefinition, field.OriginalDefinition));
        }
        return field;
    }

    // A nullable initializer runs like a plain assignment. Its write is
    // observable, but subsequent field reads remain independent unknowns.
    private static bool IsNullableInitializer(IFieldSymbol field)
    {
        return !field.IsStatic && field.ContainingType.IsReferenceType &&
            CSharpOperationSemantics.ModeledNullableUnderlying(field.Type) != null &&
            CSharpOperationSemantics.HasIndependentFieldStorage(field);
    }

    internal bool CanStoreInitializer(IFieldSymbol field)
    {
        field = BoundField(RepositoryParameterGuard.NotNull(field, nameof(field)));
        return IsNullableInitializer(field) || HasModeledFieldStorage(field);
    }

    private static bool HasModeledFieldStorage(IFieldSymbol field)
    {
        return !field.IsStatic && (field.ContainingType.IsReferenceType || CSharpOperationSemantics.IsModeledStruct(field.ContainingType)) &&
            CSharpOperationSemantics.HasIndependentFieldStorage(field) &&
            (CSharpOperationSemantics.IsScalar(field.Type) || CSharpOperationSemantics.IsReferenceDomain(field.Type) ||
                CSharpOperationSemantics.IsModeledStruct(field.Type));
    }

    private IrMemberId? FieldMember(IFieldSymbol field)
    {
        field = BoundField(field);
        if (!HasModeledFieldStorage(field))
        { return null; }
        // The factory already includes the represented value type in its
        // member key. Use the declaration for the rest: renamed tuples,
        // dynamic/object and two open owners can denote the same slot.
        var definition = field.OriginalDefinition;
        return _factory.GetOrCreateMember(CompilerIdentityBridge.InternSymbol(_factory, definition), _factory.ObjectType,
            s_fieldSiteNames.GetValue(definition, static read => IrFieldSites.Prefix + CompilerIdentityBridge.CreateSymbolDisplay(read)),
            _context.Type(field.Type), false);
    }

    private IrTerm AsObject(IrTerm receiver)
    { return receiver.Type == _factory.ObjectType ? receiver : _factory.Cast(_factory.ObjectType, receiver); }

    // A field increment or compound assignment on `this`, a parameter or a
    // local reads the field (faulting on a null receiver), computes from that
    // approximated value, and writes it back. One on a static reads an
    // unknown value and writes static state.
    private bool IsMutableField(IFieldReferenceOperation field, bool allowUnknownInitializer = false)
    { return IsMutableField(field.Field, field.Instance, allowUnknownInitializer); }

    private bool IsMutableField(IFieldSymbol field, IOperation? instance, bool allowUnknownInitializer = false, bool liftedIncrement = false)
    {
        field = BoundField(field);
        if (field.IsStatic)
        {
            return instance == null && (CSharpOperationSemantics.IsSupportedFieldRead(field) &&
                    CSharpOperationSemantics.IsSupportedFieldWrite(field, _context.Target.ContainingAssembly) ||
                CSharpOperationSemantics.IsStaticFieldReadAfterInitialization(field) &&
                    (IsInitializedStaticWrite(field) || allowUnknownInitializer && MayWriteUnknownInitializedStatic(field)));
        }
        return CSharpOperationSemantics.IsSupportedFieldRead(field) &&
            CSharpOperationSemantics.IsSupportedFieldWrite(field, _context.Target.ContainingAssembly, simpleAssignment: liftedIncrement) &&
            (IsImplicitThis(instance) || instance is IParameterReferenceOperation or ILocalReferenceOperation ||
                liftedIncrement && instance is IPropertyReferenceOperation { Type.IsReferenceType: true });
    }

    // An access to a static member of the current method's own type needs no
    // admission of that type's initializer only when entry into the method
    // already ran it (not inside an inlined instance accessor of a
    // beforefieldinit type, where entry ran no static initialization).
    private bool IsInitializedOwnType(INamedTypeSymbol owner)
    { return !_context.UncheckedTypeInitialization && SymbolEqualityComparer.Default.Equals(_context.Target.ContainingType, owner); }

    // A store into a mutable static of a type whose initializer is admitted,
    // or of the caller's own type (whose entry classification covers it).
    // Every read of a static, before or after, is an unknown value, so no
    // value the initializer left is assumed past the store.
    internal bool IsInitializedStaticWrite(IFieldSymbol field, bool simpleAssignment = false)
    {
        field = BoundField(RepositoryParameterGuard.NotNull(field, nameof(field)));
        if (ShadowCallSkeleton || !field.IsStatic)
        { return false; }
        // Only the declaring class's explicit static constructor can assign
        // a readonly field. The ordinary static store records the write, and
        // the RHS still runs first, including any calls or faults.
        if (field.IsReadOnly)
        {
            // Compare the containing symbols, including type arguments, so a
            // generic cache can only write the field of its own instantiation.
            return simpleAssignment && _context.Target is { MethodKind: MethodKind.StaticConstructor, IsImplicitlyDeclared: false } &&
                IsInitializedOwnType(field.ContainingType) && field.ContainingType.TypeKind == TypeKind.Class &&
                !field.IsImplicitlyDeclared && CSharpOperationSemantics.IsReferenceDomain(field.Type) &&
                CSharpOperationSemantics.IsStaticFieldReadAfterInitialization(field);
        }
        return CSharpOperationSemantics.IsStaticFieldWriteAfterInitialization(field, _context.Target.ContainingAssembly, simpleAssignment) &&
            (TypeInitializationFree?.Invoke(field.ContainingType) == true || IsInitializedOwnType(field.ContainingType));
    }

    // A store into a mutable static of another type with an explicit static
    // constructor (no beforefieldinit), which runs at the store site.
    private bool MayWriteUnknownInitializedStatic(IFieldSymbol field, bool simpleAssignment = false)
    {
        field = BoundField(field);
        return !ShadowCallSkeleton && field.IsStatic && UnknownStaticInitializer != null &&
            field.ContainingType.StaticConstructors.Any(static constructor => !constructor.IsImplicitlyDeclared) &&
            CSharpOperationSemantics.IsStaticFieldWriteAfterInitialization(field, _context.Target.ContainingAssembly, simpleAssignment);
    }

    private TotalBodyValue FieldMutation(IOperation operation, IFieldReferenceOperation field, IrBlockId block, int depth,
        bool captured = false)
    { RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block)); return FieldMutation(operation, field, field.Field, field.Instance, block, depth, captured); }

    // `access` is the field or auto-property reference being mutated.
    private TotalBodyValue FieldMutation(IOperation operation, IOperation access, IFieldSymbol field, IOperation? instance,
        IrBlockId block, int depth, bool captured = false)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        if (field.IsStatic && !ShadowCallSkeleton && !CSharpOperationSemantics.IsSupportedFieldRead(field) &&
            TypeInitializationFree?.Invoke(field.ContainingType) != true && !IsInitializedOwnType(field.ContainingType))
        {
            if (UnknownStaticInitializer?.Invoke(field.ContainingType) is not { } initializer)
            { return Approximate(operation, block, FrontendAbstention.UnsupportedOperationKind); }
            block = EmitOpaqueCall(operation, initializer, [], block, null, IrOpaqueCallEffects.All).Continuation;
        }
        var old = FieldRead(access, field, instance, block, depth, captured, out var receiver);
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
            // Both the receiver and its old field value precede the RHS. The
            // RHS can replace either, including by writing through an alias.
            var held = Pin(access, old);
            if (receiver != null)
            { receiver = Pin(instance!, receiver, held.Continuation); }
            var right = LowerBodyValue(update.Value, held.Continuation, depth + 1);
            if (!right.Classification.IsExact)
            { return Approximate(operation, right.Continuation, right.Classification.Abstention); }
            next = ApplyDelegateUpdate(update, held.Value, right);
        }
        // A captured target of another object is read here, after the right-hand
        // side branched, so its null check would come too late.
        else if ((!captured || IsImplicitThis(instance)) && AdmitStringAppend(operation))
        {
            var held = Pin(access, old);
            // The right-hand side may assign the variable that names the receiver.
            if (receiver != null)
            { receiver = Pin(instance!, receiver, held.Continuation); }
            next = AppendString((ICompoundAssignmentOperation)operation, held.Value, held.Continuation, depth);
        }
        else
        {
            var compound = (ICompoundAssignmentOperation)operation;
            var right = LowerBodyValue(compound.Value, old.Continuation, depth + 1);
            if (!right.Classification.IsExact)
            { return Approximate(operation, right.Continuation, right.Classification.Abstention); }
            var rule = CompoundRule(compound, old.Value, right.Value, right.Continuation);
            next = ApplyClassifiedRule(operation, rule, right.Continuation);
        }
        if (next.Classification.IsExact)
        {
            var stored = ApplyRule(operation, CSharpOperationSemantics.FieldWrite(_factory, next.Value, receiver), next.Continuation);
            var region = field.IsStatic ? IrWriteRegion.Static :
                instance is IParameterReferenceOperation ? IrWriteRegion.Parameter : IrWriteRegion.Field;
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
    { RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block)); return FieldWrite(assignment, field.Field, field.Instance, block, depth, captured); }

    private TotalBodyValue FieldWrite(ISimpleAssignmentOperation assignment,
        IFieldSymbol field, IOperation? instance, IrBlockId block, int depth, bool captured = false)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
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
        // C# captures the receiver before evaluating the RHS, but faults on a
        // null receiver only after the RHS has finished evaluating. For a
        // static field of another type with an explicit static constructor,
        // C# evaluates the RHS first and runs the constructor before storing.
        var right = LowerBodyValue(assignment.Value, block, depth + 1);
        if (!right.Classification.IsExact)
        { return right; }
        var storeBlock = right.Continuation;
        if (field.IsStatic && !ShadowCallSkeleton && !IsInitializedOwnType(field.ContainingType) &&
            !CSharpOperationSemantics.IsSupportedFieldWrite(BoundField(field), _context.Target.ContainingAssembly, simpleAssignment: true) &&
            !IsInitializedStaticWrite(field, simpleAssignment: true))
        {
            if (UnknownStaticInitializer?.Invoke(field.ContainingType) is not { } initializer)
            { return Approximate(assignment, storeBlock, FrontendAbstention.UnsupportedOperationKind); }
            storeBlock = EmitOpaqueCall(assignment, initializer, [], storeBlock, null, IrOpaqueCallEffects.All).Continuation;
        }
        var result = ApplyRule(assignment,
            CSharpOperationSemantics.FieldWrite(_factory, right.Value, receiver), storeBlock);
        var region = field.IsStatic ? IrWriteRegion.Static :
            instance is IParameterReferenceOperation ? IrWriteRegion.Parameter : IrWriteRegion.Field;
        Store(result.Continuation, ReceiverWriteSite(assignment, instance), region, field,
            receiver ?? (captured ? null : ImplicitReceiver(instance)), right.Value);
        return result;
    }

    // The backing field a plain assignment to an auto-property of a type
    // parameter or a modeled struct stores: through its setter or init
    // accessor, or, for a get-only one, in a constructor of its type.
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

    // The modeled `this`, when the field belongs to it. A capture of a field
    // of `this` reads at a different time than C# does, so it stays approximate.
    private IrTerm? ImplicitReceiver(IOperation? instance)
    { return IsImplicitThis(instance) ? _context.ReceiverValue() : null; }

    // A modeled field of an object is stored with its value; any other field
    // write is an effect site only.
    private void Store(IrBlockId block, OperationId site, IrWriteRegion region, IFieldSymbol field, IrTerm? receiver, IrTerm value)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        RepositoryParameterGuard.ThrowIfInvalid(site.IsDefault, nameof(site));
        if (receiver != null && region is IrWriteRegion.Field or IrWriteRegion.Parameter && FieldMember(field) is { } member)
        {
            var storedType = _factory.GetMemberInfo(member).ReturnType;
            // The null conversion was bound against the generic declaration.
            // A null value can be stored directly in the closed reference slot.
            if (storedType != value.Type && value is IrNullTerm && CSharpOperationSemantics.IsReferenceDomain(field.Type))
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

    // Even when the value is outside the heap model, preserve the receiver.
    // A parameter may have been reassigned or bound to the caller's own this.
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
        return FreshReceiver && IsImplicitThis(instance) ||
            instance != null && !IsImplicitThis(instance) && CSharpOperationSemantics.IsFreshReceiver(instance.Syntax, _context.Compilation)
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
        // The compiler splices this call's arguments into an enclosing `+`
        // chain, or into a string-only interpolation's concatenation, whose
        // operand count then decides its overload and allocation.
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

    // A modeled scalar fault can obtain its exception message from resources.
    // Resource lookup can run arbitrary culture callbacks before the typed
    // exception is thrown. Keep these effects inside the scalar fault guard.
    internal IrBlockId ScalarExceptionResourceEffects(IInvocationOperation operation, ImmutableArray<IrTerm> values, IrBlockId block)
    {
        RepositoryParameterGuard.RequireInitialized(values.IsDefault, nameof(values), "Array must be initialized.");
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        if (!ShadowCallSkeleton)
        {
            // This hook is reached only through an admitted scalar model. Its
            // fault guard validates the input before a concrete runtime probe
            // can select the already-completed resource path during replay.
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
        // Shadow graphs retain scoped external effects without admitting a
        // metadata call. The same approximation also permits callback throws.
        var throws = _context.Temporary(_factory.BooleanType);
        _builder!.Havoc(block, _context.OpaqueCallSite(operation, IrOpaqueCallEffects.All,
            CompilerIdentityBridge.CreateSymbolDisplay(operation.TargetMethod)),
            IrHavocKind.Variables, IrHavocOrigin.Approximation, throws);
        return ApplyRule(operation, new TotalScalarRule(_factory.Boolean(false),
            [new(IrExceptionKind.Unknown, _factory.Variable(throws))], FrontendSubsetClassification.Exact), block).Continuation;
    }

    // The cached value can be exact even when initializing its runtime cache
    // may allocate. Keep that boundary at the executed call, not on the value.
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
            // Shadow graphs admit only source calls. Keep this external
            // effect boundary scoped for the source effect fixpoint.
            var unknown = _context.Temporary(_factory.BooleanType);
            _builder!.Havoc(block, _context.OpaqueCallSite(operation, model.Effects, CompilerIdentityBridge.CreateSymbolDisplay(method)), IrHavocKind.Variables, IrHavocOrigin.Approximation, unknown);
            return;
        }
        RepositoryParameterGuard.RequireInitialized(arguments.IsDefault, nameof(arguments), "Array must be initialized.");

        var member = OpaqueCallMember(method, arguments, null, out var display);
        _builder!.CallSnapshot(block, _context.OpaqueCallSite(operation, model.Effects, display), null, member, null, arguments);
    }

    // The runtime rejects an array longer than its maximum element count with
    // OutOfMemoryException, whatever memory is free. .NET Framework's limit for
    // arrays of elements wider than a byte (0x7FEFFFFF) is the smallest. That
    // exception has no modeled kind, so a longer array may fault as an
    // approximation: no proof can rely on its creation, and no concrete
    // refutation is drawn from it.
    private const int SmallestMaximumArrayLength = 0x7FEFFFFF;

    private IrBlockId ExceedsMaximumArrayLength(IOperation operation, IOperation size, IrTerm length, IrBlockId block)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        if (size.ConstantValue is { HasValue: true, Value: <= SmallestMaximumArrayLength })
        { return block; }
        return MayFault(operation, _factory.Binary(IrBinaryOperator.GreaterThan, length,
            _factory.Integer(SmallestMaximumArrayLength)), IrOpaqueCallSite.BeyondMaximumArrayLength, block);
    }

    // Where `beyond` holds, the runtime may throw an exception with no modeled
    // kind. The choice is an approximation, so no concrete refutation is drawn
    // from it; its site declares that it only selects that throw, which keeps
    // the source effect summary's other facets known.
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

    private TotalBodyValue ApplyRule(IOperation operation, TotalScalarRule rule, IrBlockId block,
        Func<IrBlockId, IrBlockId>? beforeThrow = null)
    {
        rule = RepositoryParameterGuard.ValidateInitialized(rule, rule.Value is null, nameof(rule), "Value must be initialized.");

        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        foreach (var fault in rule.Throws)
        {
            var thrown = _builder!.CreateBlock("throw");
            var normal = _builder.CreateBlock("normal");
            var site = _context.Site(operation);
            _builder.Branch(block, site, fault.Condition, thrown, normal);
            thrown = beforeThrow?.Invoke(thrown) ?? thrown;
            _builder.Throw(thrown, site, fault.Kind, ExceptionTarget?.Invoke(fault.Kind, site) ?? _exceptionalExit);
            block = normal;
        }
        return Capture(operation, new(rule.Value, block, rule.Classification));
    }

    private TotalBodyValue Lazy(IBinaryOperation operation, IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        if (operation.OperatorMethod != null || operation.IsLifted)
        {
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

    // capturedTarget: the capture that holds the variable's value read before
    // a branching right-hand side ran, which is the value the operator reads.
    private TotalBodyValue Compound(ICompoundAssignmentOperation operation, IrVarId target, IrBlockId block, int depth,
        IFlowCaptureReferenceOperation? capturedTarget = null)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        RepositoryParameterGuard.ThrowIfInvalid(target.IsDefault, nameof(target));
        if (CSharpOperationSemantics.IsStringAppend(operation))
        { return StringAppend(operation, target, block, depth, capturedTarget); }
        if (operation.OperatorMethod is { } userOperator)
        {
            return UserCompound(operation, userOperator, target, block, depth) ??
                Approximate(operation, block, FrontendAbstention.UnsupportedMutation);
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

    // `x op= y` with a user-defined static operator is `x = op(x, y)`: x is
    // read before y runs and the operator's result is stored. The call is that
    // of the binary operator, inlined from source or opaque from another
    // assembly. An operator that needs a conversion around the call, takes an
    // operand by reference or declares a precondition stays unsupported: no
    // claim checks a precondition at a compound assignment. Null, before
    // anything is emitted, when the operator is not admitted.
    private TotalBodyValue? UserCompound(ICompoundAssignmentOperation operation, IMethodSymbol method, IrVarId target,
        IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        if (operation.IsLifted ||
            operation.InConversion is { Exists: true, IsIdentity: false } ||
            operation.OutConversion is { Exists: true, IsIdentity: false } ||
            method.MethodKind != MethodKind.UserDefinedOperator || !method.IsStatic || method.IsAbstract || method.IsVirtual ||
            method.ReturnsByRef || method.ReturnsByRefReadonly || method.Parameters.Length != 2 ||
            method.Parameters.Any(static parameter => parameter.RefKind != RefKind.None) ||
            !SymbolEqualityComparer.Default.Equals(method.Parameters[0].Type, operation.Target.Type) ||
            !SymbolEqualityComparer.Default.Equals(method.Parameters[1].Type, operation.Value.Type) ||
            !SymbolEqualityComparer.Default.Equals(method.ReturnType, operation.Target.Type))
        { return null; }
        var called = method.DeclaringSyntaxReferences.IsEmpty
            ? MetadataCallee?.Invoke(method) == null
                ? MetadataOperatorCall(operation, method, operation.Target, operation.Value, null, block, depth)
                : null
            : SourceOperator?.Invoke(operation, method, [operation.Target, operation.Value], block, depth);
        if (called is { Classification.IsExact: true } result)
        { StoreLocal(operation, operation.Target, target, result); }
        return called;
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

    // Delegate.Combine and Delegate.Remove return an operand unchanged when
    // either operand is null. Otherwise the runtime can allocate and reject
    // different delegate types, even through the same variant static type.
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
        // Combining two non-null delegates always produces a non-null delegate.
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
        // Constant division/remainder is emitted as a value. Re-evaluating it
        // as a runtime operator can invent faults: MinValue % -1 folds to zero,
        // whereas the same remainder with runtime operands can overflow.
        if (operation is IBinaryOperation { OperatorKind: BinaryOperatorKind.Divide or BinaryOperatorKind.Remainder } &&
            operation.ConstantValue.HasValue && CSharpOperationSemantics.IsScalar(operation.Type))
        {
            value = CSharpOperationSemantics.Literal(_factory, operation.Type, operation.ConstantValue.Value);
            return true;
        }
        // Opaque constants have no literal; LowerBodyValue approximates them.
        value = operation.ConstantValue.HasValue && CSharpOperationSemantics.IsOpaqueDomain(operation.Type) ? null : operation switch
        {
            ILiteralOperation literal => CSharpOperationSemantics.Literal(_factory, literal.Type!, literal.ConstantValue.Value),
            IDefaultValueOperation when _context.KnownScalarType(operation.Type) is { } scalar =>
                CSharpOperationSemantics.Literal(_factory, scalar, null),
            // A type parameter the frame specializes to a reference type or a
            // modeled struct defaults to null.
            IDefaultValueOperation when _context.SpecializesToNullDefault(operation.Type) =>
                _factory.Null(_context.Type(operation.Type)),
            IDefaultValueOperation when !CSharpOperationSemantics.IsOpaqueDomain(operation.Type) =>
                CSharpOperationSemantics.Literal(_factory, operation.Type!, null),
            // Null stands for default(S) of a modeled struct.
            IDefaultValueOperation when CSharpOperationSemantics.IsModeledStruct(operation.Type) =>
                _factory.Null(_context.Type(operation.Type)),
            // So does a `default` literal converted to one.
            IConversionOperation when CSharpOperationSemantics.IsModeledStruct(operation.Type) && IsDefaultLiteral(operation) =>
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

    // A caller local or parameter that a ref or out argument can be written
    // back to: not a ref local, and not captured by the root closure, whose
    // field copy a direct write would leave stale.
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
        if (CSharpOperationSemantics.IsIntercepted(operation, _context.Compilation))
        { return FrontendAbstention.UnsupportedInvocationShape; }
        var known = CSharpOperationSemantics.Operations.TryGetValue(operation.Kind, out var decision);
        var admission = decision.Admission;
        if (!known || admission == TotalOperationAdmission.Invalid)
        { return known ? FrontendAbstention.InvalidOperation : FrontendAbstention.UnknownOperationKind; }
        if (admission == TotalOperationAdmission.Incomplete)
        {
            // `this` is a value only once the receiver is modeled, and a property pattern's input only inside that pattern.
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
        // Roslyn types a foreach's iteration-variable assignment by nothing;
        // its target's type is its value's.
        var type = operation is ISimpleAssignmentOperation { Type: null } untyped ? untyped.Target.Type : operation.Type;
        return CSharpOperationSemantics.IsValueDomain(type) ||
            operation is IParameterReferenceOperation input && CSharpOperationSemantics.IsJaggedArrayInput(input.Parameter) ||
            operation is ILocalReferenceOperation local &&
                (CSharpOperationSemantics.IsJaggedPatternLocal(local.Local) || CSharpOperationSemantics.IsFreshJaggedResultLocal(local.Local)) ||
            operation is ISimpleAssignmentOperation { Target: ILocalReferenceOperation { IsDeclaration: true } declaration } &&
                CSharpOperationSemantics.IsFreshJaggedResultLocal(declaration.Local) ||
            CSharpOperationSemantics.IsJaggedResultExpression(operation) && CSharpOperationSemantics.HasFreshJaggedReturn(_context.Target) ||
            operation is IParameterReferenceOperation { Parameter: { RefKind: RefKind.None, Type.TypeKind: TypeKind.Dynamic } } ||
            type?.TypeKind == TypeKind.Dynamic && AllowOpaqueCalls && _context.UsesAsyncDynamicStorage &&
                operation is ILocalReferenceOperation { Local.RefKind: RefKind.None } or
                    ISimpleAssignmentOperation { IsRef: false, Target: ILocalReferenceOperation { Local.RefKind: RefKind.None } } ||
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
    // Scalar comparisons, null tests and simple list patterns test one
    // evaluated value without running a conversion, call or fault.
    private IrTerm? BuiltInPattern(IPatternOperation pattern, ITypeSymbol input, IrTerm value, int depth, IrBlockId? block = null)
    {
        Spend?.Invoke();
        if (depth >= 256 || !SymbolEqualityComparer.Default.Equals(pattern.InputType, input) ||
            !SymbolEqualityComparer.Default.Equals(pattern.NarrowedType, input))
        { return null; }

        if (pattern is IDiscardPatternOperation)
        { return _factory.Boolean(true); }

        if ((CSharpOperationSemantics.IsReferenceDomain(input) || CSharpOperationSemantics.IsJaggedVector(input)) &&
            pattern is IConstantPatternOperation { Value.ConstantValue: { HasValue: true, Value: null } })
        { return _factory.Binary(IrBinaryOperator.Equal, value, _factory.Null(value.Type)); }

        // `s is "text"` compares content and is false for null.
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

    // A bare slice separates fixed offsets from the start and end. Guard the
    // reads with short-circuiting tests so null and short arrays never fault.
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
        // An element is available only after the full list has matched, including its length.
        if (bindings != null)
        {
            foreach (var (item, local, element) in bindings)
            { BindPatternLocal(item, local, _factory.Conditional(matches, element, Default(elementType)), block); }
        }
        return matches;
    }

    // String list patterns check null and length before testing characters.
    // A bare slice needs no substring. A character test has the same unknown
    // content as a string index read, without its out-of-range exception.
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
            // Like a string index read, the bound code unit has unknown content.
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

    // True for `null`, false for `not null`, otherwise none.
    private static bool? NullPatternPolarity(IPatternOperation pattern)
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
