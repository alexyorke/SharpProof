using System.Text.Json;

namespace SharpProof.Worker;

internal static class NativeResourceContractVerifier
{
    internal static async Task<WorkerClaimResult> VerifyAsync(CompilerCallablePreparation target,
        CompilerEffectClaimArtifact claim, WorkerBudgets budgets, CancellationToken cancellation,
        MethodResourceBudget? resourceBudget = null)
    {
        target = ArgumentNullGuard.NotNull(target, nameof(target));
        claim = ArgumentNullGuard.NotNull(claim, nameof(claim));
        budgets = ArgumentNullGuard.NotNull(budgets, nameof(budgets));
        var result = Verify(target, claim, cancellation);
        if (claim.Constraint.ResourceUpperBound?.Metric is WorkerResourceMetric.SourceActivationDepth or WorkerResourceMetric.SourceStackBytes ||
            result.ResourceBound?.UnknownReason != "ResourceBoundComparisonUnproved")
        { return result; }
        return await WithinReplayBudgetAsync(result, async () =>
        {
            var limit = ResourceExpressionCodec.DecodeForCallable(claim.Constraint.ResourceUpperBound!.UpperBound,
                target.Entry.CallableId, target.Total!, cancellation);
            var violation = await NativeResourceViolationReplay.FindAsync(target, claim, limit, budgets, cancellation, resourceBudget).ConfigureAwait(false);
            if (violation is null)
            { return result; }
            return ProjectReplayViolation(target, claim, result, violation, cancellation);
        }, cancellation).ConfigureAwait(false);
    }

    // No incomplete replay result crosses the publication boundary when a
    // bounded resource operation exhausts its construction or display budget.
    private static async Task<WorkerClaimResult> WithinReplayBudgetAsync(WorkerClaimResult fallback,
        Func<Task<WorkerClaimResult>> replay, CancellationToken cancellation)
    {
        fallback = ArgumentNullGuard.NotNull(fallback, nameof(fallback));
        replay = ArgumentNullGuard.NotNull(replay, nameof(replay));
        cancellation.ThrowIfCancellationRequested();
        try
        { return await replay().ConfigureAwait(false); }
        catch (ResourceExpressionLimitException)
        {
            fallback = fallback with { Reason = WorkerClaimReason.ResourceLimit };
            fallback = fallback with { ResourceBound = fallback.ResourceBound! with { UnknownReason = "ResourceReplayBudgetExceeded" } };
            return fallback;
        }
    }

    // A replay candidate is not a publishable resource refutation until the
    // independent program and layout premises have been admitted here.
    private static WorkerClaimResult ProjectReplayViolation(CompilerCallablePreparation target,
        CompilerEffectClaimArtifact claim, WorkerClaimResult fallback, WorkerClaimResult violation,
        CancellationToken cancellation)
    {
        target = ArgumentNullGuard.NotNull(target, nameof(target));
        claim = ArgumentNullGuard.NotNull(claim, nameof(claim));
        fallback = ArgumentNullGuard.NotNull(fallback, nameof(fallback));
        violation = ArgumentNullGuard.NotNull(violation, nameof(violation));
        if (claim.Constraint.ResourceUpperBound!.Metric is WorkerResourceMetric.PeakAuxiliaryBytes or WorkerResourceMetric.RetainedBytes)
        {
            var lifetimeLayout = new NativeResourceLayoutBinding(target);
            if (lifetimeLayout.Bind() is null)
            { return fallback; }
            violation = lifetimeLayout.Project(violation);
            return violation;
        }
        var metadata = new NativeResourceMetadataBinding(target);
        var check = NativeResourceProgramVerifier.Verify(target.ResourceProgram!, target.Entry.CallableId, target.Total!, metadata.Bind, cancellation);
        if (!check.Verified)
        { return fallback; }
        var layout = new NativeResourceLayoutBinding(target);
        if (claim.Constraint.ResourceUpperBound!.Metric == WorkerResourceMetric.AllocatedBytes && layout.Bind() is null)
        { return fallback; }
        violation = metadata.Project(violation);
        if (claim.Constraint.ResourceUpperBound.Metric == WorkerResourceMetric.AllocatedBytes)
        { violation = layout.Project(violation); }
        return violation;
    }

