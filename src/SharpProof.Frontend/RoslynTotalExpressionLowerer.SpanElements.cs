namespace SharpProof.Frontend;

internal sealed partial class RoslynTotalExpressionLowerer
{
    private TotalBodyValue? Utf8LiteralRead(IPropertyReferenceOperation access, IUtf8StringOperation literal,
        IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        if (literal.Type is not INamedTypeSymbol { TypeArguments.Length: 1 } type ||
            type.TypeArguments[0].SpecialType != SpecialType.System_Byte ||
            !CSharpOperationSemantics.IsBoundFrameworkType(type, "System.ReadOnlySpan`1", _context.Compilation) ||
            !SymbolEqualityComparer.Default.Equals(type, access.Property.ContainingType) || access.Property.IsStatic)
        { return null; }
        // On the System.ReadOnlySpan`1 literal gated above, the Int32-typed
        // parameterless property is Length and the Boolean-typed one is
        // IsEmpty (both metadata names pinned in System.Private.CoreLib);
        // the result type alone discriminates them.
        if (access is { Arguments.IsEmpty: true, Property.IsIndexer: false, Property.Parameters.IsEmpty: true, Type.SpecialType: SpecialType.System_Int32 })
        {
            var length = System.Text.Encoding.UTF8.GetByteCount(literal.Value);
            return new(_factory.Integer(length), block, FrontendSubsetClassification.Exact);
        }
        if (access is { Arguments.IsEmpty: true, Property.IsIndexer: false, Property.Parameters.IsEmpty: true, Type.SpecialType: SpecialType.System_Boolean })
        { return new(_factory.Boolean(literal.Value.Length == 0), block, FrontendSubsetClassification.Exact); }
        const int maximumIndexedBytes = 128;
        if (access is not { Property.IsIndexer: true, Type.SpecialType: SpecialType.System_Byte, Arguments.Length: 1 } ||
            access.Arguments[0].Value.Type?.SpecialType != SpecialType.System_Int32 ||
            !IsElementValueUse(access) || literal.Value.Length > maximumIndexedBytes)
        { return null; }
        var bytes = System.Text.Encoding.UTF8.GetBytes(literal.Value);
        if (bytes.Length > maximumIndexedBytes)
        { return null; }
        var index = LowerBodyValue(access.Arguments[0].Value, block, depth + 1);
        if (!index.Classification.IsExact)
        { return Approximate(access, index.Continuation, index.Classification.Abstention); }
        var offset = index.Value;
        var outside = Outside(offset, _factory.Integer(0), _factory.Integer(bytes.Length - 1));
        var byteType = _context.Type(access.Type);
        IrTerm value = _factory.Integer(byteType, 0L);
        for (var position = 0; position < bytes.Length; position++)
        {
            Spend?.Invoke();
            var matches = _factory.Binary(IrBinaryOperator.Equal, offset, _factory.Integer(position));
            value = _factory.Conditional(matches, _factory.Integer(byteType, (long)bytes[position]), value);
        }
        return ApplyRule(access, new TotalScalarRule(value, [new(IrExceptionKind.IndexOutOfRange, outside)],
            FrontendSubsetClassification.Exact), index.Continuation);
    }

    internal bool IsAdmittedSpanElement(IPropertyReferenceOperation element)
    {
        element = RepositoryParameterGuard.NotNull(element, nameof(element));
        var compilation = _context.Compilation ?? element.SemanticModel?.Compilation;
        return AllowOpaqueCalls && element is { Instance: not null, Arguments.Length: 1, Property: { IsIndexer: true, IsStatic: false, Parameters.Length: 1 } } &&
            element.Property.Parameters[0].Type.SpecialType == SpecialType.System_Int32 &&
            CSharpOperationSemantics.IsValueDomain(element.Type) &&
            (CSharpOperationSemantics.IsBoundFrameworkType(element.Property.ContainingType, "System.Span`1", compilation) ||
                CSharpOperationSemantics.IsBoundFrameworkType(element.Property.ContainingType, "System.ReadOnlySpan`1", compilation));
    }

    internal bool IsAdmittedSpanEnumeratorCurrent(IPropertyReferenceOperation element)
    {
        element = RepositoryParameterGuard.NotNull(element, nameof(element));
        return AllowOpaqueCalls && IsSpanEnumeratorCurrent(element, _context.Compilation ?? element.SemanticModel?.Compilation);
    }

