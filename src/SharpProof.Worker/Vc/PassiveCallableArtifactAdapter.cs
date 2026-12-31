namespace SharpProof.Worker;

internal static class PassiveCallableArtifactAdapter
{
    internal static PassiveCallableCandidate EnrollShadow(CompilerDecodedShadowBody preparation)
    {
        ArgumentNullGuard.NotNull(preparation, nameof(preparation));
        var total = preparation.Body;
        return new(total.CallableId, total.Program,
            [.. total.Parameters.Select(static parameter => ((parameter.Entry.IsDefault || parameter.Current.IsDefault || parameter.Old.IsDefault) ? throw new System.ArgumentException("Value must be initialized.", nameof(parameter)) : (new PassiveParameterBinding(parameter.Entry, parameter.Current, parameter.Old))))],
            total.Result, [], [], false,
            [.. total.CallPreconditions.Select(static call => new PassiveCallPrecondition(call.Instruction, call.Value, call.Safe))]);
    }

    internal static PassiveCallableCandidate? Enroll(CompilerCallablePreparation preparation, bool effectClaim = false)
    {
        ArgumentNullGuard.NotNull(preparation, nameof(preparation));
        var total = preparation.Total;
        if (total == null)
        { return null; }
        if (total.CallableId != preparation.Entry.CallableId ||
            !total.Clauses.Where(clause => clause.Kind == CompilerContractKind.Ensures)
                .Select(clause => clause.ClaimId).SequenceEqual(preparation.Entry.ClaimIds.Take(total.Clauses.Count(clause => clause.Kind == CompilerContractKind.Ensures)), StringComparer.Ordinal))
        { throw new ArgumentException("The Total preparation belongs to another manifest callable.", nameof(preparation)); }
        ImmutableArray<PassiveContractClause> Clauses(CompilerContractKind kind)
        {
            return [.. total.Clauses.Where(clause => clause.Kind == kind)
                .Select(clause => new PassiveContractClause(clause.Value, clause.Safe, clause.Operation))];
        }
        return new(preparation.Entry.CallableId, total.Program,
            [.. total.Parameters.Select(parameter => ((parameter.Entry.IsDefault || parameter.Current.IsDefault || parameter.Old.IsDefault) ? throw new System.ArgumentException("Value must be initialized.", nameof(parameter)) : (new PassiveParameterBinding(parameter.Entry, parameter.Current, parameter.Old))))],
            total.Result, Clauses(CompilerContractKind.Requires), Clauses(CompilerContractKind.Ensures), total.IsBodyAbstraction,
            [.. total.CallPreconditions.Select(call => new PassiveCallPrecondition(call.Instruction, call.Value, call.Safe))], total.DisjointInputs)
        {
            HasReceiver = total.HasReceiver,
            TrustsExceptionMessages = effectClaim && TrustsExceptionMessages(preparation.Entry)
        };
    }

    internal static bool IsTrustedBoundaryAssumption(WorkerAssumptionEvidence assumption, string id)
    {
        return assumption.Kind == WorkerAssumptionKind.TrustedBoundary && assumption.Id == id;
    }

    internal static bool TrustsExceptionMessages(WorkerCallableManifestEntry entry)
    {
        ArgumentNullGuard.NotNull(entry, nameof(entry));
        var id = ExceptionMessageTrust.AssumptionId(entry.CallableId);
        return entry.Assumptions.Any(assumption => IsTrustedBoundaryAssumption(assumption, id));
    }
}
