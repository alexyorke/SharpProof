namespace SharpProof.Worker;

internal static class NativeEffectSiteVerifier
{
    internal static Task<PassiveCallableCheckResult> VerifyAsync(CompilerCallablePreparation preparation,
        WorkerBudgets budgets, CancellationToken cancellationToken, MethodResourceBudget? resourceBudget = null)
    { System.ArgumentNullException.ThrowIfNull(budgets, nameof(budgets)); System.ArgumentNullException.ThrowIfNull(preparation, nameof(preparation)); return VerifySitesAsync(preparation, budgets, WorkerEffectContractKind.ZeroAllocations, resourceBudget, cancellationToken); }

    internal static Task<PassiveCallableCheckResult> VerifyPurityAsync(CompilerCallablePreparation preparation,
        WorkerBudgets budgets, CancellationToken cancellationToken, MethodResourceBudget? resourceBudget = null)
    { System.ArgumentNullException.ThrowIfNull(budgets, nameof(budgets)); System.ArgumentNullException.ThrowIfNull(preparation, nameof(preparation)); return VerifySitesAsync(preparation, budgets, WorkerEffectContractKind.EnforcePure, resourceBudget, cancellationToken); }

    internal static Task<PassiveCallableCheckResult> VerifyCapabilitiesAsync(CompilerCallablePreparation preparation,
        WorkerBudgets budgets, CancellationToken cancellationToken, MethodResourceBudget? resourceBudget = null)
    { return VerifySitesAsync(preparation, budgets, WorkerEffectContractKind.AllowedCapabilities, resourceBudget, cancellationToken); }

    internal static async Task<PassiveCallableCheckResult> VerifyCapabilityProjectionAsync(
        PassiveCallableCandidate candidate, WorkerEffectCapabilitySet allowed, WorkerBudgets budgets,
        CancellationToken cancellationToken, MethodResourceBudget? resourceBudget = null)
    {
        ArgumentNullGuard.NotNull(candidate, nameof(candidate));
        ArgumentNullGuard.NotNull(budgets, nameof(budgets));
        if (candidate.Requires.Any(clause => TotalCallableVerifier.ExceedsDepth(clause.Value, clause.Safe, budgets.MaximumExpressionDepth)))
        { return Unknown(WorkerClaimReason.UnsupportedExpression); }
        if (!PassiveCallableVcBuilder.TryBuild(candidate, out var plan, out var failure, cancellationToken))
        { return Unknown(failure); }
        await using var solver = new PassiveCallableSolver(plan!, budgets.QueryRlimit, budgets.MethodRlimit, resourceBudget);
        var entry = await solver.VerifyEntryAsync(cancellationToken).ConfigureAwait(false);
        if (entry.Outcome is not RefutedOutcome)
        { return entry; }
        return await solver.VerifyCapabilitiesAsync((allowed & WorkerEffectCapabilitySet.Synchronization) != 0,
            effects => (Capabilities(effects) & ~allowed) != 0, cancellationToken).ConfigureAwait(false);
    }

    internal static WorkerEffectCapabilitySet Capabilities(IrOpaqueCallEffects effects)
    {
        if (IrOpaqueCallSite.Capabilities(effects) is { } declared)
        { return (WorkerEffectCapabilitySet)declared; }
        if (effects == IrOpaqueCallEffects.All)
        { return WorkerEffectCapabilitySet.AllKnown; }
        var capabilities = WorkerEffectCapabilitySet.None;
        if ((effects & IrOpaqueCallEffects.InputOutput) != 0)
        { capabilities |= WorkerEffectCapabilitySet.IO; }
        if ((effects & IrOpaqueCallEffects.Synchronizes) != 0)
        { capabilities |= WorkerEffectCapabilitySet.Synchronization; }
        if ((effects & IrOpaqueCallEffects.NativeCode) != 0)
        { capabilities |= WorkerEffectCapabilitySet.NativeInterop; }
        if ((effects & IrOpaqueCallEffects.Reflection) != 0)
        { capabilities |= WorkerEffectCapabilitySet.Reflection; }
        if ((effects & IrOpaqueCallEffects.Nondeterminism) != 0)
        { capabilities |= WorkerEffectCapabilitySet.Randomness; }
        return capabilities;
    }

    internal static Task<PassiveCallableCheckResult> VerifyEffectContractAsync(CompilerCallablePreparation preparation,
        WorkerBudgets budgets, CancellationToken cancellationToken, MethodResourceBudget? resourceBudget = null)
    { return VerifySitesAsync(preparation, budgets, WorkerEffectContractKind.EffectContract, resourceBudget, cancellationToken); }

