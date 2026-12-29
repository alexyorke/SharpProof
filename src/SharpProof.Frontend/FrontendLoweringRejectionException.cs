namespace SharpProof.Frontend;

internal sealed class FrontendLoweringRejectionException(FrontendAbstention reason) : Exception
{
    internal FrontendAbstention Reason { get; } = reason;
}
