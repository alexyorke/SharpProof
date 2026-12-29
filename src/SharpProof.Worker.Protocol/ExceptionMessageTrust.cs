namespace SharpProof.Worker.Protocol;

internal static class ExceptionMessageTrust
{
    internal const string AssumptionPrefix = "exception-messages-v1:";

    internal const string FactLabel = "exception-messages";

    internal static string AssumptionId(string callableId)
    {
        RepositoryParameterGuard.NotNull(callableId, nameof(callableId));
        return AssumptionPrefix + callableId;
    }
}
