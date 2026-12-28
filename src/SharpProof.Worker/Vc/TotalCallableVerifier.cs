using SharpProof.Host;

namespace SharpProof.Worker;

internal sealed record TotalCallableClaimCheck(string ClaimId, bool Enrolled, bool Checked,
    PassiveCallableCheckResult Evidence, PassiveCallableFeasibilityKind Feasibility,
    WorkerVacuityKind Vacuity, ImmutableArray<WorkerAssumptionEvidence> Assumptions)
{
    public string ClaimId { get; init; } = ClaimId ?? throw new System.ArgumentNullException(nameof(ClaimId));
    public PassiveCallableCheckResult Evidence { get; init; } = Evidence ?? throw new System.ArgumentNullException(nameof(Evidence));
    public ImmutableArray<WorkerAssumptionEvidence> Assumptions { get; init; } = Assumptions.IsDefault ? throw new System.ArgumentException("Array must be initialized.", nameof(Assumptions)) : Assumptions;
}

internal sealed record TotalCandidateCheck(int Ordinal, bool Enrolled, bool Checked,
    PassiveCallableCheckResult Evidence, PassiveCallableFeasibilityKind Feasibility,
    WorkerVacuityKind Vacuity, bool ProjectAssumptions)
{
    public PassiveCallableCheckResult Evidence { get; init; } = Evidence ?? throw new System.ArgumentNullException(nameof(Evidence));
}

// Owns one native session per callable. Publication is incremental so a later
// interruption cannot discard earlier kernel-validated claim results.
internal static class TotalCallableVerifier
{
    internal static async Task<CallableEntryFeasibility> VerifyEntryAsync(CompilerCallablePreparation preparation,
        WorkerBudgets budgets, CancellationToken cancellationToken,
        ISmtBackend? backend = null, MethodResourceBudget? resourceBudget = null)
    {
        ArgumentNullGuard.NotNull(preparation, nameof(preparation));
        ArgumentNullGuard.NotNull(budgets, nameof(budgets));
        ValidateSession(backend, resourceBudget);
        cancellationToken.ThrowIfCancellationRequested();
        var entry = preparation.TotalEntry;
        if (entry == null)
        { return CallableEntryFeasibility.Unknown(WorkerClaimReason.UnsupportedExpression); }
        ValidateEntryOwner(preparation, entry);
        if (entry.Clauses.Any(clause => ExceedsDepth(clause.Value, clause.Safe, budgets.MaximumExpressionDepth)))
        { return CallableEntryFeasibility.Unknown(WorkerClaimReason.UnsupportedExpression); }
        var assumptions = ImmutableArray.CreateBuilder<Assumption>(entry.Clauses.Length + (entry.HasReceiver ? 1 : 0));
        var labels = ImmutableDictionary.CreateBuilder<ProofJustification, string>();
        var ids = ImmutableDictionary.CreateBuilder<string, string>(StringComparer.Ordinal);
        foreach (var clause in entry.Clauses)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var label = "requires:" + assumptions.Count.ToString(CultureInfo.InvariantCulture);
            var assumption = new Assumption(entry.Factory,
                entry.Factory.Binary(IrBinaryOperator.AndAlso, clause.Safe, clause.Value), new LoweredJustification(clause.Operation));
            labels.AddUnique(assumption.Justification, label);
            ids.AddUnique(label, clause.AssumptionId ?? throw new System.IO.InvalidDataException("An entry requires clause has no assumption identifier."));
            assumptions.Add(assumption);
        }
        if (entry.HasReceiver)
        {
            var receiver = PassiveCallableVcBuilder.ReceiverAssumption(entry.Factory, entry.Parameters[entry.Parameters.Length - 1].Entry,
                entry.Clauses.IsEmpty ? entry.Factory.CreateOperation("receiver") : entry.Clauses[0].Operation);
            labels.AddUnique(receiver.Justification, PassiveCallableVcBuilder.ReceiverLabel);
            assumptions.Add(receiver);
        }
        if (backend == null)
        { await ContainerNativeLibrary.InstallZ3ResolverRequiredAsync(typeof(Microsoft.Z3.Context).Assembly, cancellationToken).ConfigureAwait(false); }
        await using var session = backend == null ? new CallableSolverSession(entry.Factory, new IrSmtBackendOptions(budgets.QueryRlimit)) : null;
        resourceBudget ??= new MethodResourceBudget(() => session!.ConsumedResourceCount, budgets.QueryRlimit, budgets.MethodRlimit);
        if (!resourceBudget.TryStartQuery())
        { return CallableEntryFeasibility.Unknown(WorkerClaimReason.ResourceLimit); }
        var query = new VerificationQuery(entry.Factory, assumptions.MoveToImmutable(), Goal.CreateInternalConsistency(entry.Factory),
            [.. entry.Parameters.Select(parameter => parameter.Entry)]);
        var outcome = await new ProofKernel(backend ?? session!).VerifyAsync(query, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return CompleteEntry(outcome, resourceBudget, labels.ToImmutable(), ids.ToImmutable());
    }

