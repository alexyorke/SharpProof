namespace SharpProof.Frontend;

internal sealed partial class RoslynTotalExpressionLowerer
{
    private TotalBodyValue? NativeIntegerConversion(IConversionOperation conversion, IrTerm input, IrBlockId block)
    {
        if (conversion is not
            {
                IsTryCast: false, OperatorMethod: null, Operand.Type: { } source, Type: { } target,
                Conversion: { Exists: true, IsUserDefined: false, IsIdentity: false, IsNullable: false }
            })
        { return null; }
        var fromNative = source.SpecialType is SpecialType.System_IntPtr or SpecialType.System_UIntPtr;
        var toNative = target.SpecialType is SpecialType.System_IntPtr or SpecialType.System_UIntPtr;
        if (!fromNative && !toNative ||
            !fromNative && !CSharpOperationSemantics.TryGetScalarInteger(CSharpOperationSemantics.ScalarSpecialType(source), out _) ||
            !toNative && !CSharpOperationSemantics.TryGetScalarInteger(CSharpOperationSemantics.ScalarSpecialType(target), out _))
        { return null; }
        var check = CSharpOperationSemantics.IsEnum(source) || CSharpOperationSemantics.IsEnum(target)
            ? ConversionChecked(conversion) : conversion.IsChecked;
        if (check is not { } isChecked)
        { return null; }

        // A native input is opaque. Its signed or unsigned 64-bit range includes both possible pointer widths.
        var number = fromNative
            ? Unknown(conversion, block, _factory.GetOrCreateIntegerType(64, source.SpecialType == SpecialType.System_IntPtr))
            : input;
        if (!toNative)
        {
            var rule = CSharpOperationSemantics.ConvertInteger(_factory, number, _context.Type(target), isChecked);
            return ApplyClassifiedRule(conversion, rule, block);
        }

        // A conversion to a native integer must keep the overflow paths of both 32-bit and 64-bit executions.
        var signed = target.SpecialType == SpecialType.System_IntPtr;
        var narrow = CSharpOperationSemantics.ConvertInteger(_factory, number, _factory.GetOrCreateIntegerType(32, signed), isChecked);
        var wide = CSharpOperationSemantics.ConvertInteger(_factory, number, _factory.GetOrCreateIntegerType(64, signed), isChecked);
        if (!narrow.Classification.IsExact || !wide.Classification.IsExact)
        { return Approximate(conversion, block, FrontendAbstention.ConversionMayChangeValue); }
        var value = Unknown(conversion, block, _context.Type(target));
        if (narrow.Throws.IsEmpty && wide.Throws.IsEmpty)
        { return new(value, block, FrontendSubsetClassification.Exact); }
        var is32 = Unknown(conversion, block);
        ImmutableArray<TotalThrow> faults = [
            .. narrow.Throws.Select(fault => new TotalThrow(fault.Kind, And(is32, fault.Condition))),
            .. wide.Throws.Select(fault => new TotalThrow(fault.Kind, And(Not(is32), fault.Condition)))];
        return ApplyClassifiedRule(conversion, new(value, faults, FrontendSubsetClassification.Exact), block);
    }

    private TotalBodyValue? ValueChangingConversion(IConversionOperation conversion, IrBlockId block)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        if (!CSharpOperationSemantics.IsValueChangingConversion(conversion) ||
            CSharpOperationSemantics.CheckedContext(conversion, _context.Compilation?.Options.CheckOverflow) is not { } isChecked)
        { return null; }
        var value = Unknown(conversion, block, _context.Type(conversion.Type));
        ImmutableArray<TotalThrow> throws = CSharpOperationSemantics.ConversionMayOverflow(conversion.Operand.Type!, conversion.Type!, isChecked)
            ? [new(IrExceptionKind.Overflow, Unknown(conversion, block, _factory.BooleanType))]
            : [];
        return ApplyClassifiedRule(conversion, new(value, throws, FrontendSubsetClassification.Exact), block);
    }
}
