namespace SharpProof.Frontend;

// Only bounded frontend refusals use this control flow. Callers retain the
// operation identity and choose their existing expression or CFG rejection.
internal sealed class FrontendLoweringRejectionException(FrontendAbstention reason) : Exception
{
    internal FrontendAbstention Reason { get; } = reason;
}
