using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;
using SharpProof.Ir;

namespace SharpProof.Frontend;

internal static partial class CSharpOperationSemantics
{
    // An implicit conversion from a one-dimensional array to Span<T> or
    // ReadOnlySpan<T>. Before C# 14 this calls the framework op_Implicit; C# 14
    // makes it a built-in span conversion with no operator method.
    internal static bool IsArraySpan(IOperation value, Compilation? compilation)
    {
        value = RepositoryParameterGuard.NotNull(value, nameof(value));
        if (value is not IConversionOperation
            {
                IsTryCast: false,
                Conversion.IsImplicit: true,
                Operand.Type: IArrayTypeSymbol { IsSZArray: true } array,
                Type: INamedTypeSymbol { Arity: 1 } span
            } conversion ||
            !IsValueDomain(array))
        { return false; }
        var isSpan = IsBoundFrameworkType(span, "System.Span`1", compilation);
        var isReadOnlySpan = !isSpan && IsBoundFrameworkType(span, "System.ReadOnlySpan`1", compilation);
        if (!isSpan && !isReadOnlySpan)
        { return false; }
        return conversion.OperatorMethod is null ||
            conversion.OperatorMethod is { Name: "op_Implicit" } method &&
            SymbolEqualityComparer.Default.Equals(method.ContainingType, span);
    }

    // An implicit conversion from Span<T> to ReadOnlySpan<T>.
    internal static bool IsSpanToReadOnlySpan(IOperation value, Compilation? compilation)
    {
        value = RepositoryParameterGuard.NotNull(value, nameof(value));
        return value is IConversionOperation
        {
            IsTryCast: false,
            Conversion.IsImplicit: true,
            Operand.Type: INamedTypeSymbol { Arity: 1 } source,
            Type: INamedTypeSymbol { Arity: 1 } target
        } conversion &&
            IsBoundFrameworkType(source, "System.Span`1", compilation) &&
            IsBoundFrameworkType(target, "System.ReadOnlySpan`1", compilation) &&
            (conversion.OperatorMethod is null ||
                conversion.OperatorMethod is { Name: "op_Implicit" } method &&
                SymbolEqualityComparer.Default.Equals(method.ContainingType, source));
    }
}

// Implicit conversions from T[] to Span<T> / ReadOnlySpan<T>, and from Span<T>
// to ReadOnlySpan<T>, in the verified body. None of these allocates. Converting
// a non-null covariant array to mutable Span<T> may throw
// ArrayTypeMismatchException; ReadOnlySpan<T> and Span<T> over value-type or
// sealed elements never throw.
internal sealed partial class RoslynTotalExpressionLowerer
{
    private TotalBodyValue? ArrayOrSpanConversion(IConversionOperation conversion, IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        if (!AllowOpaqueCalls || RootBody?.Invoke() == false || InConstructionInitializer?.Invoke() == true)
        { return null; }
        var compilation = _context.Compilation ?? conversion.SemanticModel?.Compilation;
        var arraySpan = CSharpOperationSemantics.IsArraySpan(conversion, compilation);
        if (!arraySpan && !CSharpOperationSemantics.IsSpanToReadOnlySpan(conversion, compilation))
        { return null; }
        var operand = LowerBodyValue(conversion.Operand, block, depth + 1);
        if (!operand.Classification.IsExact)
        { return Approximate(conversion, operand.Continuation, operand.Classification.Abstention); }
        var current = operand.Continuation;
        if (arraySpan && conversion.Type is INamedTypeSymbol { Arity: 1 } span &&
            CSharpOperationSemantics.IsBoundFrameworkType(span, "System.Span`1", compilation) &&
            CSharpOperationSemantics.ArrayStoreNeedsCompatibility(span.TypeArguments[0]))
        {
            // Constructing a mutable Span<T> over a non-null array whose runtime
            // element type is more derived than T throws ArrayTypeMismatchException.
            var mismatch = And(_factory.Binary(IrBinaryOperator.NotEqual, operand.Value, _factory.Null(operand.Value.Type)),
                Unknown(conversion, current));
            current = ApplyRule(conversion, new TotalScalarRule(_factory.Boolean(true),
                [new(IrExceptionKind.Unknown, mismatch)], FrontendSubsetClassification.Exact), current).Continuation;
        }
        return Capture(conversion, new(Unknown(conversion, current, _context.Type(conversion.Type)), current, FrontendSubsetClassification.Exact));
    }
}