    internal static WorkerClaimResult Verify(CompilerCallablePreparation target, CompilerEffectClaimArtifact claim, CancellationToken cancellation)
    {
        target = ArgumentNullGuard.NotNull(target, nameof(target));
        claim = ArgumentNullGuard.NotNull(claim, nameof(claim));
        cancellation.ThrowIfCancellationRequested();
        var constraint = claim.Constraint.ResourceUpperBound;
        if (claim.ContractKind != WorkerEffectContractKind.ResourceUpperBound || constraint is null ||
            !target.Entry.ClaimIds.Contains(claim.ClaimId))
        { throw new ArgumentException("The resource claim is not owned by this callable.", nameof(claim)); }
        CompilerEffectClaimArtifactCodec.Validate(claim);
        return new ResourceClaim(target, claim, constraint, cancellation).Verify();
    }

    // One resource claim of one callable. Each step reads the same four inputs.
    private sealed class ResourceClaim
    {
        private readonly CompilerCallablePreparation _target;
        private readonly CompilerEffectClaimArtifact _claim;
        private readonly WorkerResourceConstraint _constraint;
        private readonly CancellationToken _cancellation;

        internal ResourceClaim(CompilerCallablePreparation target, CompilerEffectClaimArtifact claim,
            WorkerResourceConstraint constraint, CancellationToken cancellation)
        {
            _target = ArgumentNullGuard.NotNull(target, nameof(target));
            _claim = ArgumentNullGuard.NotNull(claim, nameof(claim));
            _constraint = ArgumentNullGuard.NotNull(constraint, nameof(constraint));
            _cancellation = cancellation;
        }

        internal WorkerClaimResult Verify()
        {
            if (_claim.Reason == WorkerClaimReason.UnsupportedContract)
            { return Unknown("UnsupportedResourceContract", WorkerClaimReason.UnsupportedContract); }
            if (_target.ForkJoinProjection != null)
            {
                if (_constraint.IsAsymptotic)
                { return Unknown("ResourceGrowthTaskModelUnsupported", WorkerClaimReason.UnsupportedBody); }
                try
                { return VerifyTaskJoin(); }
                catch (ResourceExpressionLimitException)
                { return Unknown("ForkJoinResourceBudgetExceeded", WorkerClaimReason.ResourceLimit); }
                catch (InvalidDataException)
                { return Unknown("ForkJoinDeclaredBoundInvalid", WorkerClaimReason.UnsupportedContract); }
            }
            if (_target.Total is not { IsBodyAbstraction: false } owner || !owner.EffectsCompleteAtEntry)
            { return Unknown("ResourceEntryUnavailable", WorkerClaimReason.UnsupportedBody); }
            if (!owner.ValidEffectClaimIds.Contains(_claim.ClaimId))
            { return Unknown("UnsupportedResourceContract", WorkerClaimReason.UnsupportedContract); }
            try
            {
                var limit = ResourceExpressionCodec.DecodeForCallable(_constraint.UpperBound, _target.Entry.CallableId, owner, _cancellation);
                if (_constraint.Metric is WorkerResourceMetric.PeakAuxiliaryBytes or WorkerResourceMetric.RetainedBytes)
                { return VerifyLifetime(owner, limit); }
                return VerifyCumulative(owner, limit);
            }
            catch (InvalidDataException) { return Unknown("MalformedResourceEvidence", WorkerClaimReason.UnsupportedContract); }
            catch (ResourceExpressionLimitException) { return Unknown("ResourceProofBudgetExceeded", WorkerClaimReason.ResourceLimit); }
        }