    // Structural match for the span enumerator element: System.Span`1.Enumerator
    // and System.ReadOnlySpan`1.Enumerator (System.Private.CoreLib) expose
    // exactly one property, Current, whose getter returns by ref / by
    // readonly ref; owner + ref-returning getter identify it without the name.
    private static bool IsSpanEnumeratorCurrent(IPropertyReferenceOperation element, Compilation? compilation)
    {
        return element is
            {
                Instance: not null, Arguments.IsEmpty: true,
                Property: { IsIndexer: false, IsStatic: false, Parameters.IsEmpty: true, GetMethod: { } getter }
            } && (getter.ReturnsByRef || getter.ReturnsByRefReadonly) &&
            CSharpOperationSemantics.IsAdmittedReferenceReturnType(element.Type) &&
            element.Property.ContainingType is INamedTypeSymbol { Name: "Enumerator", Arity: 0, ContainingType: { } owner } &&
            (CSharpOperationSemantics.IsBoundFrameworkType(owner, "System.Span`1", compilation) ||
                CSharpOperationSemantics.IsBoundFrameworkType(owner, "System.ReadOnlySpan`1", compilation));
    }

    private bool IsSpanElementValue(IPropertyReferenceOperation element)
    {
        return IsByRefPropertyValueUse(element, element.Property.GetMethod?.ReturnsByRefReadonly == true);
    }

    private bool IsByRefPropertyValueUse(IPropertyReferenceOperation element, bool isReadOnlyRef)
    {
        IOperation current = element;
        var parent = element.Parent;
        while (parent is IParenthesizedOperation)
        {
            current = parent;
            parent = parent.Parent;
        }
        var keepsReference = parent is IArgumentOperation { Parameter.RefKind: not RefKind.None } or
                ISimpleAssignmentOperation { IsRef: true } or
                IVariableDeclaratorOperation { Symbol.RefKind: not RefKind.None } or
                IVariableInitializerOperation { Parent: IVariableDeclaratorOperation { Symbol.RefKind: not RefKind.None } } or
                IConditionalOperation { IsRef: true } or
                IAddressOfOperation ||
            parent is IFlowCaptureOperation capture && _context.IsStoreTargetCapture(capture.Id) && !IsAdmittedSpanElement(element) ||
            parent is null or IReturnOperation && (_context.Target.ReturnsByRef || _context.Target.ReturnsByRefReadonly);
        if (keepsReference)
        { return false; }
        if (parent is ISimpleAssignmentOperation simple && simple.Target == current ||
            parent is ICompoundAssignmentOperation compound && compound.Target == current ||
            parent is IIncrementOrDecrementOperation step && step.Target == current ||
            parent is ICoalesceAssignmentOperation coalesce && coalesce.Target == current)
        { return false; }
        if (element.Type!.IsReferenceType || CSharpOperationSemantics.IsScalar(element.Type) ||
            CSharpOperationSemantics.IsFloatingPoint(element.Type))
        { return true; }
        if (!isReadOnlyRef && parent is IFieldReferenceOperation or IPropertyReferenceOperation or IInvocationOperation &&
            IsAdmittedSpanEnumeratorCurrent(element))
        { return CanReadCurrentMember(current, parent); }
        return parent is null or IArgumentOperation or IReturnOperation or IVariableInitializerOperation or
                IConversionOperation or IBinaryOperation or IUnaryOperation or ICoalesceOperation or
                IConditionalOperation or IInterpolationOperation or IArrayInitializerOperation or
                ICollectionExpressionOperation or ITupleOperation ||
            parent is ISimpleAssignmentOperation assignment && assignment.Value == current ||
            parent is IDeconstructionAssignmentOperation deconstruction && deconstruction.Value == current ||
            parent is IIsPatternOperation pattern && pattern.Value == current ||
            isReadOnlyRef && (
                parent is IFieldReferenceOperation { Field.IsStatic: false } fieldRead &&
                    fieldRead.Instance == current &&
                    !(fieldRead.Parent is IAssignmentOperation fieldAssign && fieldAssign.Target == fieldRead ||
                        fieldRead.Parent is IIncrementOrDecrementOperation fieldStep && fieldStep.Target == fieldRead ||
                        fieldRead.Parent is IAddressOfOperation or IArgumentOperation { Parameter.RefKind: not RefKind.None }) ||
                parent is IPropertyReferenceOperation { Property: { IsStatic: false, ReturnsByRef: false, ReturnsByRefReadonly: false } } propRead &&
                    propRead.Instance == current &&
                    !(propRead.Parent is IAssignmentOperation propAssign && propAssign.Target == propRead ||
                        propRead.Parent is IIncrementOrDecrementOperation propStep && propStep.Target == propRead ||
                        propRead.Parent is IAddressOfOperation or IArgumentOperation { Parameter.RefKind: not RefKind.None }) ||
                parent is IInvocationOperation { TargetMethod.IsStatic: false } call &&
                    call.Instance == current &&
                    (call.TargetMethod.IsReadOnly || call.TargetMethod.ContainingType.IsReadOnly ||
                        !CSharpOperationSemantics.IsModeledStruct(element.Type)));
    }

