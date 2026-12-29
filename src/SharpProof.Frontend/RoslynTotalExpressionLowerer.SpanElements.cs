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
        if (access is { Arguments.IsEmpty: true, Property.Name: "Length", Type.SpecialType: SpecialType.System_Int32 })
        {
            var length = System.Text.Encoding.UTF8.GetByteCount(literal.Value);
            return new(_factory.Integer(length), block, FrontendSubsetClassification.Exact);
        }
        if (access is { Arguments.IsEmpty: true, Property.Name: "IsEmpty", Type.SpecialType: SpecialType.System_Boolean })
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

    private bool IsSpanElementValue(IPropertyReferenceOperation element)
    {
        var parent = element.Parent;
        var keepsReference = parent is IArgumentOperation { Parameter.RefKind: not RefKind.None } or
                ISimpleAssignmentOperation { IsRef: true } or IAddressOfOperation ||
            parent is null or IReturnOperation && (_context.Target.ReturnsByRef || _context.Target.ReturnsByRefReadonly);
        return !keepsReference && (element.Type!.IsReferenceType || CSharpOperationSemantics.IsScalar(element.Type) ||
            CSharpOperationSemantics.IsFloatingPoint(element.Type) ||
            parent is null or IArgumentOperation or IReturnOperation ||
            parent is ISimpleAssignmentOperation assignment && assignment.Value == element);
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
        return operation switch
        {
            IPropertyReferenceOperation element when IsAdmittedSpanElement(element) && IsSpanElementValue(element) =>
                LowerSpanElement(element, block, depth),
            ISimpleAssignmentOperation { IsRef: false, Target: IPropertyReferenceOperation element } store when
                IsAdmittedSpanElement(element) => SpanElementUpdate(store, element.Property.GetMethod!, LowerSpanElement(element, block, depth), depth),
            ISimpleAssignmentOperation { IsRef: false, Target: IFlowCaptureReferenceOperation target } captured when
                _context.CapturedProperty(target) is { } element && IsAdmittedSpanElement(element) =>
                SpanElementWrite(captured, element.Property.GetMethod!, captured.Value, block, depth),
            IIncrementOrDecrementOperation { Target: IPropertyReferenceOperation element } increment when
                IsAdmittedSpanElement(element) => SpanElementUpdate(increment, element.Property.GetMethod!, LowerSpanElement(element, block, depth), depth),
            ICompoundAssignmentOperation { Target: IPropertyReferenceOperation element } compound when
                IsAdmittedSpanElement(element) => SpanElementUpdate(compound, element.Property.GetMethod!, LowerSpanElement(element, block, depth), depth),
            _ => null
        };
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
        IrBlockId block, int depth)
    {
        var value = LowerBodyValue(assigned, block, depth + 1);
        if (!value.Classification.IsExact)
        { return Approximate(operation, value.Continuation, value.Classification.Abstention); }
        return new(value.Value, WriteSpanElement(operation, getter, value.Value, value.Continuation),
            FrontendSubsetClassification.Exact);
    }

    private IrBlockId WriteSpanElement(IOperation operation, IMethodSymbol getter, IrTerm value, IrBlockId block)
    {
        return EmitOpaqueCall(operation, getter, [value], block, null, IrOpaqueCallEffects.Writes).Continuation;
    }

    private TotalBodyValue SpanElementUpdate(IOperation operation, IMethodSymbol getter, TotalBodyValue old, int depth)
    {
        old = RepositoryParameterGuard.ValidateInitialized(old, old.Value is null || old.Continuation.IsDefault, nameof(old), "Value must be initialized.");
        if (!old.Classification.IsExact)
        { return Approximate(operation, old.Continuation, old.Classification.Abstention); }
        if (operation is ISimpleAssignmentOperation store)
        { return SpanElementWrite(store, getter, store.Value, old.Continuation, depth); }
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
        var written = WriteSpanElement(operation, getter, next.Value, next.Continuation);
        return new(operation is IIncrementOrDecrementOperation { IsPostfix: true } ? old.Value : next.Value, written,
            FrontendSubsetClassification.Exact);
    }
}
