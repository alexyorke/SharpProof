namespace SharpProof.Compiler.Semantics;

internal static class EffectClaimDeclarations
{
    internal static ImmutableArray<EffectClaimDeclaration> Declare(
        IMethodSymbol method, CompilerSemanticSession session, CancellationToken cancellationToken)
    {
        method = ArgumentNullGuard.NotNull(method, nameof(method));
        session = ArgumentNullGuard.NotNull(session, nameof(session));
        var ownAttributes = ContractSelectionInventory.GetCallableAttributes(method).ToImmutableArray();
        var companionAttributes = session.Attributes.GetCompanionEffectAttributes(session.ResolveCompanionMember(method));
        var attributes = ownAttributes.AddRange(companionAttributes);
        var sources = (ImmutableArray<AttributeData>[])[ownAttributes, companionAttributes];
        var summaryContracts = attributes.Where(attribute => ContractSelectionInventory.Is(attribute, session.Attributes.EffectContract)).ToImmutableArray();
        cancellationToken.ThrowIfCancellationRequested();
        var contract = summaryContracts.IsDefaultOrEmpty
            ? new EffectContractResolution(EffectContractResolutionKind.Missing, EffectSummary.Bottom)
            : session.ResolveEffectContract(method);
        var declared = summaryContracts.IsDefaultOrEmpty ? default : EffectSummaryProjector.Project(contract.Summary);
        var bodyless = method is { IsAbstract: true } or { IsExtern: true };
        var trusted = bodyless && contract.Kind == EffectContractResolutionKind.Valid && declared.IsComplete;
        var throws = contract.Summary.Throws;
        var evaluations = ImmutableArray.CreateBuilder<EffectClaimDeclaration>(6);
        Add(attributes.Where(attribute => ContractSelectionInventory.Is(attribute, session.Attributes.EnforcePure)).ToImmutableArray(), EffectEvaluationContractKind.EnforcePure, EffectClaimConstraint.Empty,
            established: EffectContractMappings.IsObservablePure(contract.Summary));
        Add(attributes.Where(attribute => ContractSelectionInventory.Is(attribute, session.Attributes.ZeroAllocations)).ToImmutableArray(), EffectEvaluationContractKind.ZeroAllocations, EffectClaimConstraint.Empty,
            established: (declared.Effects & EffectContractKind.Allocates) == 0);
        // A trusted boundary is one declaration: decode own+companion together. Otherwise each source declares alone, so a companion allowance never widens the target's own.
        foreach (var declaration in trusted ? (ImmutableArray<AttributeData>[])[attributes] : sources)
        {
            var capabilitiesAttributes = declaration.Where(attribute => ContractSelectionInventory.Is(attribute, session.Attributes.AllowedCapabilities)).ToImmutableArray();
            var capabilities = EffectContractArguments.DecodeCapabilities(capabilitiesAttributes, static (_, _, _) => { });
            Add(capabilitiesAttributes, EffectEvaluationContractKind.AllowedCapabilities,
                new EffectClaimConstraint(EffectContractKind.None, capabilities.Value, []), capabilities.IsValid,
                (declared.Capabilities & ~capabilities.Value) == 0);
        }
        Add(attributes.Where(attribute => ContractSelectionInventory.Is(attribute, session.Attributes.DoesNotThrow)).ToImmutableArray(), EffectEvaluationContractKind.DoesNotThrow, EffectClaimConstraint.Empty,
            established: throws.IsEmpty);
        foreach (var declaration in trusted ? (ImmutableArray<AttributeData>[])[attributes] : sources)
        {
            var allowedExceptions = declaration.Where(attribute => ContractSelectionInventory.Is(attribute, session.Attributes.AllowedExceptions)).ToImmutableArray();
            var exceptions = EffectContractArguments.DecodeAllowedExceptions(allowedExceptions, session.Compilation, static (_, _, _) => { });
            Add(allowedExceptions, EffectEvaluationContractKind.AllowedExceptions,
                new EffectClaimConstraint(EffectContractKind.None, EffectContractCapabilityKind.None, exceptions.Types), exceptions.IsValid,
                !throws.IncludesUnknown && throws.Types.All(type => exceptions.Types.Any(allowed => EffectTypeFacts.IsDerivedFrom(
                    type ?? throw new ArgumentNullException(nameof(type)), allowed ?? throw new ArgumentNullException(nameof(allowed))))));
        }
        Add(summaryContracts, EffectEvaluationContractKind.EffectContract,
            new EffectClaimConstraint(declared.Effects, declared.Capabilities, contract.Summary.Throws.Types),
            contract.Kind != EffectContractResolutionKind.Invalid, true);
        foreach (var attribute in attributes.Where(attribute => ContractSelectionInventory.Is(attribute, session.Attributes.ResourceUpperBound)))
        {
            var resource = ResourceUpperBoundContract.Decode(method, attribute);
            var constraint = EffectClaimConstraint.Empty with
            {
                ResourceUpperBound = resource ?? new ResourceBoundConstraint(ResourceCostMetric.LoopBodyEntries, ResourceExpression.Zero)
            };
            var valid = resource is not null;
            evaluations.Add(new(EffectEvaluationContractKind.ResourceUpperBound, [attribute], EffectEvaluationOutcome.Unknown,
                valid ? EffectEvaluationReason.EffectSummaryIncomplete : EffectEvaluationReason.UnsupportedContract,
                valid ? EffectEvaluationCertainty.IncompleteMayEffectSummary : EffectEvaluationCertainty.Unavailable,
                "native-resource", constraint));
        }
        return evaluations.ToImmutable();

        void Add(ImmutableArray<AttributeData> selected, EffectEvaluationContractKind kind, EffectClaimConstraint constraint,
            bool valid = true, bool established = false)
        {
            if (selected.IsDefaultOrEmpty)
            { return; }
            established &= trusted && valid;
            var projected = EffectEvaluationProjections.Classify(
                established, false, valid, trusted, trusted, EffectEvaluationReason.EffectSummaryIncomplete);
            var (outcome, reason, certainty) = EffectEvaluationProducerTupleCatalog.Require(
                projected.Outcome, projected.Reason, projected.Certainty);
            evaluations.Add(new EffectClaimDeclaration(kind, selected, outcome, reason, certainty,
                trusted ? "trusted-boundary" : "native", constraint));
        }
    }
}
