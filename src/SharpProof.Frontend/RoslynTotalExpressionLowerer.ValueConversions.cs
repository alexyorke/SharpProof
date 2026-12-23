namespace SharpProof.Frontend;

// A numeric conversion that may change the value: the result is an unknown
// value of the target type, about which nothing is assumed, and where the
// conversion can overflow it may also throw OverflowException.
internal sealed partial class RoslynTotalExpressionLowerer
{
    private TotalBodyValue? ValueChangingConversion(IConversionOperation conversion, IrBlockId block)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        if (!CSharpOperationSemantics.IsValueChangingConversion(conversion) ||
            CSharpOperationSemantics.CheckedContext(conversion, _context.Compilation?.Options.CheckOverflow) is not { } isChecked ||
            !AdmitExtension(CalleeExtension.ValueChangingConversion))
        { return null; }
        var value = Unknown(conversion, block, _context.Type(conversion.Type));
        ImmutableArray<TotalThrow> throws = CSharpOperationSemantics.ConversionMayOverflow(conversion.Operand.Type!, conversion.Type!, isChecked)
            ? [new(IrExceptionKind.Overflow, Unknown(conversion, block, _factory.BooleanType))]
            : [];
        return ApplyClassifiedRule(conversion, new(value, throws, FrontendSubsetClassification.Exact), block);
    }
}
