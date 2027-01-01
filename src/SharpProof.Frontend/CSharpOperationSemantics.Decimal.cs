namespace SharpProof.Frontend;

internal static partial class CSharpOperationSemantics
{
    internal static ImmutableArray<IrExceptionKind> DecimalFaults(BinaryOperatorKind kind, IOperation right, IOperation? left = null)
    {
        var lhs = left?.ConstantValue is { HasValue: true, Value: decimal x } ? x : (decimal?)null;
        var rhs = right.ConstantValue is { HasValue: true, Value: decimal y } ? y : (decimal?)null;
        // Decimal's range is symmetric. A result bounded by either operand's magnitude fits,
        // including a remainder, whose magnitude never exceeds that of its dividend.
        var overflow = kind switch
        {
            BinaryOperatorKind.Add or BinaryOperatorKind.Subtract => lhs != 0m && rhs != 0m,
            BinaryOperatorKind.Multiply => lhs is not (>= -1m and <= 1m) && rhs is not (>= -1m and <= 1m),
            BinaryOperatorKind.Divide => lhs != 0m && rhs is not (<= -1m or >= 1m or 0m),
            _ => false
        };
        var zero = kind is BinaryOperatorKind.Divide or BinaryOperatorKind.Remainder && rhs is null or 0m;
        return (zero, overflow) switch
        {
            (true, true) => [IrExceptionKind.DivideByZero, IrExceptionKind.Overflow],
            (true, false) => [IrExceptionKind.DivideByZero],
            (false, true) => [IrExceptionKind.Overflow],
            _ => []
        };
    }
}