    // A writable Current can supply a copy to a read-only member. A capture
    // of a write target or a reference must retain the original element instead.
    private bool CanReadCurrentMember(IOperation current, IOperation member)
    {
        if (!IsValueUse(member) ||
            member.Parent is IFlowCaptureOperation capture &&
                (_context.IsStoreTargetCapture(capture.Id) || _context.IsCompoundTargetCapture(capture.Id) ||
                    _context.IsReferenceReturnCapture(capture.Id)))
        { return false; }
        return member switch
        {
            IFieldReferenceOperation { Field: { IsStatic: false, RefKind: RefKind.None, IsFixedSizeBuffer: false } } field =>
                field.Instance == current && (field.Field.IsReadOnly || field.Type is { IsReadOnly: true } or { IsReferenceType: true } ||
                    CSharpOperationSemantics.IsScalar(field.Type)),
            IPropertyReferenceOperation { Property.GetMethod: { } getter } property =>
                property.Instance == current && IsReadOnlyMember(getter),
            IInvocationOperation call => call.Instance == current && IsReadOnlyMember(call.TargetMethod),
            _ => false
        };

        static bool IsReadOnlyMember(IMethodSymbol method) =>
            !method.IsStatic && method.RefKind == RefKind.None && (method.IsReadOnly || method.ContainingType.IsReadOnly);
    }

    private TotalBodyValue? SpanElement(IOperation operation, IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        var implicitTarget = operation switch
        {
            ISimpleAssignmentOperation { IsRef: false, Target: IImplicitIndexerReferenceOperation store } => store,
            ICompoundAssignmentOperation
            {
                OperatorKind: BinaryOperatorKind.Or, OperatorMethod: null, IsLifted: false,
                Target: IImplicitIndexerReferenceOperation update
            } => update,
            _ => null
        };
        if (implicitTarget is
            {
                Type.SpecialType: SpecialType.System_Byte,
                Argument: IUnaryOperation
                {
                    OperatorKind: UnaryOperatorKind.Hat, OperatorMethod: null,
                    Operand.ConstantValue: { HasValue: true, Value: 1 }
                },
                IndexerSymbol: IPropertySymbol { GetMethod: { ReturnsByRef: true } getter }
            } && CSharpOperationSemantics.IsBoundFrameworkType(getter.ContainingType, "System.Span`1", _context.Compilation ?? implicitTarget.SemanticModel?.Compilation) &&
            ImplicitIndexerRead(implicitTarget, block, depth) is { } old)
        { return SpanElementUpdate(operation, getter, old, depth); }
        // One target resolution for every span-element shape: a captured
        // simple store writes directly; a plain read lowers the element (or
        // enumerator current) as a value use; every other mutation
        // (simple store, increment, compound) reads the old element and
        // updates it through SpanElementUpdate. Span indexer and enumerator
        // current are disjoint (IsIndexer true vs false), so the admitted /
        // current classification is a single branch. Enumerator-current
        // mutations additionally require the writable (by-ref) getter.
        if (operation is ISimpleAssignmentOperation { IsRef: false, Target: IFlowCaptureReferenceOperation target } captured &&
            _context.CapturedProperty(target) is { } capturedElement && IsAdmittedSpanElement(capturedElement))
        { return SpanElementWrite(captured, capturedElement.Property.GetMethod!, captured.Value, block, depth); }
        if (operation is ICompoundAssignmentOperation { Target: IFlowCaptureReferenceOperation compoundTarget } capturedCompound &&
            _context.CapturedProperty(compoundTarget) is { } compoundElement &&
            (IsAdmittedSpanElement(compoundElement) ||
                (IsAdmittedSpanEnumeratorCurrent(compoundElement) && compoundElement.Property.GetMethod!.ReturnsByRef)))
        { return SpanElementUpdate(capturedCompound, compoundElement.Property.GetMethod!,
            new(_factory.Variable(_context.Capture(compoundTarget.Id, compoundElement.Type)), block, FrontendSubsetClassification.Exact), depth); }
        var element = operation switch
        {
            IPropertyReferenceOperation access => access,
            ISimpleAssignmentOperation { IsRef: false, Target: IPropertyReferenceOperation assigned } => assigned,
            IIncrementOrDecrementOperation { Target: IPropertyReferenceOperation stepped } => stepped,
            ICompoundAssignmentOperation { Target: IPropertyReferenceOperation compounded } => compounded,
            _ => null
        };
        if (element == null)
        { return null; }
        var isSpanElement = IsAdmittedSpanElement(element);
        var isEnumeratorCurrent = !isSpanElement && IsAdmittedSpanEnumeratorCurrent(element);
        if (!isSpanElement && !isEnumeratorCurrent)
        { return null; }
        if (operation is IPropertyReferenceOperation)
        {
            if (isSpanElement && IsSpanElementValue(element))
            { return LowerSpanElement(element, block, depth); }
            if (isEnumeratorCurrent && IsByRefPropertyValueUse(element, element.Property.GetMethod!.ReturnsByRefReadonly))
            { return LowerSpanEnumeratorCurrent(element, block, depth); }
            return null;
        }
        if (isEnumeratorCurrent && !element.Property.GetMethod!.ReturnsByRef)
        { return null; }
        var previous = isSpanElement
            ? LowerSpanElement(element, block, depth)
            : LowerSpanEnumeratorCurrent(element, block, depth);
        return SpanElementUpdate(operation, element.Property.GetMethod!, previous, depth);
    }

