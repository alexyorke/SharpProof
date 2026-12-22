namespace SharpProof.Frontend;

// Built-in float and double operators. IEEE 754 operations never throw and run
// no user code, so once their operands are evaluated in order the result is an
// unknown value. Equality was lowered before the rest and stays admitted
// everywhere; the others are admitted like any newer extension.
internal sealed partial class RoslynTotalExpressionLowerer
{
    private bool IsAdmittedFloatingOperator(IOperation operation)
    {
        return operation switch
        {
            IBinaryOperation binary => CSharpOperationSemantics.IsFloatingBinary(binary) &&
                (binary.OperatorKind is BinaryOperatorKind.Equals or BinaryOperatorKind.NotEquals ||
                    AdmitExtension(CalleeExtension.FloatingAndSpan)),
            IUnaryOperation unary => CSharpOperationSemantics.IsFloatingUnary(unary) && AdmitExtension(CalleeExtension.FloatingAndSpan),
            _ => false
        };
    }

    // A fresh value of the type, about which nothing is assumed.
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
        return CSharpOperationSemantics.IsFloatingIncrement(operation) && AdmitExtension(CalleeExtension.FloatingAndSpan)
            ? new(Unknown(operation, block, old.Type), [], FrontendSubsetClassification.Exact)
            : CSharpOperationSemantics.Increment(_factory, operation, old);
    }

    private TotalScalarRule CompoundRule(ICompoundAssignmentOperation operation, IrTerm old, IrTerm right, IrBlockId block)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        return CSharpOperationSemantics.IsFloatingCompound(operation) && AdmitExtension(CalleeExtension.FloatingAndSpan)
            ? new(Unknown(operation, block, old.Type), [], FrontendSubsetClassification.Exact)
            : CSharpOperationSemantics.Compound(_factory, operation, old, right, _context.Compilation?.Options.CheckOverflow);
    }

    // `x is < 0 or > 1` over a float or a double: the value is evaluated and the match is unknown.
    private TotalBodyValue? FloatingPattern(IIsPatternOperation operation, IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        if (!CSharpOperationSemantics.IsIeeeFloatingPoint(operation.Value.Type) ||
            !CSharpOperationSemantics.IsFloatingValuePattern(operation.Pattern, 0) || !AdmitExtension(CalleeExtension.FloatingAndSpan))
        { return null; }
        var input = LowerBodyValue(operation.Value, block, depth + 1);
        return input.Classification.IsExact
            ? new(Unknown(operation, input.Continuation, _factory.BooleanType), input.Continuation, FrontendSubsetClassification.Exact)
            : Approximate(operation, input.Continuation, input.Classification.Abstention);
    }
}
