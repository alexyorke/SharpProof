using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;
using SharpProof.Ir;

namespace SharpProof.Frontend;

// A string given by value to a ReadOnlySpan<char> parameter, in the body being
// verified. The framework conversion does not allocate or throw, and gives an
// empty span for null. The string is evaluated, then nothing is known of the
// span, not even its length, which would need an assumption.
//
// Only an argument is admitted, so the span is never held in a variable. A
// callee keeps its earlier handling, so what a root can expand does not change.
internal sealed partial class RoslynTotalExpressionLowerer
{
    private TotalBodyValue? StringSpanArgument(IConversionOperation conversion, IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        if (!AllowOpaqueCalls || RootBody?.Invoke() == false || InConstructionInitializer?.Invoke() == true ||
            conversion.Parent is not IArgumentOperation { Parameter.RefKind: RefKind.None } ||
            !CSharpOperationSemantics.IsStringSpan(conversion, _context.Compilation))
        { return null; }
        var text = LowerBodyValue(conversion.Operand, block, depth + 1);
        if (!text.Classification.IsExact)
        { return Approximate(conversion, text.Continuation, text.Classification.Abstention); }
        var span = _context.Temporary(_context.Type(conversion.Type));
        _builder!.Havoc(text.Continuation, _context.Site(conversion), IrHavocKind.Variables, IrHavocOrigin.Approximation, span);
        return Capture(conversion, new(_factory.Variable(span), text.Continuation, FrontendSubsetClassification.Exact));
    }
}