    internal TotalBodyValue LowerSpanEnumeratorCurrent(IPropertyReferenceOperation element, IrBlockId block, int depth, bool retain = false)
    {
        element = RepositoryParameterGuard.NotNull(element, nameof(element));
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        // A later MoveNext or assignment to the enumerator cannot retarget a ref local.
        var enumerator = retain ? PinStoreReceiver(element.Instance!, block) : LowerBodyValue(element.Instance!, block, depth + 1);
        if (!enumerator.Classification.IsExact)
        { return Approximate(element, enumerator.Continuation, enumerator.Classification.Abstention); }
        return EmitOpaqueCall(element, element.Property.GetMethod!, retain ? [enumerator.Value] : [], enumerator.Continuation, null,
            IrOpaqueCallEffects.Reads | IrOpaqueCallEffects.Throws);
    }

    internal TotalBodyValue LowerSpanElement(IPropertyReferenceOperation element, IrBlockId block, int depth)
    {
        element = RepositoryParameterGuard.NotNull(element, nameof(element));
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        var span = LowerBodyValue(element.Instance!, block, depth + 1);
        if (!span.Classification.IsExact)
        { return Approximate(element, span.Continuation, span.Classification.Abstention); }
        var index = LowerBodyValue(element.Arguments[0].Value, span.Continuation, depth + 1);
        if (!index.Classification.IsExact)
        { return Approximate(element, index.Continuation, index.Classification.Abstention); }
        return EmitOpaqueCall(element, element.Property.GetMethod!, [index.Value], index.Continuation, null,
            IrOpaqueCallEffects.Reads | IrOpaqueCallEffects.Throws);
    }

    private TotalBodyValue SpanElementWrite(IOperation operation, IMethodSymbol getter, IOperation assigned,
        IrBlockId block, int depth, IrTerm? retained = null)
    {
        var value = LowerBodyValue(assigned, block, depth + 1);
        if (!value.Classification.IsExact)
        { return Approximate(operation, value.Continuation, value.Classification.Abstention); }
        return new(value.Value, WriteSpanElement(operation, getter, value.Value, value.Continuation, retained),
            FrontendSubsetClassification.Exact);
    }

    private IrBlockId WriteSpanElement(IOperation operation, IMethodSymbol getter, IrTerm value, IrBlockId block, IrTerm? retained = null)
    {
        return EmitOpaqueCall(operation, getter, retained == null ? [value] : [retained, value], block, null, IrOpaqueCallEffects.Writes).Continuation;
    }

    private TotalBodyValue SpanElementUpdate(IOperation operation, IMethodSymbol getter, TotalBodyValue old, int depth, IrTerm? retained = null)
    {
        old = RepositoryParameterGuard.ValidateInitialized(old, old.Value is null || old.Continuation.IsDefault, nameof(old), "Value must be initialized.");
        if (!old.Classification.IsExact)
        { return Approximate(operation, old.Continuation, old.Classification.Abstention); }
        if (operation is ISimpleAssignmentOperation store)
        { return SpanElementWrite(store, getter, store.Value, old.Continuation, depth, retained); }
        TotalBodyValue next;
        if (operation is IIncrementOrDecrementOperation increment)
        { next = ApplyClassifiedRule(operation, IncrementRule(increment, old.Value, old.Continuation), old.Continuation); }
        else
        {
            var compound = (ICompoundAssignmentOperation)operation;
            var right = LowerBodyValue(compound.Value, old.Continuation, depth + 1);
            if (!right.Classification.IsExact)
            { return Approximate(operation, right.Continuation, right.Classification.Abstention); }
            next = ApplyClassifiedRule(operation, CompoundRule(compound, old.Value, right.Value, right.Continuation), right.Continuation);
        }
        if (!next.Classification.IsExact)
        { return next; }
        var written = WriteSpanElement(operation, getter, next.Value, next.Continuation, retained);
        return new(operation is IIncrementOrDecrementOperation { IsPostfix: true } ? old.Value : next.Value, written,
            FrontendSubsetClassification.Exact);
    }
}
