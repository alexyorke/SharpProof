using System.Globalization;
using SharpProof.Worker.Protocol;

namespace SharpProof.Gates.Corpus;

// Corpus execution and evidence presentation policies have different units.
// Keep their names distinct even when values happen to match another budget.
internal static class CorpusExecutionDefaults
{
    internal const int MaximumWallTimeSeconds = 300;
    internal const int MaximumReportedDiagnostics = 25;
    internal const int MaximumEmissionDiagnostics = 5;
    internal const int MaximumWorkerDiagnosticItems = 8;
    internal const int MaximumDiagnosticIdentityCharacters = 512;
    internal const int MaximumAllocationOracleBodyBytes = 65_536;
    internal const int AllocationWarmupInvocations = 3;
    internal const int AllocationMeasuredInvocations = 32;
    internal const int MaximumOracleSolverParallelism = 4;
    // Under Coverlet coverage instrumentation on a 4-vCPU CI runner, a single
    // corpus method can briefly exceed the 10 s default wall budget even though
    // its deterministic rlimit is well within bounds. Give corpus/oracle runs
    // enough wall-clock headroom without changing QueryRlimit or MethodRlimit.
    internal const int DefaultMethodWallTimeMilliseconds = 60_000;

    // Bounds in-process native Z3 oracle verification to the container slot
    // budget assigned to this test host (SHARPPROOF_TEST_PROJECT_PARALLELISM),
    // preventing parallel NUnit fixtures from multiplying concurrent Z3 heaps
    // inside a memory-capped CI container while keeping standalone CLI runs wide.
    internal static SemaphoreSlim OracleVerificationSlots { get; } = new(ResolveProcessSolverParallelism());

    internal static int ResolveProcessSolverParallelism(string? configuredParallelism = null, int? processorCount = null)
    {
        var raw = configuredParallelism ?? Environment.GetEnvironmentVariable("SHARPPROOF_TEST_PROJECT_PARALLELISM");
        if (!string.IsNullOrWhiteSpace(raw) &&
            int.TryParse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var configured) &&
            configured > 0)
        {
            return Math.Min(MaximumOracleSolverParallelism, configured);
        }

        var availableProcessors = processorCount ?? Environment.ProcessorCount;
        return Math.Min(MaximumOracleSolverParallelism, Math.Max(1, availableProcessors));
    }

    internal static WorkerBudgets ResolveDefaultWorkerBudgets()
    {
        return new()
        {
            MaxParallelism = ResolveProcessSolverParallelism(),
            MethodWallTimeMilliseconds = DefaultMethodWallTimeMilliseconds
        };
    }
}