    internal static async Task<PassiveCallableCheckResult> VerifyEffectContractProjectionAsync(
        PassiveCallableCandidate candidate, CompilerEffectConstraintArtifact constraint,
        ImmutableArray<IrExceptionKind> allowedKinds, WorkerBudgets budgets, CancellationToken cancellationToken,
        MethodResourceBudget? resourceBudget = null)
    {

        ArgumentNullGuard.NotNull(candidate, nameof(candidate));
        ArgumentNullGuard.NotNull(constraint, nameof(constraint));
        ArgumentNullGuard.NotNull(budgets, nameof(budgets));
        if (candidate.Requires.Any(clause => TotalCallableVerifier.ExceedsDepth(clause.Value, clause.Safe, budgets.MaximumExpressionDepth)))
        { return Unknown(WorkerClaimReason.UnsupportedExpression); }
        if (!PassiveCallableVcBuilder.TryBuild(candidate, out var plan, out var failure, cancellationToken))
        { return Unknown(failure); }
        RepositoryParameterGuard.RequireInitialized(allowedKinds.IsDefault, nameof(allowedKinds), "Array must be initialized.");
        var effects = constraint.AllowedEffects;
        var capabilities = constraint.AllowedCapabilities;
        bool Allows(WorkerEffectSet required)
        { return (required & ~effects) == 0; }
        bool WriteViolates(IrWriteRegion region, bool receiver)
        {
            return region switch
            {
                IrWriteRegion.Local => false,
                IrWriteRegion.Field or IrWriteRegion.Parameter when receiver => !Allows(WorkerEffectSet.WritesReceiverState),
                IrWriteRegion.Parameter => !Allows(WorkerEffectSet.WritesArgumentState),
                IrWriteRegion.Static => !Allows(WorkerEffectSet.WritesStaticState),
                _ => !Allows(AnyStateWrites)
            };
        }
        bool CallViolates(IrOpaqueCallEffects call)
        { return !Allows(CallEffects(call)) || (Capabilities(call) & ~capabilities) != 0; }
        bool SynchronizationViolates()
        { return !Allows(WorkerEffectSet.Synchronizes) || (capabilities & WorkerEffectCapabilitySet.Synchronization) == 0; }
        var factory = candidate.Program.Factory;
        var allowedTypes = constraint.AllowedExceptionTypes.ToImmutableHashSet(StringComparer.Ordinal);
        var throwsDeclared = (effects & WorkerEffectSet.Throws) != 0;
        await using var solver = new PassiveCallableSolver(plan!, budgets.QueryRlimit, budgets.MethodRlimit, resourceBudget);
        var entry = await solver.VerifyEntryAsync(cancellationToken).ConfigureAwait(false);
        if (entry.Outcome is not RefutedOutcome)
        { return entry; }
        var thrown = await solver.VerifyExceptionsAsync([.. allowedKinds], cancellationToken, !throwsDeclared || allowedTypes.Count == 0,
            site => site.IsDefault ? throw new System.ArgumentOutOfRangeException(nameof(site)) : (throwsDeclared && ExplicitThrowSites.Types(factory, site).Any(allowedTypes.Contains)),
            site => site.IsDefault ? throw new System.ArgumentOutOfRangeException(nameof(site)) : (ExplicitThrowSites.IsExact(factory, site))).ConfigureAwait(false);
        if (thrown.Outcome is not ProvenOutcome)
        {
            if (thrown.Reason == WorkerClaimReason.CounterexampleNotReplayable)
            {
                var forbidden = await solver.VerifyEffectSitesAsync(WriteViolates, !Allows(AnyStateReads),
                    SynchronizationViolates(),
                    CallViolates, cancellationToken).ConfigureAwait(false);
                if (forbidden.Outcome is RefutedOutcome)
                { return forbidden; }
            }
            return thrown;
        }
        var core = thrown.Core.ToImmutableHashSet(StringComparer.Ordinal);
        var bodyAssumptions = thrown.BodyAssumptions.ToImmutableHashSet();
        if (!Allows(WorkerEffectSet.Allocates))
        {
            var allocated = await solver.VerifyAllocationsAsync(cancellationToken).ConfigureAwait(false);
            if (allocated.Outcome is not ProvenOutcome)
            { return allocated with { HasFeasibleEntryWitness = allocated.Outcome is RefutedOutcome }; }
            core = core.Union(allocated.Core);
            bodyAssumptions = bodyAssumptions.Union(allocated.BodyAssumptions);
        }
        const WorkerEffectSet readFlags = AnyStateReads;
        var locksViolate = SynchronizationViolates();
        var sites = await solver.VerifyEffectSitesAsync(WriteViolates, !Allows(readFlags), locksViolate, CallViolates, cancellationToken)
            .ConfigureAwait(false);
        return sites.Outcome is ProvenOutcome ? sites with
        {
            EntryModel = entry.EntryModel,
            Core = [.. core.Union(sites.Core).OrderBy(static label => label ?? throw new ArgumentNullException(nameof(label)), StringComparer.Ordinal)],
            BodyAssumptions = [.. bodyAssumptions.Union(sites.BodyAssumptions).OrderBy(static operation => operation.IsDefault ? throw new ArgumentOutOfRangeException(nameof(operation)) : operation.Value)]
        } : sites;
    }

