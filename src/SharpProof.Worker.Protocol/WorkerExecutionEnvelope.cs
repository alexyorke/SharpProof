namespace SharpProof.Worker.Protocol;

internal static class WorkerExecutionEnvelope
{
    public const long MaximumProducerElapsedMilliseconds = 922337203685477L;
    public const int CleanupReserveMilliseconds = 100;

    public static long MaximumElapsedMilliseconds(
        WorkerVerifyRequest request,
        int terminationGraceMilliseconds)
    {
        _ = ArgumentNullGuard.NotNull(request, nameof(request));
        if (terminationGraceMilliseconds <= 0 ||
            terminationGraceMilliseconds > WorkerLauncherDefaults.MaximumTerminationGraceMilliseconds)
        {
            throw new ArgumentOutOfRangeException(nameof(terminationGraceMilliseconds));
        }

        if (!WorkerProtocolJson.Validate(request).IsValid)
        {
            throw new ArgumentException("The request authority is invalid.", nameof(request));
        }

        if (request.Budgets.ProjectWallTimeMilliseconds == 0)
        {
            return MaximumProducerElapsedMilliseconds;
        }

        return checked((long)request.Budgets.ProjectWallTimeMilliseconds +
            Math.Max(1, terminationGraceMilliseconds - CleanupReserveMilliseconds));
    }
}
