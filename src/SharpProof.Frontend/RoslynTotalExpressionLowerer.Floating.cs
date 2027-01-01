namespace SharpProof.Frontend;

internal sealed partial class RoslynTotalExpressionLowerer
{
    private TotalBodyValue? InlineArrayRead(IInlineArrayAccessOperation access, IrBlockId block, int depth)
    {
        if (!AllowOpaqueCalls || RootBody?.Invoke() != true || InConstructionInitializer?.Invoke() == true ||
            !(CSharpOperationSemantics.IsScalar(access.Type) || CSharpOperationSemantics.IsFloatingPoint(access.Type)) ||
            !IsValueUse(access) || access.Parent is IFlowCaptureOperation capture &&
                (_context.IsStoreTargetCapture(capture.Id) || _context.IsCompoundTargetCapture(capture.Id)))
        { return null; }
        var address = LowerInlineArrayAddress(access, block, readOnly: true, depth);
        if (!address.Classification.IsExact)
        { return address; }
        var storage = access.Instance;
        while (storage is IFieldReferenceOperation { Field: { IsStatic: false, RefKind: RefKind.None }, Instance: { } owner })
        {
            Spend?.Invoke();
            storage = owner;
        }
        var site = storage is IParameterReferenceOperation or IInstanceReferenceOperation
            ? _context.StateReadSite(access) : _context.StaticReadSite(access);
        var value = _context.Temporary(_context.Type(access.Type));
        _builder!.Havoc(address.Continuation, site, IrHavocKind.Variables, IrHavocOrigin.Approximation, value);
        return new(_factory.Variable(value), address.Continuation, FrontendSubsetClassification.Exact);
    }

    private IrVariableTerm Unknown(IOperation operation, IrBlockId block, IrTypeId type)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        RepositoryParameterGuard.ThrowIfInvalid(type.IsDefault, nameof(type));
        var unknown = _context.Temporary(type);
        _builder!.Havoc(block, _context.Site(operation), IrHavocKind.Variables, IrHavocOrigin.Approximation, unknown);
        return _factory.Variable(unknown);
    }

    private TotalScalarRule IncrementRule(IIncrementOrDecrementOperation operation, IrTerm old, IrBlockId block)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        return OpaqueNumericRule(operation, block, old.Type) ?? CSharpOperationSemantics.Increment(_factory, operation, old);
    }

    private TotalScalarRule CompoundRule(ICompoundAssignmentOperation operation, IrTerm old, IrTerm right, IrBlockId block)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        return OpaqueNumericRule(operation, block, old.Type, right.Type) ??
            CSharpOperationSemantics.Compound(_factory, operation, old, right, _context.Compilation?.Options.CheckOverflow);
    }

    private TotalScalarRule? NativeIntegerRule(IOperation operation, IrBlockId block, IrTypeId? storage, IrTypeId? operand)
    {
        var (left, right, kind, isChecked) = operation switch
        {
            IBinaryOperation { IsLifted: false, OperatorMethod: null } binary =>
                (binary.LeftOperand.Type, binary.RightOperand.Type, binary.OperatorKind, binary.IsChecked),
            ICompoundAssignmentOperation
            {
                IsLifted: false, OperatorMethod: null, InConversion.IsIdentity: true, OutConversion.IsIdentity: true
            } compound =>
                (compound.Target.Type, compound.Value.Type, compound.OperatorKind, compound.IsChecked),
            IIncrementOrDecrementOperation { IsLifted: false, OperatorMethod: null } increment =>
                (increment.Target.Type, increment.Type, BinaryOperatorKind.None, increment.IsChecked),
            IUnaryOperation
            {
                IsLifted: false, OperatorMethod: null,
                OperatorKind: UnaryOperatorKind.Plus or UnaryOperatorKind.Minus or UnaryOperatorKind.BitwiseNegation
            } unary =>
                (unary.Operand.Type, unary.Type, BinaryOperatorKind.None, unary.IsChecked && unary.OperatorKind == UnaryOperatorKind.Minus),
            _ => default
        };
        if (left is not { IsNativeIntegerType: true, SpecialType: SpecialType.System_IntPtr or SpecialType.System_UIntPtr } ||
            right == null || right.SpecialType != (CSharpOperationSemantics.IsShift(kind) ? SpecialType.System_Int32 : left.SpecialType) ||
            operation.Type is not { } result)
        { return null; }

        var ordered = kind is BinaryOperatorKind.LessThan or BinaryOperatorKind.LessThanOrEqual or
            BinaryOperatorKind.GreaterThan or BinaryOperatorKind.GreaterThanOrEqual;
        if (ordered ? result.SpecialType != SpecialType.System_Boolean :
            !AllowOpaqueCalls || result.SpecialType != left.SpecialType ||
            storage is { } old && old != _context.Type(result) || operand is { } supplied && supplied != _context.Type(right))
        { return null; }

        // A native value may be at an endpoint of either pointer width.
        var divides = kind is BinaryOperatorKind.Divide or BinaryOperatorKind.Remainder;
        var overflow = divides ? left.SpecialType == SpecialType.System_IntPtr
            : isChecked && (kind == BinaryOperatorKind.None || CSharpOperationSemantics.RequiresCheckedArithmetic(kind));
        ImmutableArray<TotalThrow> faults = divides ? [new(IrExceptionKind.DivideByZero, Unknown(operation, block))] : [];
        if (overflow)
        { faults = faults.Add(new(IrExceptionKind.Overflow, Unknown(operation, block))); }
        return new(Unknown(operation, block, _context.Type(result)), faults, FrontendSubsetClassification.Exact);
    }

    private TotalBodyValue? FloatingPattern(IIsPatternOperation operation, IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        if (!CSharpOperationSemantics.IsFloatingPoint(operation.Value.Type) ||
            !CSharpOperationSemantics.IsFloatingValuePattern(operation.Pattern, 0))
        { return null; }
        var input = LowerBodyValue(operation.Value, block, depth + 1);
        return input.Classification.IsExact
            ? new(Unknown(operation, input.Continuation, _factory.BooleanType), input.Continuation, FrontendSubsetClassification.Exact)
            : Approximate(operation, input.Continuation, input.Classification.Abstention);
    }
}