    private const WorkerEffectSet AnyStateWrites = WorkerEffectSet.WritesReceiverState | WorkerEffectSet.WritesArgumentState |
        WorkerEffectSet.WritesCapturedState | WorkerEffectSet.WritesStaticState | WorkerEffectSet.WritesAmbientState;
    private const WorkerEffectSet AnyStateReads = WorkerEffectSet.ReadsReceiverState | WorkerEffectSet.ReadsArgumentState |
        WorkerEffectSet.ReadsCapturedState | WorkerEffectSet.ReadsStaticState | WorkerEffectSet.ReadsAmbientState;

    private static WorkerEffectSet CallEffects(IrOpaqueCallEffects call)
    {
        if (call == IrOpaqueCallEffects.All)
        { return WorkerEffectSet.AllKnown; }
        var effects = WorkerEffectSet.None;
        if ((call & IrOpaqueCallEffects.Writes) != 0)
        { effects |= AnyStateWrites; }
        if ((call & IrOpaqueCallEffects.Reads) != 0)
        { effects |= AnyStateReads; }
        if ((call & IrOpaqueCallEffects.Allocates) != 0)
        { effects |= WorkerEffectSet.Allocates; }
        if ((call & IrOpaqueCallEffects.Throws) != 0)
        { effects |= WorkerEffectSet.Throws; }
        if ((call & IrOpaqueCallEffects.Synchronizes) != 0)
        { effects |= WorkerEffectSet.Synchronizes; }
        if ((call & IrOpaqueCallEffects.InputOutput) != 0)
        { effects |= WorkerEffectSet.ReadsAmbientState | WorkerEffectSet.WritesAmbientState; }
        if ((call & IrOpaqueCallEffects.Nondeterminism) != 0)
        { effects |= WorkerEffectSet.UsesNondeterminism; }
        if ((call & IrOpaqueCallEffects.NativeCode) != 0)
        { effects |= WorkerEffectSet.UsesNativeCode; }
        if ((call & IrOpaqueCallEffects.Reflection) != 0)
        { effects |= WorkerEffectSet.UsesReflection; }
        return effects;
    }

    internal static Task<PassiveCallableCheckResult> VerifySynchronizationShadowAsync(
        CompilerCallablePreparation preparation, string claimId, WorkerEffectCapabilitySet expectedMask,
        WorkerBudgets budgets, CancellationToken cancellationToken)
    {
        return VerifySitesAsync(preparation, budgets, WorkerEffectContractKind.AllowedCapabilities, null, cancellationToken,
            (claimId, expectedMask));
    }

