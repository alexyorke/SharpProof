namespace SharpProof.Frontend;

internal sealed partial class RoslynTotalExpressionLowerer
{
    private TotalBodyValue CaughtException(ICaughtExceptionOperation caught, IrBlockId block)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        var value = _context.Temporary(_context.Type(caught.Type));
        _builder!.Havoc(block, _context.Site(caught), IrHavocKind.Variables, IrHavocOrigin.Approximation, value);
        return new(_factory.Variable(value), block, FrontendSubsetClassification.Exact);
    }
}
