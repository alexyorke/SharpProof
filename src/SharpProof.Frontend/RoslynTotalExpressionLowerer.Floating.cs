namespace SharpProof.Frontend;

internal sealed partial class RoslynTotalExpressionLowerer
{
    private static bool IsNonThrowingOpaqueOperator(IOperation operation)
    {
        return operation switch
        {
            IBinaryOperation binary => CSharpOperationSemantics.IsFloatingBinary(binary),
            IUnaryOperation unary => CSharpOperationSemantics.IsFloatingUnary(unary),
            _ => false
        };
    }

    private TotalBodyValue? InlineArrayRead(IInlineArrayAccessOperation access, IrBlockId block, int depth)
    {
        if (!AllowOpaqueCalls || RootBody?.Invoke() != true || InConstructionInitializer?.Invoke() == true ||
            _context.Target is not { MethodKind: MethodKind.PropertyGet, IsStatic: false, ReturnsByRef: false, ReturnsByRefReadonly: false } ||
            access.Instance is not IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance } ||
            access.Argument.Type?.SpecialType != SpecialType.System_Int32 || !CSharpOperationSemantics.IsFloatingPoint(access.Type) ||
            access.Parent is not (IBinaryOperation or IReturnOperation or null) &&
            !(access.Parent is ICompoundAssignmentOperation compound && compound.Value == access))
        { return null; }
        var attribute = _context.Target.ContainingType.GetAttributes().FirstOrDefault(item =>
            CSharpOperationSemantics.IsBoundFrameworkType(item.AttributeClass,
                "System.Runtime.CompilerServices.InlineArrayAttribute", _context.Compilation));
        if (attribute is not { ConstructorArguments.Length: 1 } || attribute.ConstructorArguments[0].Value is not int length || length <= 0)
        { return null; }
        var index = LowerBodyValue(access.Argument, block, depth + 1);
        if (!index.Classification.IsExact)
        { return Approximate(access, index.Continuation, index.Classification.Abstention); }
        var outside = _factory.Binary(IrBinaryOperator.OrElse,
            _factory.Binary(IrBinaryOperator.LessThan, index.Value, _factory.Integer(0)),
            _factory.Binary(IrBinaryOperator.GreaterThanOrEqual, index.Value, _factory.Integer(length)));
        var guard = new TotalScalarRule(_factory.Boolean(true), [new(IrExceptionKind.IndexOutOfRange, outside)],
            FrontendSubsetClassification.Exact);
        var normal = ApplyGuard(access, guard, index.Continuation);
        return new(Unknown(access, normal, _context.Type(access.Type)), normal, FrontendSubsetClassification.Exact);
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
        if (NativeIntegerRule(operation, block, old.Type) is { } native)
        { return native; }
        if (CSharpOperationSemantics.IsDecimalIncrement(operation))
        { return DecimalRule(operation, old.Type, [IrExceptionKind.Overflow], block); }
        return CSharpOperationSemantics.IsFloatingIncrement(operation)
            ? new(Unknown(operation, block, old.Type), [], FrontendSubsetClassification.Exact)
            : CSharpOperationSemantics.Increment(_factory, operation, old);
    }

    private TotalScalarRule CompoundRule(ICompoundAssignmentOperation operation, IrTerm old, IrTerm right, IrBlockId block)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        if (NativeIntegerRule(operation, block, old.Type, right.Type) is { } native)
        { return native; }
        if (CSharpOperationSemantics.IsDecimalCompound(operation, AllowOpaqueCalls))
        { return DecimalRule(operation, old.Type, CSharpOperationSemantics.DecimalFaults(operation.OperatorKind, operation.Value), block); }
        return CSharpOperationSemantics.IsFloatingCompound(operation, AllowOpaqueCalls)
            ? new(Unknown(operation, block, old.Type), [], FrontendSubsetClassification.Exact)
            : CSharpOperationSemantics.Compound(_factory, operation, old, right, _context.Compilation?.Options.CheckOverflow);
    }

    private TotalScalarRule? NativeIntegerRule(IOperation operation, IrBlockId block, IrTypeId? storage = null, IrTypeId? operand = null)
    {
        var (left, right, kind, isChecked) = operation switch
        {
            IBinaryOperation { IsLifted: false, OperatorMethod: null } binary =>
                (binary.LeftOperand.Type, binary.RightOperand.Type, binary.OperatorKind, binary.IsChecked),
            ICompoundAssignmentOperation { IsLifted: false, OperatorMethod: null, InConversion.IsIdentity: true, OutConversion.IsIdentity: true } compound =>
                (compound.Target.Type, compound.Value.Type, compound.OperatorKind, compound.IsChecked),
            IIncrementOrDecrementOperation { IsLifted: false, OperatorMethod: null } increment =>
                (increment.Target.Type, increment.Type, BinaryOperatorKind.None, increment.IsChecked),
            IUnaryOperation { IsLifted: false, OperatorMethod: null, OperatorKind: UnaryOperatorKind.Plus or UnaryOperatorKind.Minus or UnaryOperatorKind.BitwiseNegation } unary =>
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