    internal static async Task<PassiveCallableCheckResult> VerifySynchronizationProjectionAsync(
        PassiveCallableCandidate candidate, WorkerEffectCapabilitySet allowed, WorkerBudgets budgets,
        CancellationToken cancellationToken)
    {
        System.ArgumentNullException.ThrowIfNull(budgets);
        System.ArgumentNullException.ThrowIfNull(candidate);
        return (allowed & ~WorkerEffectCapabilitySet.Synchronization) != 0 ? Unknown(WorkerClaimReason.UnsupportedContract)
            : await VerifyCapabilityProjectionAsync(candidate, allowed, budgets, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<PassiveCallableCheckResult> VerifySitesAsync(CompilerCallablePreparation preparation,
        WorkerBudgets budgets, WorkerEffectContractKind contract, MethodResourceBudget? resourceBudget,
        CancellationToken cancellationToken, (string ClaimId, WorkerEffectCapabilitySet Mask)? synchronization = null)
    {
        ArgumentNullGuard.NotNull(preparation, nameof(preparation));
        ArgumentNullGuard.NotNull(budgets, nameof(budgets));
        cancellationToken.ThrowIfCancellationRequested();
        if (preparation.EffectClaims.Where(item => item.ContractKind == contract).ToImmutableArray() is not [var claim])
        { return Unknown(WorkerClaimReason.UnsupportedContract); }
        if (preparation.Total is not { } total)
        {
            return Unknown(contract is WorkerEffectContractKind.ZeroAllocations or WorkerEffectContractKind.EnforcePure
                ? WorkerClaimReason.UnsupportedBody : WorkerClaimReason.UnsupportedContract);
        }
        if (!total.ValidEffectClaimIds.Contains(claim.ClaimId) ||
            contract == WorkerEffectContractKind.AllowedCapabilities && !preparation.Entry.ClaimIds.Contains(claim.ClaimId))
        { return Unknown(WorkerClaimReason.UnsupportedContract); }
        if (contract == WorkerEffectContractKind.AllowedCapabilities)
        {
            if (synchronization is { } expected && (expected.ClaimId != claim.ClaimId ||
                expected.Mask != claim.Constraint.AllowedCapabilities ||
                (expected.Mask & ~WorkerEffectCapabilitySet.Synchronization) != 0))
            { return Unknown(WorkerClaimReason.UnsupportedContract); }
            try
            { CompilerEffectClaimArtifactCodec.Validate(claim); }
            catch (InvalidDataException) when (synchronization != null)
            { return Unknown(WorkerClaimReason.UnsupportedContract); }
        }
        var exceptions = contract == WorkerEffectContractKind.EffectContract
            ? total.ExceptionConstraints.FirstOrDefault(item => item.ClaimId == claim.ClaimId) : null;
        if (contract == WorkerEffectContractKind.EffectContract && exceptions == null)
        { return Unknown(WorkerClaimReason.UnsupportedContract); }

        // Fresh initializers include copied static fields and mutable static stores.
        const WorkerEffectSet fresh = WorkerEffectSet.Allocates | WorkerEffectSet.ReadsStaticState | WorkerEffectSet.WritesStaticState;
        var permitted = contract switch
        {
            WorkerEffectContractKind.EnforcePure or WorkerEffectContractKind.AllowedCapabilities => fresh,
            WorkerEffectContractKind.EffectContract => claim.Constraint.AllowedEffects,
            _ => WorkerEffectSet.None
        };
        if (!total.EffectsCompleteAtEntry && (!total.EntryConstructsFreshValues || (fresh & ~permitted) != 0))
        { return Unknown(WorkerClaimReason.UnsupportedBody); }

        var candidate = PassiveCallableArtifactAdapter.Enroll(preparation, effectClaim: true)!;
        if (contract == WorkerEffectContractKind.AllowedCapabilities)
        { return await VerifyCapabilityProjectionAsync(candidate, claim.Constraint.AllowedCapabilities,
            budgets, cancellationToken, resourceBudget).ConfigureAwait(false); }
        if (exceptions != null)
        { return await VerifyEffectContractProjectionAsync(candidate, claim.Constraint, exceptions.AllowedKinds,
            budgets, cancellationToken, resourceBudget).ConfigureAwait(false); }
        if (candidate.Requires.Any(clause => TotalCallableVerifier.ExceedsDepth(clause.Value, clause.Safe, budgets.MaximumExpressionDepth)))
        { return Unknown(WorkerClaimReason.UnsupportedExpression); }
        if (!PassiveCallableVcBuilder.TryBuild(candidate, out var plan, out var failure, cancellationToken))
        { return Unknown(failure); }
        await using var solver = new PassiveCallableSolver(plan!, budgets.QueryRlimit, budgets.MethodRlimit, resourceBudget);
        var entry = await solver.VerifyEntryAsync(cancellationToken).ConfigureAwait(false);
        if (entry.Outcome is not RefutedOutcome)
        { return entry; }
        var result = contract == WorkerEffectContractKind.EnforcePure
            ? await solver.VerifyPurityAsync(cancellationToken).ConfigureAwait(false)
            : await solver.VerifyAllocationsAsync(cancellationToken).ConfigureAwait(false);
        return result with
        {
            EntryModel = result.Outcome is ProvenOutcome ? entry.EntryModel : result.EntryModel,
            HasFeasibleEntryWitness = result.Outcome is ProvenOutcome or RefutedOutcome
        };
    }

    private static PassiveCallableCheckResult Unknown(WorkerClaimReason reason)
    { return new(null, reason, ImmutableDictionary<IrVarId, IrValue>.Empty, [], []); }
}