    // Raw completion projection; callers retain admission, cancellation and
    // ownership checks. The supplied outcome and meter must be actual/non-null.
    internal static CallableEntryFeasibility CompleteEntry(ProofOutcome outcome,
        MethodResourceBudget resourceBudget, ImmutableDictionary<ProofJustification, string> labels,
        ImmutableDictionary<string, string> ids)
    {
        System.ArgumentNullException.ThrowIfNull(ids);
        System.ArgumentNullException.ThrowIfNull(labels);
        System.ArgumentNullException.ThrowIfNull(outcome);
        if (resourceBudget.IsExceeded)
        { return CallableEntryFeasibility.Unknown(WorkerClaimReason.ResourceLimit); }
        var reason = outcome is UnknownOutcome unknown ? WorkerProjections.MapAbstention(unknown.Reason) : WorkerClaimReason.None;
        return ProjectEntry(new(outcome, reason, ImmutableDictionary<IrVarId, IrValue>.Empty,
            outcome is ProvenOutcome proven ? CallableProofCore.Create(proven, labels) : [], []), ids);
    }

    internal static Task VerifyAsync(CompilerCallablePreparation preparation, WorkerBudgets budgets,
        Action<TotalCallableClaimCheck> publish, CancellationToken cancellationToken)
    { System.ArgumentNullException.ThrowIfNull(budgets, nameof(budgets)); System.ArgumentNullException.ThrowIfNull(preparation, nameof(preparation)); System.ArgumentNullException.ThrowIfNull(publish, nameof(publish)); return VerifyAsync(preparation, budgets, publish, null, cancellationToken); }