        // Peak and retained bytes: the memory program, or the allocation envelope when it has no bounds.
        private WorkerClaimResult VerifyLifetime(CompilerTotalCallablePreparation owner, ResourceExpression limit)
        {
            var lifetimeLayout = new NativeResourceLayoutBinding(_target);
            var context = lifetimeLayout.Bind();
            if (context is null)
            { return Unknown("ResourceLayoutAssumptionsNotBound", WorkerClaimReason.UnsupportedBody); }
            var memory = ResourceMemoryProgram.Evaluate(owner.Program, context, _cancellation);
            NativeResourceMetadataBinding? envelopeMetadata = null;
            ResourceExpression memoryUpper;
            if (memory.Bounds is { } bounds)
            {
                memoryUpper = ResourceExpression.Literal(_constraint.Metric == WorkerResourceMetric.PeakAuxiliaryBytes
                    ? bounds.PeakAuxiliaryUpper : bounds.RetainedUpper);
            }
            else
            {
                if (_target.ResourceProgram is null || !NativeResourceMemoryEnvelope.Admits(owner, _cancellation))
                { return Unknown(memory.UnknownReason ?? "ResourceMemoryProofUnavailable", WorkerClaimReason.UnsupportedBody); }
                envelopeMetadata = new(_target);
                var costs = NativeResourceProgramVerifier.Verify(_target.ResourceProgram, _target.Entry.CallableId, owner, envelopeMetadata.Bind, _cancellation);
                if (!costs.Verified)
                { return Unknown(costs.UnknownReason ?? "ResourceProofUnavailable", WorkerClaimReason.UnsupportedBody); }
                var allocation = NativeResourceAllocationVerifier.Verify(_target.ResourceProgram, _target.Entry.CallableId, owner, context, _cancellation);
                if (allocation.ConditionalUpperBound is not { } cumulativeUpper)
                { return Unknown(allocation.UnknownReason ?? "ResourceAllocationProofUnavailable", WorkerClaimReason.UnsupportedBody); }
                var scalarOutput = owner.Result is not { } output ||
                    owner.Program.Factory.GetTypeInfo(owner.Program.Factory.GetVariableInfo(output).Type).Kind is IrTypeKind.Integer or IrTypeKind.Boolean;
                memoryUpper = _constraint.Metric == WorkerResourceMetric.RetainedBytes && scalarOutput ? ResourceExpression.Zero : cumulativeUpper;
            }
            if (!ResourceBoundOrder.Proves(memoryUpper, limit, _cancellation))
            { return Unknown("ResourceBoundComparisonUnproved", WorkerClaimReason.SolverIncomplete); }
            var memoryResult = CallableClaimResultAssembler.Create(_target, _claim.ClaimId, WorkerClaimOutcome.Proven,
                WorkerClaimReason.None, WorkerEffectEvidenceCertainty.CompleteMayEffectSummary, projectAssumptions: false);
            memoryResult.Assumptions = CallableClaimResultAssembler.MarkAssumptionsUsed(_target, ImmutableHashSet<string>.Empty.WithComparer(StringComparer.Ordinal));
            memoryResult.ProofCore = ["native-resource:" + _claim.ClaimId,
                "resource-memory-model:" + ResourceMemoryTrace.ModelId,
                "resource-memory-program:" + WorkerProtocolJson.ComputeSha256([.. JsonSerializer.SerializeToUtf8Bytes(
                    PortableIrGraphCodec.Encode(owner.Program, [], _cancellation).Graph)])];
            memoryResult = memoryResult with { ResourceBound = Evidence(memoryUpper.ToDisplayString(), null, memoryUpper) };
            memoryResult = memoryResult with { ResourceBound = memoryResult.ResourceBound! with { Expected = new() { UnknownReason = "ResourceExpectedMetricUnsupported" } } };
            memoryResult.ProofCore = [.. memoryResult.ProofCore, "resource-asymptotic-model:" + WorkerResourceModels.Asymptotic];
            if (envelopeMetadata != null)
            {
                memoryResult.ProofCore = [.. memoryResult.ProofCore,
                    "resource-memory-envelope:" + NativeResourceMemoryEnvelope.ModelId,
                    "resource-program:" + WorkerProtocolJson.ComputeSha256([.. ResourceProgramCodec.Encode(_target.ResourceProgram!, _cancellation)])];
                memoryResult = envelopeMetadata.Project(memoryResult);
            }
            memoryResult = lifetimeLayout.Project(memoryResult);
            return memoryResult;
        }

