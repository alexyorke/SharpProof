namespace SharpProof.Frontend;

internal sealed partial class RoslynTotalExpressionLowerer
{
    // The exception a handler binds is whichever object was thrown: one the
    // runtime raised, one a `throw` expression named, or one an unmodeled callee
    // threw. The IR carries a thrown exception across the edge as a kind, not as
    // an object, so the bound value is unconstrained, as `typeof(X)`'s object is:
    // it may be one the program already holds, so every type test and identity
    // comparison on it stays unknown. That it is never null is not recorded
    // (an assumption in a lowered program must be a user's own), so a read of it
    // keeps its null-reference path. A proof is sound, and a counterexample that
    // reaches this havoc is not replayable, as with an auto-property's field read.
    private TotalBodyValue CaughtException(ICaughtExceptionOperation caught, IrBlockId block)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        var value = _context.Temporary(_context.Type(caught.Type));
        _builder!.Havoc(block, _context.Site(caught), IrHavocKind.Variables, IrHavocOrigin.Approximation, value);
        return new(_factory.Variable(value), block, FrontendSubsetClassification.Exact);
    }
}
