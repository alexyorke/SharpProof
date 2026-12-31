namespace SharpProof.Worker;

internal static class NativeEffectClaims
{
    // Effect-witness kind strings. The managed/explicit/synchronization rows are the wire
    // names catalogued by EffectContractMappingCatalog.DirectEvents (SharpProof.Compiler.Semantics);
    // implicit-throw and nonlocal-write are Worker witness kinds with no catalog row.
    internal const string ExplicitThrowKind = "explicit-throw";
    internal const string ImplicitThrowKind = "implicit-throw";
    internal const string ManagedAllocationKind = "managed-allocation";
    internal const string ManagedArrayAllocationKind = "managed-array-allocation";
    internal const string SynchronizationLockKind = "synchronization-lock";
    internal const string NonlocalWriteKind = "nonlocal-write";

    internal static bool IsCleanProven(PassiveCallableCheckResult check)
    {
        return check.Outcome is ProvenOutcome && check.Reason == WorkerClaimReason.None;
    }

    internal static bool IsNative(WorkerEffectContractKind kind)
    {
        return kind is WorkerEffectContractKind.DoesNotThrow or WorkerEffectContractKind.AllowedExceptions or
            WorkerEffectContractKind.ZeroAllocations or WorkerEffectContractKind.EnforcePure or
            WorkerEffectContractKind.AllowedCapabilities or WorkerEffectContractKind.EffectContract or WorkerEffectContractKind.ResourceUpperBound;
    }

    internal static async Task<ImmutableArray<WorkerClaimResult>> VerifyAsync(CompilerCallablePreparation target,
        CallableEntryFeasibility entry, WorkerBudgets budgets, CancellationToken cancellationToken,
        Action<WorkerClaimResult>? publish = null, MethodResourceBudget? resourceBudget = null)
    {
        System.ArgumentNullException.ThrowIfNull(budgets);
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(entry);
        var claims = target.EffectClaims.Where(claim => IsNative(claim.ContractKind) &&
            claim.Certainty != WorkerEffectEvidenceCertainty.TrustedCompleteBoundary).ToImmutableArray();
        bool Invalid(CompilerEffectClaimArtifact claim)
        { return target.Total is { } total && !total.ValidEffectClaimIds.Contains(claim.ClaimId); }
        var invalid = claims.Where(Invalid).Select(claim => Unknown(target, claim.ClaimId, WorkerClaimReason.UnsupportedContract)).ToImmutableArray();
        foreach (var result in invalid)
        { publish?.Invoke(result); }
        var validClaims = claims.Where(claim => !Invalid(claim)).ToImmutableArray();
        if (validClaims.Length == 0)
        { return [.. invalid]; }
        resourceBudget ??= new MethodResourceBudget(null, budgets.QueryRlimit, budgets.MethodRlimit);
        return [.. invalid, .. await VerifyValidAsync(target, validClaims, entry, budgets, publish, resourceBudget, cancellationToken).ConfigureAwait(false)];
    }

    private static async Task<ImmutableArray<WorkerClaimResult>> VerifyValidAsync(CompilerCallablePreparation target,
        ImmutableArray<CompilerEffectClaimArtifact> claims, CallableEntryFeasibility entry, WorkerBudgets budgets,
        Action<WorkerClaimResult>? publish, MethodResourceBudget resourceBudget, CancellationToken cancellationToken)
    {
        RepositoryParameterGuard.RequireInitialized(claims.IsDefault, nameof(claims), "Array must be initialized.");
        var results = ImmutableDictionary.CreateBuilder<string, WorkerClaimResult>(StringComparer.Ordinal);
        if (entry.IsContradictory)
        {
            foreach (var claim in claims)
            {
                Publish(CallableClaimResultAssembler.Contradictory(target, claim.ClaimId,
                    WorkerEffectEvidenceCertainty.VacuousEntry, entry.ProofCore, entry.UsedAssumptionIds));
            }
            return OrderedResults();
        }
        if (entry.IsUnknown)
        {
            foreach (var claim in claims)
            { Publish(Unknown(target, claim.ClaimId, entry.Reason)); }
            return OrderedResults();
        }
        await NativeExceptionEffectVerifier.VerifyClaimsAsync(target, budgets, cancellationToken, resourceBudget,
            (claimId, check) =>
            {
                ArgumentNullException.ThrowIfNull(claimId);
                ArgumentNullException.ThrowIfNull(check);
                if (claims.Any(claim => claim.ClaimId == claimId))
                { Publish(Project(target, claimId, check)); }
            }).ConfigureAwait(false);
        foreach (var claim in claims)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (results.ContainsKey(claim.ClaimId))
            { continue; }
            if (claim.ContractKind == WorkerEffectContractKind.ResourceUpperBound)
            {
                Publish(await NativeResourceContractVerifier.VerifyAsync(target, claim, budgets, cancellationToken, resourceBudget).ConfigureAwait(false));
                continue;
            }
            var check = claim.ContractKind switch
            {
                WorkerEffectContractKind.ZeroAllocations => await NativeEffectSiteVerifier.VerifyAsync(target, budgets, cancellationToken, resourceBudget).ConfigureAwait(false),
                WorkerEffectContractKind.EnforcePure => await NativeEffectSiteVerifier.VerifyPurityAsync(target, budgets, cancellationToken, resourceBudget).ConfigureAwait(false),
                WorkerEffectContractKind.AllowedCapabilities => await NativeEffectSiteVerifier.VerifyCapabilitiesAsync(target, budgets, cancellationToken, resourceBudget).ConfigureAwait(false),
                var kind => kind == WorkerEffectContractKind.EffectContract
                    ? await NativeEffectSiteVerifier.VerifyEffectContractAsync(target, budgets, cancellationToken, resourceBudget).ConfigureAwait(false)
                    : throw new InvalidOperationException("A native effect claim has no checker.")
            };
            Publish(Project(target, claim.ClaimId, check));
        }
        return OrderedResults();

