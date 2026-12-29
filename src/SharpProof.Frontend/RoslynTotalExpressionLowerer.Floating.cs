namespace SharpProof.Frontend;

internal sealed partial class RoslynTotalExpressionLowerer
{
    private bool IsNonThrowingOpaqueOperator(IOperation operation)
    {
        if (AllowOpaqueCalls && CSharpOperationSemantics.IsNativeBitwiseOperation(operation))
        { return true; }
        return operation switch
        {
            IBinaryOperation binary => CSharpOperationSemantics.IsFloatingBinary(binary) ||
                CSharpOperationSemantics.IsNativeIntegerComparison(binary),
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
        var normal = ApplyRule(access, guard, index.Continuation).Continuation;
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
        if (AllowOpaqueCalls && operation is
            {
                IsLifted: false, OperatorMethod: null,
                Type: { IsNativeIntegerType: true, SpecialType: SpecialType.System_IntPtr or SpecialType.System_UIntPtr } type,
                Target.Type: { IsNativeIntegerType: true } target
            } && type.SpecialType == target.SpecialType && old.Type == _context.Type(type))
        {
            // The opaque value may be at an endpoint on either supported pointer width.
            ImmutableArray<TotalThrow> faults = operation.IsChecked
                ? [new(IrExceptionKind.Overflow, Unknown(operation, block))]
                : [];
            return new(Unknown(operation, block, old.Type), faults, FrontendSubsetClassification.Exact);
        }
        if (CSharpOperationSemantics.IsDecimalIncrement(operation))
        { return DecimalRule(operation, old.Type, [IrExceptionKind.Overflow], block); }
        return CSharpOperationSemantics.IsFloatingIncrement(operation)
            ? new(Unknown(operation, block, old.Type), [], FrontendSubsetClassification.Exact)
            : CSharpOperationSemantics.Increment(_factory, operation, old);
    }

    private TotalScalarRule CompoundRule(ICompoundAssignmentOperation operation, IrTerm old, IrTerm right, IrBlockId block)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        if (AllowOpaqueCalls && NativeCompoundRule(operation, old, right, block) is { } native)
        { return native; }
        if (CSharpOperationSemantics.IsDecimalCompound(operation, AllowOpaqueCalls))
        { return DecimalRule(operation, old.Type, CSharpOperationSemantics.DecimalFaults(operation.OperatorKind, operation.Value), block); }
        return CSharpOperationSemantics.IsFloatingCompound(operation, AllowOpaqueCalls)
            ? new(Unknown(operation, block, old.Type), [], FrontendSubsetClassification.Exact)
            : CSharpOperationSemantics.Compound(_factory, operation, old, right, _context.Compilation?.Options.CheckOverflow);
    }

    private TotalScalarRule? NativeCompoundRule(ICompoundAssignmentOperation operation, IrTerm old, IrTerm right, IrBlockId block)
    {
        if (operation is not
            {
                IsLifted: false, OperatorMethod: null, InConversion.IsIdentity: true, OutConversion.IsIdentity: true,
                Target.Type: { IsNativeIntegerType: true, SpecialType: SpecialType.System_IntPtr or SpecialType.System_UIntPtr } target,
                Value.Type: { } operand
            } || operation.Type?.SpecialType != target.SpecialType || old.Type != _context.Type(target) ||
            right.Type != _context.Type(operand) || (CSharpOperationSemantics.IsShift(operation.OperatorKind)
                ? operand.SpecialType != SpecialType.System_Int32
                : operand.SpecialType != target.SpecialType))
        { return null; }

        // The native operands are opaque, so preserve each possible fault before writing the updated value.
        ImmutableArray<TotalThrow> faults;
        switch (operation.OperatorKind)
        {
            case BinaryOperatorKind.Add or BinaryOperatorKind.Subtract or BinaryOperatorKind.Multiply:
                faults = operation.IsChecked ? [new(IrExceptionKind.Overflow, Unknown(operation, block))] : [];
                break;
            case BinaryOperatorKind.Divide or BinaryOperatorKind.Remainder:
                var zero = new TotalThrow(IrExceptionKind.DivideByZero, Unknown(operation, block));
                faults = target.SpecialType == SpecialType.System_IntPtr
                    ? [zero, new(IrExceptionKind.Overflow, Unknown(operation, block))]
                    : [zero];
                break;
            case BinaryOperatorKind.And or BinaryOperatorKind.Or or BinaryOperatorKind.ExclusiveOr:
            case BinaryOperatorKind.LeftShift or BinaryOperatorKind.RightShift or BinaryOperatorKind.UnsignedRightShift:
                faults = [];
                break;
            default:
                return null;
        }
        return new(Unknown(operation, block, old.Type), faults, FrontendSubsetClassification.Exact);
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