        // Loop entries, allocations, allocated bytes and source stack metrics.
        private WorkerClaimResult VerifyCumulative(CompilerTotalCallablePreparation owner, ResourceExpression limit)
        {
            if (_target.ResourceProgram is null)
            { return Unknown(_target.ResourceUnknownReason ?? "ResourceProgramUnavailable", WorkerClaimReason.UnsupportedBody); }
            var metadata = new NativeResourceMetadataBinding(_target);
            var check = NativeResourceProgramVerifier.Verify(_target.ResourceProgram, _target.Entry.CallableId, owner, metadata.Bind, _cancellation);
            if (!check.Verified)
            { return Unknown(check.UnknownReason ?? "ResourceProofUnavailable", WorkerClaimReason.UnsupportedBody); }
            ResourceExpression? stackUpper = null;
            if (_constraint.Metric is WorkerResourceMetric.SourceActivationDepth or WorkerResourceMetric.SourceStackBytes)
            {
                var stack = NativeResourceStackVerifier.Derive(_target.ResourceProgram, _cancellation);
                if (stack.Bounds is not { } stackBounds)
                { return Unknown(stack.UnknownReason ?? "ResourceStackProofUnavailable", WorkerClaimReason.UnsupportedBody); }
                stackUpper = _constraint.Metric == WorkerResourceMetric.SourceActivationDepth ? stackBounds.Depth : stackBounds.StorageBytes;
            }
            var layout = new NativeResourceLayoutBinding(_target);
            ResourceExpression? bytes = null;
            ResourceRuntimeLayoutContext? expectedLayout = null;
            if (_constraint.Metric == WorkerResourceMetric.AllocatedBytes)
            {
                var context = layout.Bind();
                if (context is null)
                { return Unknown("ResourceLayoutAssumptionsNotBound", WorkerClaimReason.UnsupportedBody); }
                expectedLayout = context;
                var allocation = NativeResourceAllocationVerifier.Verify(_target.ResourceProgram, _target.Entry.CallableId, owner, context, _cancellation);
                if (allocation.ConditionalUpperBound is not { } allocationUpper)
                { return Unknown(allocation.UnknownReason ?? "ResourceAllocationProofUnavailable", WorkerClaimReason.UnsupportedBody); }
                bytes = allocationUpper;
            }
            var upper = SelectUpperBound(_constraint.Metric, check.Cost!, bytes, stackUpper);
            var lower = _constraint.Metric switch
            {
                WorkerResourceMetric.LoopBodyEntries => check.LowerCost?.LoopEntries,
                WorkerResourceMetric.ArrayAllocations => check.LowerCost?.Arrays,
                WorkerResourceMetric.AllocatedElements => check.LowerCost?.Elements,
                _ => null
            };
            if (_constraint.IsAsymptotic)
            {
                var allowed = ResourceAsymptoticGrowth.Analyze(limit, _cancellation);
                var inferred = ResourceAsymptoticGrowth.Analyze(upper, _cancellation);
                if (!allowed.Covers(inferred))
                {
                    // A loose upper bound cannot establish a violation. Use only a
                    // lower bound from the independently checked normal domain.
                    var exceeded = check.LowerDomainVerified && lower is not null &&
                        ResourceAsymptoticGrowth.Analyze(lower, _cancellation).Exceeds(allowed);
                    return Unknown(exceeded ? "ResourceGrowthLimitExceeded" :
                        inferred.UnknownReason ?? "ResourceGrowthComparisonUnproved", WorkerClaimReason.SolverIncomplete);
                }
            }
            else if (!ResourceBoundOrder.Proves(upper, limit, _cancellation))
            { return Unknown("ResourceBoundComparisonUnproved", WorkerClaimReason.SolverIncomplete); }
            var result = CallableClaimResultAssembler.Create(_target, _claim.ClaimId, WorkerClaimOutcome.Proven,
                WorkerClaimReason.None, WorkerEffectEvidenceCertainty.CompleteMayEffectSummary, projectAssumptions: false);
            result.Assumptions = CallableClaimResultAssembler.MarkAssumptionsUsed(_target, ImmutableHashSet<string>.Empty.WithComparer(StringComparer.Ordinal));
            result.ProofCore = ["native-resource:" + _claim.ClaimId,
                "resource-program:" + WorkerProtocolJson.ComputeSha256([.. ResourceProgramCodec.Encode(_target.ResourceProgram, _cancellation)])];
            if (stackUpper != null)
            { result.ProofCore = [.. result.ProofCore, "resource-stack-model:" + NativeResourceStackVerifier.ModelId]; }
            result = result with { ResourceBound = Evidence(upper.ToDisplayString(), null, upper) };
            if (stackUpper is null)
            {
                result = result with { ResourceBound = result.ResourceBound! with { Accounting = NativeResourceAccountingVerifier.Evidence(_target.ResourceProgram, _cancellation) } };
                if (result.ResourceBound!.Accounting.Length != 0)
                { result.ProofCore = [.. result.ProofCore, "resource-accounting:" + NativeResourceAccountingVerifier.ModelId]; }
            }
            result = result with
            {
                ResourceBound = result.ResourceBound! with
                {
                    Expected = NativeResourceExpectedVerifier.Project(NativeResourceExpectedVerifier.Verify(
                _target.ResourceProgram, (ResourceCostMetric)_constraint.Metric, _target.Entry.CallableId, owner, expectedLayout, metadata.Bind, _cancellation))
                }
            };
            if (result.ResourceBound!.Expected!.UnknownReason is null)
            {
                result.ProofCore = [.. result.ProofCore, "resource-input-model:" + NativeResourceExpectedVerifier.ModelId,
                "resource-input-record:" + WorkerProtocolJson.ComputeSha256([.. JsonSerializer.SerializeToUtf8Bytes(result.ResourceBound!.Expected, WorkerProtocolJson.Options)])];
            }
            result = result with
            {
                ResourceBound = result.ResourceBound! with
                {
                    Asymptotic = result.ResourceBound!.Asymptotic! with
                    {
                        Lower = LowerEvidence(result.ResourceBound!.Asymptotic!, lower,
                check.LowerDomainUnknownReason, _cancellation)
                    }
                }
            };
            if (result.ResourceBound!.Asymptotic!.Lower!.UnknownReason is null)
            { result.ProofCore = [.. result.ProofCore, "resource-normal-domain:" + NativeResourceNormalDomain.ModelId]; }
            result.ProofCore = [.. result.ProofCore, "resource-asymptotic-model:" + WorkerResourceModels.Asymptotic];
            result = metadata.Project(result);
            if (_constraint.Metric == WorkerResourceMetric.AllocatedBytes)
            { result = layout.Project(result); }
            return result;
        }

