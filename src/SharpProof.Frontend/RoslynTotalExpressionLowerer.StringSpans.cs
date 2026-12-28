using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;
using SharpProof.Ir;

namespace SharpProof.Frontend;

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
