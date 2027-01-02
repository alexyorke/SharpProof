namespace SharpProof.Frontend;

internal static partial class CSharpOperationSemantics
{
    internal static ImmutableArray<IrExceptionKind> DecimalFaults(BinaryOperatorKind kind, IOperation right, IOperation? left = null)
    {
        var lhs = left?.ConstantValue is { HasValue: true, Value: decimal x } ? x : (decimal?)null;
        var rhs = right.ConstantValue is { HasValue: true, Value: decimal y } ? y : (decimal?)null;
        var faults = ImmutableArray.CreateBuilder<IrExceptionKind>();
        if (kind is BinaryOperatorKind.Divide or BinaryOperatorKind.Remainder && rhs is null or 0m) { faults.Add(IrExceptionKind.DivideByZero); }
        // A remainder's magnitude is below the divisor's, so only magnitude-growing operations can overflow.
        var overflow = kind switch
        {
            BinaryOperatorKind.Add or BinaryOperatorKind.Subtract => lhs != 0m && rhs != 0m,
            BinaryOperatorKind.Multiply => lhs is not (>= -1m and <= 1m) && rhs is not (>= -1m and <= 1m),
            BinaryOperatorKind.Divide => lhs != 0m && rhs is not (<= -1m or >= 1m or 0m),
            _ => false
        };
        if (overflow) { faults.Add(IrExceptionKind.Overflow); }
        return faults.ToImmutable();
    }
}