        private WorkerClaimResult VerifyTaskJoin()
        {
            if (_constraint.Metric == WorkerResourceMetric.AllocatedBytes)
            {
                var runtimeDependency = NativeResourceTaskBinding.Bind(_target, _cancellation);
                if (runtimeDependency is null)
                { return Unknown("ForkJoinRuntimePremiseNotBound", WorkerClaimReason.UnsupportedBody); }
                var faultLayout = new NativeResourceLayoutBinding(_target);
                if (faultLayout.Bind() is not { } faultContext)
                { return Unknown("TaskStorageLayoutPremiseNotBound", WorkerClaimReason.UnsupportedBody); }
                if (_target.ForkJoinProjection!.RuntimePremises is null)
                {
                    var routes = NativeTaskPrimitiveHelperRouteVerifier.Check(_target.ForkJoinProjection!, _target.TotalEntry!, faultContext, _cancellation);
                    return Unknown(routes.UnknownReason ?? "TaskRuntimeFaultFrameCompositionUnproved", WorkerClaimReason.UnsupportedBody);
                }
                var binding = NativeResourceTaskRuntimeBinding.Bind(_target, _cancellation);
                if (binding.Inputs is not { } runtimeInputs)
                { return Unknown(binding.UnknownReason ?? "TaskRuntimePremisesUnproved", WorkerClaimReason.UnsupportedBody); }
                var runtimeCheck = NativeTaskRuntimeCostVerifier.Check(_target.ForkJoinProjection!, _target.TotalEntry!,
                    faultContext, runtimeInputs, _cancellation);
                if (runtimeCheck.CumulativeUpper is not { } runtimeUpper)
                { return Unknown(runtimeCheck.UnknownReason ?? "TaskRuntimeCostUnproved", WorkerClaimReason.UnsupportedBody); }
                var runtimeLimit = ResourceExpressionCodec.DecodeForCallable(_constraint.UpperBound, _target.Entry.CallableId, _target.TotalEntry!, _cancellation);
                if (!ResourceBoundOrder.Proves(runtimeUpper, runtimeLimit, _cancellation))
                { return Unknown("TaskRuntimeBoundComparisonUnproved", WorkerClaimReason.SolverIncomplete); }
                var runtimeResult = CallableClaimResultAssembler.Create(_target, _claim.ClaimId, WorkerClaimOutcome.Proven,
                    WorkerClaimReason.None, WorkerEffectEvidenceCertainty.CompleteMayEffectSummary, projectAssumptions: false);
                runtimeResult.Assumptions = CallableClaimResultAssembler.MarkAssumptionsUsed(_target,
                    ImmutableHashSet.Create(StringComparer.Ordinal, runtimeDependency.AssumptionId));
                runtimeResult.ProofCore = ["native-resource:" + _claim.ClaimId,
                    "resource-task-model:" + runtimeDependency.RuntimeModel,
                    "resource-task-projection:" + WorkerProtocolJson.ComputeSha256([.. CompilerForkJoinProjectionCodec.Encode(
                        _target.ForkJoinProjection!, _target.TotalEntry!, _cancellation)]),
                    "resource-task-runtime-model:" + NativeTaskRuntimeCostVerifier.Model,
                    "resource-task-compiler-carriers:" + NativeTaskCarrierStorageVerifier.Model,
                    "resource-asymptotic-model:" + WorkerResourceModels.Asymptotic];
                runtimeResult = runtimeResult with { ResourceBound = Evidence(runtimeUpper.ToDisplayString(), null, runtimeUpper) };
                runtimeResult = runtimeResult with
                {
                    ResourceBound = runtimeResult.ResourceBound! with
                    {
                        ExecutionScope = WorkerResourceModels.TaskRuntimeScope,
                        MetadataAssumptions = [runtimeDependency],
                        Asymptotic = runtimeResult.ResourceBound!.Asymptotic! with
                        { Lower = new() { UnknownReason = "ResourceLowerTaskRuntimeDomainUnproved" } },
                        Expected = new() { UnknownReason = "ResourceExpectedTaskModelUnsupported" }
                    }
                };
                runtimeResult = faultLayout.Project(runtimeResult);
                return NativeResourceTaskRuntimeBinding.Project(_target, runtimeResult, binding);
            }
            var lifetime = _constraint.Metric is WorkerResourceMetric.PeakAuxiliaryBytes or WorkerResourceMetric.RetainedBytes;
            var sourceAllocation = _constraint.Metric is WorkerResourceMetric.ArrayAllocations or WorkerResourceMetric.AllocatedElements;
            if (_constraint.Metric != WorkerResourceMetric.LoopBodyEntries && !sourceAllocation && !lifetime)
            { return Unknown("ForkJoinResourceMetricUnsupported", WorkerClaimReason.UnsupportedBody); }
            var dependency = NativeResourceTaskBinding.Bind(_target, _cancellation);
            if (dependency is null)
            { return Unknown("ForkJoinRuntimePremiseNotBound", WorkerClaimReason.UnsupportedBody); }
            try
            {
                var projection = _target.ForkJoinProjection!;
                var entry = _target.TotalEntry!;
                WorkerResourceMetadataAssumption? storage = null;
                NativeResourceLayoutBinding? layout = null;
                ResourceExpression upper;
                if (lifetime)
                {
                    storage = NativeResourceTaskBinding.BindStorage(_target, _cancellation);
                    if (storage == null)
                    { return Unknown("TaskStorageRuntimePremiseNotBound", WorkerClaimReason.UnsupportedBody); }
                    layout = new(_target);
                    if (layout.Bind() is not { } context)
                    { return Unknown("TaskStorageLayoutPremiseNotBound", WorkerClaimReason.UnsupportedBody); }
                    var memory = NativeTaskStorageVerifier.Check(projection, entry, context, _cancellation);
                    var candidate = _constraint.Metric == WorkerResourceMetric.PeakAuxiliaryBytes ? memory.PeakUpper : memory.RetainedUpper;
                    if (candidate is not { } bytes)
                    { return Unknown(memory.UnknownReason ?? "TaskStorageUnproved", WorkerClaimReason.UnsupportedBody); }
                    upper = bytes;
                }
                else
                {
                    var check = NativeForkJoinSourceCostVerifier.Check(projection, entry, _cancellation);
                    if (check.Upper is not { } costs)
                    { return Unknown(check.UnknownReason ?? "ForkJoinSourceCostUnproved", WorkerClaimReason.UnsupportedBody); }
                    // The closed compiler projection owns one source params
                    // array, allocated before any child callback can run. Count
                    // it even for prefixes that stop before the join is created.
                    upper = _constraint.Metric switch
                    {
                        WorkerResourceMetric.ArrayAllocations => ResourceExpression.Add(costs.Arrays, ResourceExpression.One),
                        WorkerResourceMetric.AllocatedElements => ResourceExpression.Add(costs.Elements, ResourceExpression.Literal(projection.Children.Length)),
                        // The metric check above admits only the three arms here.
                        var metric => metric == WorkerResourceMetric.LoopBodyEntries ? costs.LoopEntries
                            : throw new InvalidOperationException("Unsupported fork-join resource metric.")
                    };
                }
                var limit = ResourceExpressionCodec.DecodeForCallable(_constraint.UpperBound, _target.Entry.CallableId, entry, _cancellation);
                if (!ResourceBoundOrder.Proves(upper, limit, _cancellation))
                { return Unknown(lifetime ? "ForkJoinLifetimeBoundComparisonUnproved" : "ForkJoinBoundComparisonUnproved", WorkerClaimReason.SolverIncomplete); }
                var result = CallableClaimResultAssembler.Create(_target, _claim.ClaimId, WorkerClaimOutcome.Proven,
                    WorkerClaimReason.None, WorkerEffectEvidenceCertainty.CompleteMayEffectSummary, projectAssumptions: false);
                var used = new HashSet<string>(StringComparer.Ordinal) { dependency.AssumptionId };
                if (storage != null)
                { used.Add(storage.AssumptionId); }
                result.Assumptions = CallableClaimResultAssembler.MarkAssumptionsUsed(_target, used.ToImmutableHashSet(StringComparer.Ordinal));
                result.ProofCore = ["native-resource:" + _claim.ClaimId,
                    "resource-task-model:" + dependency.RuntimeModel,
                    "resource-task-projection:" + WorkerProtocolJson.ComputeSha256([.. CompilerForkJoinProjectionCodec.Encode(projection, entry, _cancellation)]),
                    "resource-asymptotic-model:" + WorkerResourceModels.Asymptotic];
                if (storage != null)
                {
                    result.ProofCore = [.. result.ProofCore, "resource-task-storage-model:" + storage.RuntimeModel,
                        "resource-task-compiler-carriers:" + NativeTaskCarrierStorageVerifier.Model];
                }
                result = result with { ResourceBound = Evidence(upper.ToDisplayString(), null, upper) };
                result = result with
                {
                    ResourceBound = result.ResourceBound! with
                    {
                        ExecutionScope = lifetime ? WorkerResourceModels.TaskStorageScope :
                    sourceAllocation ? WorkerResourceModels.TaskSourceAllocationScope : WorkerResourceModels.TaskJoinScope
                    }
                };
                result = result with { ResourceBound = result.ResourceBound! with { MetadataAssumptions = storage == null ? [dependency] : [dependency, storage] } };
                result = result with { ResourceBound = result.ResourceBound! with { Asymptotic = result.ResourceBound!.Asymptotic! with { Lower = new() { UnknownReason = "ResourceLowerTaskDomainUnproved" } } } };
                result = result with { ResourceBound = result.ResourceBound! with { Expected = new() { UnknownReason = "ResourceExpectedTaskModelUnsupported" } } };
                if (lifetime)
                { result = layout!.Project(result); }
                return result;
            }
            catch (ResourceExpressionLimitException)
            { return Unknown("ForkJoinResourceBudgetExceeded", WorkerClaimReason.ResourceLimit); }
            catch (InvalidDataException)
            { return Unknown("ForkJoinDeclaredBoundInvalid", WorkerClaimReason.UnsupportedContract); }
        }

