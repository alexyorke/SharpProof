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
            !IsByRefPropertyValueUse(access, isReadOnlyRef: true) || literal.Value.Length > maximumIndexedBytes)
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

    private bool IsByRefPropertyValueUse(IOperation element, bool isReadOnlyRef)
    {
        IOperation current = element;
        while (current.Parent is IParenthesizedOperation parenthesized)
        { current = parenthesized; }
        var parent = current.Parent;
        if (!IsValueUse(current) ||
            parent is IVariableDeclaratorOperation { Symbol.RefKind: not RefKind.None } ||
            parent is IFlowCaptureOperation capture &&
                (_context.IsReferenceReturnCapture(capture.Id) ||
                    _context.IsStoreTargetCapture(capture.Id) && !(element is IPropertyReferenceOperation span && IsAdmittedSpanElement(span)) ||
                    _context.IsCompoundTargetCapture(capture.Id) && !(element is IPropertyReferenceOperation compound && (IsAdmittedSpanElement(compound) || IsAdmittedSpanEnumeratorCurrent(compound)))))
        { return false; }
        if (element.Type!.IsReferenceType || CSharpOperationSemantics.IsScalar(element.Type) ||
            CSharpOperationSemantics.IsFloatingPoint(element.Type))
        { return true; }
        if (parent is IFieldReferenceOperation or IPropertyReferenceOperation or IInvocationOperation)
        {
            return IsValueUse(parent) &&
                !(parent.Parent is IFlowCaptureOperation memberCapture &&
                    (_context.IsStoreTargetCapture(memberCapture.Id) || _context.IsCompoundTargetCapture(memberCapture.Id) ||
                        _context.IsReferenceReturnCapture(memberCapture.Id))) &&
                parent switch
                {
                    IFieldReferenceOperation { Field: { IsStatic: false, RefKind: RefKind.None, IsFixedSizeBuffer: false } } field =>
                        field.Instance == current && (isReadOnlyRef || field.Field.IsReadOnly ||
                            field.Type is { IsReadOnly: true } or { IsReferenceType: true } ||
                            CSharpOperationSemantics.IsScalar(field.Type)),
                    IPropertyReferenceOperation { Property: { IsStatic: false, ReturnsByRef: false, ReturnsByRefReadonly: false, GetMethod: { } getter } } property =>
                        property.Instance == current && (isReadOnlyRef || getter.IsReadOnly || getter.ContainingType.IsReadOnly),
                    IInvocationOperation { TargetMethod: { IsStatic: false, RefKind: RefKind.None } method } call =>
                        call.Instance == current && (method.IsReadOnly || method.ContainingType.IsReadOnly ||
                            isReadOnlyRef && !CSharpOperationSemantics.IsModeledStruct(element.Type!)),
                    _ => false
                };
        }
        return parent is null or IArgumentOperation or IReturnOperation or IVariableInitializerOperation or
                IConversionOperation or IBinaryOperation or IUnaryOperation or ICoalesceOperation or
                IConditionalOperation or IInterpolationOperation or IArrayInitializerOperation or
                ICollectionExpressionOperation or ITupleOperation ||
            parent is ISimpleAssignmentOperation assignment && assignment.Value == current ||
            parent is IDeconstructionAssignmentOperation deconstruction && deconstruction.Value == current ||
            parent is IIsPatternOperation pattern && pattern.Value == current;
    }

    private TotalBodyValue? SpanElement(IOperation operation, IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        var target = operation switch
        {
            IPropertyReferenceOperation access => access,
            ISimpleAssignmentOperation { IsRef: false } store => store.Target,
            IIncrementOrDecrementOperation step => step.Target,
            ICompoundAssignmentOperation compound => compound.Target,
            _ => null
        };
        if (target is IImplicitIndexerReferenceOperation
            { IndexerSymbol: IPropertySymbol { GetMethod: { ReturnsByRef: true } indexer } } implicitTarget &&
            CSharpOperationSemantics.IsBoundFrameworkType(indexer.ContainingType, "System.Span`1", _context.Compilation ?? implicitTarget.SemanticModel?.Compilation) &&
            ImplicitIndexerAccess(implicitTarget, block, depth, forMutation: true) is { } old)
        { return MutateDereference(operation, indexer, block, depth, IrOpaqueCallEffects.Writes, old); }
        var element = target switch
        {
            IPropertyReferenceOperation property => property,
            IFlowCaptureReferenceOperation captured => _context.CapturedProperty(captured),
            _ => null
        };
        if (element == null)
        { return null; }
        var isSpanElement = IsAdmittedSpanElement(element);
        if (!isSpanElement && !IsAdmittedSpanEnumeratorCurrent(element))
        { return null; }
        var getter = element.Property.GetMethod!;
        var read = operation is IPropertyReferenceOperation;
        if (read ? !IsByRefPropertyValueUse(element, getter.ReturnsByRefReadonly) : !getter.ReturnsByRef)
        { return null; }
        if (target is IFlowCaptureReferenceOperation capture)
        {
            // The capture already evaluated the getter before the branching RHS.
            if (operation is ISimpleAssignmentOperation && isSpanElement)
            { return MutateDereference(operation, getter, block, depth, IrOpaqueCallEffects.Writes); }
            if (operation is ICompoundAssignmentOperation)
            { return MutateDereference(operation, getter, block, depth, IrOpaqueCallEffects.Writes,
                new(_factory.Variable(_context.Capture(capture.Id, element.Type)), block, FrontendSubsetClassification.Exact)); }
            return null;
        }
        var previous = isSpanElement
            ? LowerSpanElement(element, block, depth)
            : LowerSpanEnumeratorCurrent(element, block, depth);
        return read ? previous : MutateDereference(operation, getter, block, depth, IrOpaqueCallEffects.Writes, previous);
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

    private TotalBodyValue MutateDereference(IOperation operation, IMethodSymbol getter, IrBlockId block, int depth,
        IrOpaqueCallEffects effects, TotalBodyValue? previous = null, IrTerm? retained = null)
    {
        if (previous is { } old)
        {
            if (!old.Classification.IsExact)
            { return Approximate(operation, old.Continuation, old.Classification.Abstention); }
            block = old.Continuation;
        }
        var next = operation is ISimpleAssignmentOperation simple
            ? LowerBodyValue(simple.Value, block, depth + 1)
            : UpdateValue(operation, previous!.Value.Value, block, depth);
        if (!next.Classification.IsExact)
        { return Approximate(operation, next.Continuation, next.Classification.Abstention); }
        var written = EmitOpaqueCall(operation, getter, retained == null ? [next.Value] : [retained, next.Value],
            next.Continuation, null, effects).Continuation;
        return MutationResult(operation, previous?.Value ?? next.Value, next.Value, written);
    }
}