    internal static async Task VerifyAsync(CompilerCallablePreparation preparation, WorkerBudgets budgets,
        Action<TotalCallableClaimCheck> publish, Action<CallableEntryFeasibility>? publishEntry,
        CancellationToken cancellationToken, ISmtBackend? backend = null,
        MethodResourceBudget? resourceBudget = null, Func<long>? readConsumedResourceCount = null)
    {
        ArgumentNullGuard.NotNull(preparation, nameof(preparation));
        ArgumentNullGuard.NotNull(budgets, nameof(budgets));
        ArgumentNullGuard.NotNull(publish, nameof(publish));
        ValidateSession(backend, resourceBudget);
        cancellationToken.ThrowIfCancellationRequested();
        var candidate = PassiveCallableArtifactAdapter.Enroll(preparation);
        if (candidate == null)
        { return; }
        var total = preparation.Total!;
        var ensures = total.Clauses.Where(clause => clause.Kind == CompilerContractKind.Ensures).ToImmutableArray();
        ImmutableDictionary<string, string> requiresByLabel = null!;
        ImmutableArray<WorkerAssumptionEvidence> canonicalAssumptions = default;
        ImmutableDictionary<OperationId, string> assumesByOperation = null!;
        await VerifyCandidateAsync(candidate, budgets, ProjectCheck,
            entry => { System.ArgumentNullException.ThrowIfNull(entry); publishEntry?.Invoke(ProjectEntry(entry, requiresByLabel)); }, cancellationToken,
            backend, resourceBudget, readConsumedResourceCount,
            PrepareRequiresProjection, PrepareAssumptionProjection).ConfigureAwait(false);

        void PrepareRequiresProjection()
        {
            var requiresBuilder = ImmutableDictionary.CreateBuilder<string, string>(StringComparer.Ordinal);
            var requiresOrdinal = 0;
            foreach (var clause in total.Clauses.Where(clause => clause.Kind == CompilerContractKind.Requires))
            {
                cancellationToken.ThrowIfCancellationRequested();
                requiresBuilder.AddUnique("requires:" + (requiresOrdinal++).ToString(CultureInfo.InvariantCulture),
                    clause.AssumptionId ?? throw new System.IO.InvalidDataException("A requires clause has no assumption identifier."));
            }
            requiresByLabel = requiresBuilder.ToImmutable();
        }

        void PrepareAssumptionProjection()
        {
            canonicalAssumptions = preparation.Entry.Assumptions.OrderBy(assumption => assumption.Id, StringComparer.Ordinal).ToImmutableArray();
            assumesByOperation = ImmutableDictionaryCapture.Create(total.Clauses.Where(clause => clause.Kind == CompilerContractKind.Assume),
                clause => clause.Operation,
                clause => clause.AssumptionId
                    ?? throw new System.IO.InvalidDataException("An assume clause has no assumption identifier."));
        }

        void ProjectCheck(TotalCandidateCheck check)
        {
            var claimId = ensures[check.Ordinal].ClaimId!;
            var evidence = check.Evidence;
            if (!check.ProjectAssumptions)
            {
                publish(new(claimId, check.Enrolled, check.Checked, evidence,
                    check.Feasibility, check.Vacuity, []));
                return;
            }
            var used = ImmutableHashSet.CreateBuilder<string>(StringComparer.Ordinal);
            foreach (var label in evidence.Core)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (requiresByLabel.TryGetValue(label, out var id))
                { used.Add(id); }
            }
            foreach (var operation in evidence.BodyAssumptions)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (assumesByOperation.TryGetValue(operation, out var id))
                { used.Add(id); }
            }
            var assumptions = ImmutableArray.CreateBuilder<WorkerAssumptionEvidence>(canonicalAssumptions.Length);
            foreach (var assumption in canonicalAssumptions)
            {
                cancellationToken.ThrowIfCancellationRequested();
                assumptions.Add(new() { Id = assumption.Id, Kind = assumption.Kind, Used = used.Contains(assumption.Id) });
            }
            publish(new(claimId, check.Enrolled, check.Checked, evidence,
                check.Feasibility, check.Vacuity, assumptions.MoveToImmutable()));
        }
    }

    // Candidate-only native semantics. Compiler projection setup remains in its
    // original stages through the two bridge actions; no claim identity enters
    // this algorithm and every result is computed here from the actual plan.
    internal static async Task VerifyCandidateAsync(PassiveCallableCandidate candidate, WorkerBudgets budgets,
        Action<TotalCandidateCheck> publish, Action<PassiveCallableCheckResult>? publishEntry,
        CancellationToken cancellationToken, ISmtBackend? backend = null,
        MethodResourceBudget? resourceBudget = null, Func<long>? readConsumedResourceCount = null,
        Action? prepareRequiresProjection = null, Action? prepareAssumptionProjection = null)
    {
        ArgumentNullGuard.NotNull(candidate, nameof(candidate));
        ArgumentNullGuard.NotNull(budgets, nameof(budgets));
        ArgumentNullGuard.NotNull(publish, nameof(publish));
        ValidateSession(backend, resourceBudget);
        if (candidate.Requires.Any(clause => ExceedsDepth(clause.Value, clause.Safe, budgets.MaximumExpressionDepth)))
        {
            publishEntry?.Invoke(new(null, WorkerClaimReason.UnsupportedExpression, ImmutableDictionary<IrVarId, IrValue>.Empty, [], []));
            for (var ordinal = 0; ordinal < candidate.Ensures.Length; ordinal++)
            { PublishUnchecked(ordinal, false, WorkerClaimReason.UnsupportedExpression); }
            return;
        }
        var deep = candidate.Ensures.Select(clause => IrTermAnalysis.GetDepth(clause.Value) > budgets.MaximumExpressionDepth ||
            IrTermAnalysis.GetDepth(clause.Safe) > budgets.MaximumExpressionDepth).ToImmutableArray();
        if (deep.Any(value => value))
        {
            candidate = new(candidate.CallableId, candidate.Program, candidate.Parameters, candidate.Result,
                candidate.Requires, [.. candidate.Ensures.Select((clause, index) => ((clause.Value is null || clause.Safe is null || clause.Operation.IsDefault) ? throw new System.ArgumentException("Value must be initialized.", nameof(clause)) : (((index < 0) ? throw new System.ArgumentException("Value must be initialized.", nameof(index)) : (deep[index]
                    ? new PassiveContractClause(candidate.Factory.Boolean(true), candidate.Factory.Boolean(true), clause.Operation)
                    : clause)))))], candidate.IsBodyAbstraction, candidate.CallPreconditions, candidate.DisjointInputs)
            { HasReceiver = candidate.HasReceiver, TrustsExceptionMessages = candidate.TrustsExceptionMessages };
        }
        if (!PassiveCallableVcBuilder.TryBuild(candidate, out var plan, out var constructionReason, cancellationToken))
        {
            for (var ordinal = 0; ordinal < candidate.Ensures.Length; ordinal++)
            { PublishUnchecked(ordinal, false, constructionReason); }
            return;
        }
        for (var ordinal = 0; ordinal < candidate.Ensures.Length; ordinal++)
        { PublishUnchecked(ordinal, true, WorkerClaimReason.UnsupportedBody); }
        cancellationToken.ThrowIfCancellationRequested();
        if (backend == null)
        { await ContainerNativeLibrary.InstallZ3ResolverRequiredAsync(typeof(Microsoft.Z3.Context).Assembly, cancellationToken).ConfigureAwait(false); }
        await using var solver = backend == null ? new PassiveCallableSolver(plan!, budgets.QueryRlimit, budgets.MethodRlimit)
            : new PassiveCallableSolver(plan!, backend, resourceBudget!, readConsumedResourceCount);
        prepareRequiresProjection?.Invoke();
        var feasibility = await solver.VerifyFeasibilityAsync(entry =>
        {
            System.ArgumentNullException.ThrowIfNull(entry);
            publishEntry?.Invoke(entry);
        }, cancellationToken).ConfigureAwait(false);
        prepareAssumptionProjection?.Invoke();
        for (var ordinal = 0; ordinal < candidate.Ensures.Length; ordinal++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // A failed feasibility query applies even to a skipped clause.
            // Only semantic uncertainty can be bypassed by a separate proof.
            if (feasibility.Kind == PassiveCallableFeasibilityKind.Unknown &&
                feasibility.Evidence.Reason is WorkerClaimReason.MethodTimeout or WorkerClaimReason.ProjectTimeout or
                    WorkerClaimReason.Canceled or WorkerClaimReason.BackendUnavailable or WorkerClaimReason.InfrastructureFailure or
                    WorkerClaimReason.MalformedBackendResult or WorkerClaimReason.CounterexampleReplayFailed)
            {
                publish(new(ordinal, true, false, feasibility.Evidence, feasibility.Kind, WorkerVacuityKind.None, false));
                continue;
            }
            if (deep[ordinal])
            {
                PublishUnchecked(ordinal, false, WorkerClaimReason.DeepPostcondition);
                continue;
            }
            if (feasibility.Kind == PassiveCallableFeasibilityKind.Unknown && !solver.CanCheckWithoutNormalWitness)
            {
                publish(new(ordinal, true, false, feasibility.Evidence, feasibility.Kind, WorkerVacuityKind.None, false));
                continue;
            }
            var vacuity = feasibility.Kind switch
            {
                PassiveCallableFeasibilityKind.ContradictoryEntry => WorkerVacuityKind.ContradictoryPreconditions,
                PassiveCallableFeasibilityKind.NoModeledNormalReturn => WorkerVacuityKind.NoModeledNormalReturn,
                _ => WorkerVacuityKind.None
            };
            var evidence = vacuity == WorkerVacuityKind.None
                ? await solver.VerifyEnsuresAsync(ordinal, cancellationToken).ConfigureAwait(false)
                : feasibility.Evidence;
            publish(new(ordinal, true, evidence.Outcome != null || evidence.QueryCompleted, evidence,
                feasibility.Kind, vacuity, true));
        }

        void PublishUnchecked(int ordinal, bool enrolled, WorkerClaimReason reason)
        {
            cancellationToken.ThrowIfCancellationRequested();
            publish(new(ordinal, enrolled, false,
                new(null, reason, ImmutableDictionary<IrVarId, IrValue>.Empty, [], []),
                PassiveCallableFeasibilityKind.Unknown, WorkerVacuityKind.None, false));
        }
    }

    private static bool ExceedsDepth(IrTerm value, IrTerm safe, int maximumDepth)
    {
        return IrTermAnalysis.GetDepth(value) > maximumDepth || IrTermAnalysis.GetDepth(safe) > maximumDepth;
    }

    internal static void ValidateEntryOwner(CompilerCallablePreparation preparation, CompilerTotalEntryPreparation entry)
    {
        if (entry.CallableId != preparation.Entry.CallableId)
        { throw new ArgumentException("The entry preparation belongs to another callable.", nameof(preparation)); }
    }

    private static void ValidateSession(ISmtBackend? backend, MethodResourceBudget? resourceBudget)
    {
        if ((backend == null) != (resourceBudget == null))
        { throw new ArgumentException("An injected callable backend requires its matching method resource budget.", nameof(backend)); }
    }

    internal static CallableEntryFeasibility ProjectEntry(PassiveCallableCheckResult entry,
        ImmutableDictionary<string, string> requiresByLabel)
    {
        if (entry.Reason != WorkerClaimReason.None)
        { return CallableEntryFeasibility.Unknown(entry.Reason); }
        if (entry.Outcome is RefutedOutcome)
        { return CallableEntryFeasibility.Feasible; }
        var core = entry.Core.Where(label => label != PassiveCallableVcBuilder.ReceiverLabel).ToImmutableArray();
        if (entry.Outcome is not ProvenOutcome || core.Any(label => !requiresByLabel.ContainsKey(label)))
        { return CallableEntryFeasibility.Unknown(WorkerClaimReason.MalformedBackendResult); }
        return CallableEntryFeasibility.Contradictory(core, core.Select(label => requiresByLabel[label]));
    }
}