        private WorkerResourceBoundEvidence Evidence(string? inferred, string? reason, ResourceExpression? upper = null)
        {
            return new()
            {
                Metric = _constraint.Metric,
                CostModel = _constraint.CostModel,
                DeclaredBoundSha256 = WorkerProtocolJson.ComputeSha256([.. _constraint.UpperBound]),
                InferredUpperBound = inferred,
                UnknownReason = reason,
                Asymptotic = upper is null ? null : AsymptoticEvidence(upper, _cancellation)
            };
        }

        private WorkerClaimResult Unknown(string reason, WorkerClaimReason kind)
        {
            reason = ArgumentNullGuard.NotNull(reason, nameof(reason));
            var result = NativeEffectClaims.Unknown(_target, _claim.ClaimId, kind);
            result = result with { ResourceBound = Evidence(null, reason) };
            return result;
        }
    }
    private static ResourceExpression SelectUpperBound(WorkerResourceMetric metric, NativeResourceCost cost,
        ResourceExpression? bytes, ResourceExpression? stack)
    {
        cost = ArgumentNullGuard.NotNull(cost, nameof(cost));
        return metric switch
        {
            WorkerResourceMetric.LoopBodyEntries => cost.LoopEntries,
            WorkerResourceMetric.ArrayAllocations => cost.Arrays,
            WorkerResourceMetric.AllocatedElements => cost.Elements,
            WorkerResourceMetric.AllocatedBytes => bytes!,
            WorkerResourceMetric.SourceActivationDepth or WorkerResourceMetric.SourceStackBytes => stack!,
            _ => throw new InvalidDataException("Resource metric is unsupported.")
        };
    }

