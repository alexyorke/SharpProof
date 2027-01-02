using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;
using SharpProof.Ir;

namespace SharpProof.Frontend;

internal static partial class CSharpOperationSemantics
{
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
            !(IsValueDomain(array) || IsAdmittedArray(array)))
        { return false; }
        if (!IsFrameworkSpanType(span, compilation))
        { return false; }
        return conversion.OperatorMethod is null ||
            conversion.OperatorMethod is { Name: "op_Implicit" } method &&
            SymbolEqualityComparer.Default.Equals(method.ContainingType, span);
    }

    internal static bool IsFrameworkSpanType(ITypeSymbol? type, Compilation? compilation)
    {
        return IsBoundFrameworkType(type, "System.Span`1", compilation) ||
            IsBoundFrameworkType(type, "System.ReadOnlySpan`1", compilation);
    }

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

internal sealed partial class RoslynTotalExpressionLowerer
{
    private TotalBodyValue? SpanConversion(IConversionOperation conversion, IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        if (!AllowOpaqueCalls || RootBody?.Invoke() == false || InConstructionInitializer?.Invoke() == true)
        { return null; }
        var compilation = _context.Compilation ?? conversion.SemanticModel?.Compilation;
        var arraySpan = CSharpOperationSemantics.IsArraySpan(conversion, compilation);
        if (!arraySpan && !CSharpOperationSemantics.IsSpanToReadOnlySpan(conversion, compilation) &&
            !CSharpOperationSemantics.IsStringSpan(conversion, compilation))
        { return null; }
        var operand = LowerBodyValue(conversion.Operand, block, depth + 1);
        if (!operand.Classification.IsExact)
        { return Approximate(conversion, operand.Continuation, operand.Classification.Abstention); }
        var current = operand.Continuation;
        if (arraySpan && conversion.Type is INamedTypeSymbol { Arity: 1 } span &&
            CSharpOperationSemantics.IsBoundFrameworkType(span, "System.Span`1", compilation))
        { current = GuardArrayCompatibility(conversion, span.TypeArguments[0], current, operand.Value); }
        return Capture(conversion, new(Unknown(conversion, current, _context.Type(conversion.Type)), current, FrontendSubsetClassification.Exact));
    }
}