        void Publish(WorkerClaimResult result)
        {
            results.Add(result.ClaimId, result);
            publish?.Invoke(result);
        }

        ImmutableArray<WorkerClaimResult> OrderedResults()
        { return [.. claims.Select(claim => results[claim.ClaimId])]; }
    }

    internal static WorkerClaimResult Unknown(CompilerCallablePreparation target, string claimId, WorkerClaimReason reason)
    {
        System.ArgumentNullException.ThrowIfNull(claimId);
        System.ArgumentNullException.ThrowIfNull(target);
        return CallableClaimResultAssembler.Create(target, claimId, WorkerClaimOutcome.Unknown,
            reason == WorkerClaimReason.None ? WorkerClaimReason.SolverIncomplete : reason, WorkerEffectEvidenceCertainty.Unavailable);
    }

    internal static WorkerClaimResult Project(CompilerCallablePreparation target, string claimId, PassiveCallableCheckResult check)
    {
        System.ArgumentNullException.ThrowIfNull(claimId);
        if (IsCleanProven(check))
        {
            var record = CallableClaimResultAssembler.Create(target, claimId, WorkerClaimOutcome.Proven,
                WorkerClaimReason.None, WorkerEffectEvidenceCertainty.CompleteMayEffectSummary, projectAssumptions: false);
            record = record with { ProofCore = ["native-effect:" + claimId] };
            record = record with { Assumptions = CallableClaimResultAssembler.MarkAssumptionsUsed(target, UsedAssumptions(target, check)) };
            return record;
        }
        if (check.Outcome is RefutedOutcome && check.Reason == WorkerClaimReason.None && Witness(target, check) is { } witness)
        {
            var record = CallableClaimResultAssembler.Create(target, claimId, WorkerClaimOutcome.Refuted,
                WorkerClaimReason.None, WorkerEffectEvidenceCertainty.DefiniteViolation);
            record = record with { EffectWitness = witness };
            return record;
        }
        return Unknown(target, claimId, check.Outcome is RefutedOutcome ? WorkerClaimReason.CounterexampleNotReplayable : check.Reason);
    }

    internal static ImmutableHashSet<string> UsedAssumptions(CompilerCallablePreparation target, PassiveCallableCheckResult check)
    {
        ArgumentNullException.ThrowIfNull(check);
        var core = check.Core;
        RepositoryParameterGuard.RequireInitialized(core.IsDefault, nameof(core), "Array must be initialized.");
        var requires = (target.Total ?? throw new InvalidOperationException("A proven native effect claim requires a total callable.")).Clauses.Where(clause => clause.Kind == CompilerContractKind.Requires).ToImmutableArray();
        var used = ImmutableHashSet.CreateBuilder<string>(StringComparer.Ordinal);
        if (core.Any(static label => label.StartsWith(ExceptionMessageTrust.FactLabel + ":", StringComparison.Ordinal)) &&
            PassiveCallableArtifactAdapter.TrustsExceptionMessages(target.Entry))
        { used.Add(ExceptionMessageTrust.AssumptionId(target.Entry.CallableId)); }
        for (var ordinal = 0; ordinal < requires.Length; ordinal++)
        {
            if (core.Contains("requires:" + ordinal.ToString(CultureInfo.InvariantCulture)) && requires[ordinal].AssumptionId is { } id)
            { used.Add(id); }
        }
        foreach (var clause in target.Total!.Clauses)
        {
            if (clause.Kind == CompilerContractKind.Assume && check.BodyAssumptions.Contains(clause.Operation) &&
                clause.AssumptionId is { } id)
            { used.Add(id); }
        }
        return used.ToImmutable();
    }

    private static WorkerEffectViolationWitness? Witness(CompilerCallablePreparation target, PassiveCallableCheckResult check)
    {
        if (check is { WriteWitnessRegion: IrWriteRegion.Field, ReceiverWriteWitness: false })
        { return null; }
        var program = (target.Total ?? throw new InvalidOperationException("A refuted native effect claim requires a total callable.")).Program;
        var factory = program.Factory;
        var site = check switch
        {
            { ExceptionWitness: { } exception } => exception.Site,
            { AllocationWitness: { } allocation } => allocation,
            { LockWitness: { } synchronization } => synchronization,
            _ => check.WriteWitness
        };
        if (site == null || factory.GetOperationInfo(site.Value).SourceSpan is not { Line: > 0 } span)
        { return null; }
        var (kind, detail, effects, capabilities) = check switch
        {
            { ExceptionWitness: { Kind: IrExceptionKind.Explicit } } => (ExplicitThrowKind,
                ExplicitThrowSites.TypeName(ExplicitThrowSites.Types(factory, site.Value).FirstOrDefault() ?? "System.Exception"), WorkerEffectSet.Throws, WorkerEffectCapabilitySet.None),
            { ExceptionWitness: { } exception } => (ImplicitThrowKind, IrExceptionKindFacts.MetadataName(exception.Kind),
                WorkerEffectSet.Throws, WorkerEffectCapabilitySet.None),
            { AllocationWitness: { } allocation } => (IsArray(program, allocation) ? ManagedArrayAllocationKind : ManagedAllocationKind,
                Describe(factory, allocation), WorkerEffectSet.Allocates, WorkerEffectCapabilitySet.None),
            { LockWitness: { } synchronization } => (SynchronizationLockKind, Describe(factory, synchronization),
                WorkerEffectSet.Synchronizes, WorkerEffectCapabilitySet.Synchronization),
            _ => (NonlocalWriteKind, Describe(factory, site.Value),
                WriteEffect(program, site.Value, check.ReceiverWriteWitness, check.WriteWitnessRegion), WorkerEffectCapabilitySet.None)
        };
        return new WorkerEffectViolationWitness
        {
            Kind = kind,
            Detail = detail,
            Effects = effects,
            Capabilities = capabilities,
            ExactExceptionTypeHierarchy = kind == ExplicitThrowKind && ExplicitThrowSites.IsExact(factory, site.Value)
                ? ExplicitThrowSites.Types(factory, site.Value) : [],
            Location = new WorkerSourceLocation { Path = span.Document, Start = span.Start, Length = span.Length, Line = span.Line, Column = span.Column }
        };
    }

    private static string Describe(IrFactory factory, OperationId site)
    {
        RepositoryParameterGuard.ThrowIfInvalid(site.IsDefault, nameof(site));
        return factory.GetOperationInfo(site).Description is { } description ? factory.GetString(description) : "operation";
    }

    private static bool IsArray(IrProgram program, OperationId site)
    {
        RepositoryParameterGuard.ThrowIfInvalid(site.IsDefault, nameof(site));
        return program.Blocks.SelectMany(block => block.Instructions).OfType<IrAllocationInstruction>()
            .Any(allocation => allocation.Operation == site && allocation.Length != null);
    }

    private static WorkerEffectSet WriteEffect(IrProgram program, OperationId site, bool receiver, IrWriteRegion? witnessRegion)
    {
        RepositoryParameterGuard.ThrowIfInvalid(site.IsDefault, nameof(site));
        if (receiver)
        { return WorkerEffectSet.WritesReceiverState; }
        var region = witnessRegion ?? program.Blocks.SelectMany(block => block.Instructions).OfType<IrWriteInstruction>()
            .FirstOrDefault(write => write.Operation == site)?.Region;
        return region switch
        {
            IrWriteRegion.Parameter => WorkerEffectSet.WritesArgumentState,
            IrWriteRegion.Field => WorkerEffectSet.WritesReceiverState,
            IrWriteRegion.Static => WorkerEffectSet.WritesStaticState,
            _ => WorkerEffectSet.WritesAmbientState
        };
    }

}