    private static WorkerResourceLowerAsymptoticEvidence LowerEvidence(WorkerResourceAsymptoticEvidence upper,
        ResourceExpression? lower, string? domainReason, CancellationToken cancellation)
    {
        upper = ArgumentNullGuard.NotNull(upper, nameof(upper));
        cancellation.ThrowIfCancellationRequested();
        var reason = domainReason ?? (lower is null ? "ResourceLowerMetricUnsupported" :
            upper.UnknownReason is not null ? "ResourceLowerUpperGrowthUnavailable" : null);
        if (reason != null)
        { return new() { UnknownReason = reason }; }
        var growth = AsymptoticEvidence(lower!, cancellation);
        if (growth.UnknownReason != null)
        { return new() { UnknownReason = growth.UnknownReason }; }
        if (growth.IsZero == true && upper.IsZero != true)
        { return new() { UnknownReason = "ResourcePositiveLowerBoundUnproved" }; }
        if (growth.InputOrdinal is not null && (growth.InputOrdinal != upper.InputOrdinal || growth.InputKind != upper.InputKind || growth.InputName != upper.InputName))
        { return new() { UnknownReason = "ResourceLowerInputMismatch" }; }
        // The nested growth describes the lower formula, not another source claim.
        growth = growth with { Lower = null };
        return new()
        {
            InferredBound = lower!.ToDisplayString(),
            LowerBound = string.Concat("Omega", growth.UpperBound.AsSpan(1)),
            TightBound = growth.UpperBound == upper.UpperBound ? string.Concat("Theta", upper.UpperBound.AsSpan(1)) : null,
            TightUnknownReason = growth.UpperBound == upper.UpperBound ? null : "ResourceTightnessUnproved",
            Growth = growth
        };
    }

    private static WorkerResourceAsymptoticEvidence AsymptoticEvidence(ResourceExpression upper, CancellationToken cancellation)
    {
        upper = ArgumentNullGuard.NotNull(upper, nameof(upper));
        var growth = ResourceAsymptoticGrowth.Analyze(upper, cancellation);
        return new()
        {
            UpperBound = growth.Order is { } order ? "O(" + order + ")" : null,
            PolynomialDegree = growth.PolynomialDegree,
            LogarithmicDegree = growth.LogarithmicDegree,
            IsZero = growth.IsZero,
            InputOrdinal = growth.Input?.Ordinal,
            InputKind = growth.Input?.Kind.ToString(),
            InputName = growth.Input?.DisplayName,
            UnknownReason = growth.UnknownReason,
            Lower = new() { UnknownReason = "ResourceLowerMetricUnsupported" }
        };
    }
}
