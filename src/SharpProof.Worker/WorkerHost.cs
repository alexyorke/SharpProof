using SharpProof.Worker.Protocol;

namespace SharpProof.Worker;

internal static class WorkerHost
{
    internal static async Task<WorkerVerifyResponse> VerifyAsync(
        WorkerVerifyRequest request,
        CancellationToken cancellationToken,
        WorkerInputSnapshot? preparedInput = null,
        long? operationStarted = null, SharpProofWorker? ownedWorker = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        var budgets = request.Budgets ?? new WorkerBudgets();
        try
        {
            using var worker = ownedWorker ?? SharpProofWorker.Create(budgets);
            return await worker.VerifyAsync(request, preparedInput, cancellationToken, operationStarted).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not
            OutOfMemoryException and not AggregateException)
        {
            return Failure(exception, budgets);
        }
    }

    internal static WorkerVerifyResponse Failure(Exception exception, WorkerBudgets budgets)
    {
        System.ArgumentNullException.ThrowIfNull(budgets);
        ArgumentNullException.ThrowIfNull(exception);
        var backendUnavailable = IsBackendUnavailable(exception);
        return Failure(
            backendUnavailable
                ? WorkerRunFailureReason.BackendUnavailable
                : WorkerRunFailureReason.InfrastructureFailure,
            [new WorkerProtocolError {
                Code = backendUnavailable ? "backend.unavailable" : "worker.infrastructure",
                Message = (backendUnavailable
                    ? "The native SMT backend is unavailable."
                    : "The worker failed before producing a semantic result.") +
                    " " + SingleLineMessage(exception)
            }],
            budgets);
    }

    internal static string SingleLineMessage(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        return new string(exception.GetBaseException().Message.Select(character =>
            char.IsControl(character) || character is '\u2028' or '\u2029' ? ' ' : character).ToArray());
    }

    internal static WorkerVerifyResponse Failure(
        WorkerRunFailureReason reason,
        IEnumerable<WorkerProtocolError> errors,
        WorkerBudgets budgets)
    {
        System.ArgumentNullException.ThrowIfNull(budgets);
        System.ArgumentNullException.ThrowIfNull(errors);
        return WorkerResultAssembler.Create(
            WorkerResultAssembler.EmptyInputHash, WorkerResultAssembler.EmptyManifest(),
            WorkerRunStatus.Failed, reason, [], [], budgets, WorkerCacheStatus.Disabled, 0, errors);
    }

    internal static bool IsBackendUnavailable(Exception exception)
    {
        System.ArgumentNullException.ThrowIfNull(exception);
        for (Exception? current = exception; current != null; current = current.InnerException)
        {
            if (current is DllNotFoundException or EntryPointNotFoundException or
                BadImageFormatException ||
                IsZ3Exception(current.GetType()))
            {
                return true;
            }
        }
        return false;
    }

    // Runtime source: Microsoft.Z3.Z3Exception from the Microsoft.Z3 assembly. Matched by
    // full name over the base-type chain instead of a compile-time reference so that
    // classification still works when the Z3 assembly itself failed to load, and so that
    // subclasses of Z3Exception count as backend failures.
    private const string Z3ExceptionFullName = "Microsoft.Z3.Z3Exception";

    private static bool IsZ3Exception(Type type)
    {
        for (Type? current = type; current != null; current = current.BaseType)
        {
            if (string.Equals(current.FullName, Z3ExceptionFullName, StringComparison.Ordinal))
            { return true; }
        }
        return false;
    }
}
