namespace SharpProof.Ir;

internal static class IrExceptionKindFacts
{
    internal static string MetadataName(IrExceptionKind kind)
    {
        return kind switch
        {
            IrExceptionKind.DivideByZero => "System.DivideByZeroException",
            IrExceptionKind.Overflow => "System.OverflowException",
            IrExceptionKind.NullReference => "System.NullReferenceException",
            IrExceptionKind.IndexOutOfRange => "System.IndexOutOfRangeException",
            IrExceptionKind.ArgumentOutOfRange => "System.ArgumentOutOfRangeException",
            IrExceptionKind.InvalidCast => "System.InvalidCastException",
            IrExceptionKind.Argument => "System.ArgumentException",
            IrExceptionKind.Unknown or IrExceptionKind.Explicit => "System.Exception",
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };
    }

    internal static IrExceptionKind? FromException(Exception exception)
    {
        ArgumentNullGuard.NotNull(exception, nameof(exception));
        return exception switch
        {
            DivideByZeroException => IrExceptionKind.DivideByZero,
            OverflowException => IrExceptionKind.Overflow,
            NullReferenceException => IrExceptionKind.NullReference,
            IndexOutOfRangeException => IrExceptionKind.IndexOutOfRange,
            ArgumentOutOfRangeException when exception.GetType() == typeof(ArgumentOutOfRangeException) => IrExceptionKind.ArgumentOutOfRange,
            InvalidCastException => IrExceptionKind.InvalidCast,
            ArgumentException when exception.GetType() == typeof(ArgumentException) => IrExceptionKind.Argument,
            _ => null
        };
    }
}
