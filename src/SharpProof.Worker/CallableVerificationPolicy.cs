namespace SharpProof.Worker;

internal static partial class CallableVerificationPolicy
{
    internal static CallableVerificationResult Unknown(
        CompilerCallablePreparation target, WorkerClaimReason claimReason,
        WorkerCallableCoverageReason callableReason)
    {
        ArgumentNullException.ThrowIfNull(target);
        return Result(target, callableReason, CallableClaimResultAssembler.Unknowns(target, claimReason));
    }

    internal static CallableVerificationResult FailedLowering(
        CompilerCallablePreparation target,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (target.FailureReason == WorkerClaimReason.UnsupportedCallable)
        {
            return Unknown(
                target,
                WorkerClaimReason.UnsupportedCallable,
                WorkerCallableCoverageReason.UnsupportedCallable);
        }

        var effectClaims = ImmutableDictionaryCapture.Create(target.EffectClaims,
            static evidence => evidence.ClaimId,
            static evidence => evidence, StringComparer.Ordinal);
        var hasRequires = HasPreconditionAssumption(target);
        var claims = target.Entry.ClaimIds.Select((claimId, index) =>
            claimId is null ? throw new System.ArgumentNullException(nameof(claimId)) : (effectClaims.TryGetValue(claimId, out var evidence) && NativeEffectClaims.IsNative(evidence.ContractKind) &&
                evidence.Certainty != WorkerEffectEvidenceCertainty.TrustedCompleteBoundary
                ? NativeEffectClaims.Unknown(target, claimId, target.FailureReason)
                : effectClaims.TryGetValue(claimId, out evidence)
                ? EffectClaimResultAssembler.Assemble(
                    target,
                    evidence,
                    hasRequires && evidence.Outcome == WorkerClaimOutcome.Refuted
                        ? CallableEntryFeasibility.Unknown(target.FailureReason)
                        : CallableEntryFeasibility.Feasible,
                    cancellationToken)
                : CallableClaimResultAssembler.Unknown(
                    target,
                    index,
                    target.FailureReason))).ToImmutableArray();
        var reason = claims.Length == 0
            ? WorkerCallableCoverageReason.SemanticUnknown
            : WorkerResultAssembler.ProjectCallableReason(claims);
        return Result(target, reason, claims);
    }

    private static bool HasPreconditionAssumption(CompilerCallablePreparation target)
    {
        return target.Entry.Assumptions.Any(static assumption =>
            assumption.Kind == WorkerAssumptionKind.Precondition);
    }

    private static CallableVerificationResult Result(
        CompilerCallablePreparation target, WorkerCallableCoverageReason reason,
        ImmutableArray<WorkerClaimResult> claims)
    {
        RepositoryParameterGuard.RequireInitialized(claims.IsDefault, nameof(claims), "Array must be initialized.");
        return new(
            new WorkerCallableResult
            {
                CallableId = target.Entry.CallableId,
                Coverage = reason == WorkerCallableCoverageReason.None
                    ? WorkerCallableCoverage.Complete
                    : WorkerCallableCoverage.Incomplete,
                Reason = reason,
                Assumptions = [.. target.Entry.Assumptions]
            },
            claims);
    }
}
