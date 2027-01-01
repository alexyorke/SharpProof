using System.Collections.Immutable;
using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
internal sealed class ResourceEvidenceNullBoundSoundnessTests
{
    private const string Digest = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string CallableId = "M:Subject.Target";
    private const string ClaimId = "claim:0";

    private static readonly WorkerSourceLocation s_location = new()
    {
        Path = "Subject.cs",
        Start = 0,
        Length = 1,
        Line = 1,
        Column = 1
    };

    private static readonly WorkerVersionSummary s_versions = new()
    {
        WorkerVersion = "test",
        ApiSpecVersion = "test",
        WorkerBinarySha256 = Digest,
        ApiSpecContentSha256 = Digest
    };

    private static readonly WorkerBudgets s_budgets = new()
    {
        QueryRlimit = 1000,
        MethodRlimit = 2000,
        MethodWallTimeMilliseconds = 0,
        ProjectWallTimeMilliseconds = 0,
        MaximumExpressionDepth = 64
    };

    [TestCase("resource-task-model:" + WorkerResourceModels.TaskJoinModel)]
    [TestCase("resource-input-model:" + WorkerResourceModels.Expected)]
    [TestCase("resource-input-record:" + Digest)]
    [TestCase("resource-accounting:" + WorkerResourceModels.Accounting)]
    [TestCase("resource-runtime-premise-record:" + Digest)]
    public void VacuousProvenResourceClaimWithoutBoundRejectsResourceProofCoreTokens(string forgedToken)
    {
        var response = CreateResourceResponse(
            assumptions: [new WorkerAssumptionEvidence { Id = "pre:0", Kind = WorkerAssumptionKind.Precondition, Used = true }],
            outcome: WorkerClaimOutcome.Proven,
            reason: WorkerClaimReason.None,
            certainty: WorkerEffectEvidenceCertainty.VacuousEntry,
            vacuity: WorkerVacuityKind.ContradictoryPreconditions,
            proofCore: ["requires:0", forgedToken],
            coverage: WorkerCallableCoverage.Complete,
            coverageReason: WorkerCallableCoverageReason.None);

        var validation = WorkerProtocolJson.Validate(response);

        Assert.That(validation.IsValid, Is.False);
        Assert.That(validation.Errors.Select(static error => error.Code), Does.Contain("response.resource_evidence"));
    }

    [TestCase(WorkerClaimOutcome.Unknown, "resource-metadata-net8.0.32:0123", WorkerAssumptionKind.TrustedBoundary)]
    [TestCase(WorkerClaimOutcome.Unknown, "resource-runtime-deployment-v1:" + Digest, WorkerAssumptionKind.UserAssume)]
    [TestCase(WorkerClaimOutcome.Unknown, "resource-runtime-quantity-v1:" + Digest, WorkerAssumptionKind.UserAssume)]
    [TestCase(WorkerClaimOutcome.Proven, "resource-metadata-net8.0.32:0123", WorkerAssumptionKind.TrustedBoundary)]
    [TestCase(WorkerClaimOutcome.Proven, "resource-runtime-deployment-v1:" + Digest, WorkerAssumptionKind.UserAssume)]
    [TestCase(WorkerClaimOutcome.Proven, "resource-runtime-quantity-v1:" + Digest, WorkerAssumptionKind.UserAssume)]
    [TestCase(WorkerClaimOutcome.Proven, "resource-metadata-net8.0.32:0123", WorkerAssumptionKind.UserAssume)]
    [TestCase(WorkerClaimOutcome.Unknown, "resource-runtime-deployment-v1:" + Digest, WorkerAssumptionKind.TrustedBoundary)]
    public void ResourceClaimWithoutBoundRejectsUsedResourceAssumptions(
        WorkerClaimOutcome outcome,
        string assumptionId,
        WorkerAssumptionKind assumptionKind)
    {
        var vacuous = outcome == WorkerClaimOutcome.Proven;
        var response = CreateResourceResponse(
            assumptions: [new WorkerAssumptionEvidence { Id = assumptionId, Kind = assumptionKind, Used = true }],
            outcome: outcome,
            reason: vacuous ? WorkerClaimReason.None : WorkerClaimReason.SolverIncomplete,
            certainty: vacuous ? WorkerEffectEvidenceCertainty.VacuousEntry : WorkerEffectEvidenceCertainty.Unavailable,
            vacuity: vacuous ? WorkerVacuityKind.ContradictoryPreconditions : WorkerVacuityKind.None,
            proofCore: vacuous ? ["requires:0"] : [],
            coverage: vacuous ? WorkerCallableCoverage.Complete : WorkerCallableCoverage.Incomplete,
            coverageReason: vacuous ? WorkerCallableCoverageReason.None : WorkerCallableCoverageReason.SemanticUnknown);

        var validation = WorkerProtocolJson.Validate(response);

        Assert.That(validation.IsValid, Is.False);
        Assert.That(validation.Errors.Select(static error => error.Code), Does.Contain("response.resource_evidence"));
    }

    [Test]
    public void ValidVacuousProvenAndUnknownResourceClaimsWithoutBoundRemainAccepted()
    {
        var unusedResourceAssumptions = ImmutableArray.Create(
            new WorkerAssumptionEvidence { Id = "pre:0", Kind = WorkerAssumptionKind.Precondition, Used = false },
            new WorkerAssumptionEvidence { Id = "resource-metadata-net8.0.32:0123", Kind = WorkerAssumptionKind.TrustedBoundary, Used = false },
            new WorkerAssumptionEvidence { Id = "resource-runtime-deployment-v1:" + Digest, Kind = WorkerAssumptionKind.UserAssume, Used = false });

        var vacuous = CreateResourceResponse(
            assumptions: [unusedResourceAssumptions[0] with { Used = true }, unusedResourceAssumptions[1], unusedResourceAssumptions[2]],
            outcome: WorkerClaimOutcome.Proven,
            reason: WorkerClaimReason.None,
            certainty: WorkerEffectEvidenceCertainty.VacuousEntry,
            vacuity: WorkerVacuityKind.ContradictoryPreconditions,
            proofCore: ["requires:0"],
            coverage: WorkerCallableCoverage.Complete,
            coverageReason: WorkerCallableCoverageReason.None);
        var unknown = CreateResourceResponse(
            assumptions: unusedResourceAssumptions,
            outcome: WorkerClaimOutcome.Unknown,
            reason: WorkerClaimReason.SolverIncomplete,
            certainty: WorkerEffectEvidenceCertainty.Unavailable,
            vacuity: WorkerVacuityKind.None,
            proofCore: [],
            coverage: WorkerCallableCoverage.Incomplete,
            coverageReason: WorkerCallableCoverageReason.SemanticUnknown);

        Assert.That(WorkerProtocolJson.Validate(vacuous).IsValid, Is.True);
        Assert.That(WorkerProtocolJson.Validate(unknown).IsValid, Is.True);
    }

    private static WorkerVerifyResponse CreateResourceResponse(
        ImmutableArray<WorkerAssumptionEvidence> assumptions,
        WorkerClaimOutcome outcome,
        WorkerClaimReason reason,
        WorkerEffectEvidenceCertainty certainty,
        WorkerVacuityKind vacuity,
        ImmutableArray<string> proofCore,
        WorkerCallableCoverage coverage,
        WorkerCallableCoverageReason coverageReason)
    {
        var declaredAssumptions = assumptions
            .Select(static item => item with { Used = false })
            .ToImmutableArray();
        var manifest = new WorkerClaimManifest
        {
            Callables =
            [
                new WorkerCallableManifestEntry
                {
                    CallableId = CallableId,
                    Location = s_location,
                    SelectedFeatures = [WorkerSelectedFeature.Effects],
                    SelectionReasons = [WorkerSelectionReason.ExplicitAnnotation],
                    ClaimIds = [ClaimId],
                    Assumptions = declaredAssumptions
                }
            ],
            Claims =
            [
                new WorkerClaimManifestEntry
                {
                    ClaimId = ClaimId,
                    CallableId = CallableId,
                    Ordinal = 0,
                    Kind = WorkerClaimKind.Effect,
                    Evidence = WorkerClaimEvidence.Attribute,
                    EffectContractKind = WorkerEffectContractKind.ResourceUpperBound,
                    Location = s_location,
                    ResourceUpperBound = new WorkerResourceConstraint
                    {
                        Metric = WorkerResourceMetric.LoopBodyEntries,
                        CostModel = WorkerResourceModels.CostModel,
                        ExpressionModel = WorkerResourceModels.Expression,
                        UpperBound = [1]
                    }
                }
            ]
        };
        WorkerProtocolJson.SealManifest(manifest);
        return WorkerResultAssembler.Create(
            Digest,
            manifest,
            WorkerRunStatus.Complete,
            WorkerRunFailureReason.None,
            [
                new WorkerCallableResult
                {
                    CallableId = CallableId,
                    Coverage = coverage,
                    Reason = coverageReason,
                    Assumptions = declaredAssumptions
                }
            ],
            [
                new WorkerClaimResult
                {
                    ClaimId = ClaimId,
                    Outcome = outcome,
                    Reason = reason,
                    EffectCertainty = certainty,
                    Vacuity = vacuity,
                    ProofCore = proofCore,
                    Assumptions = assumptions,
                    ResourceBound = null
                }
            ],
            s_budgets,
            WorkerCacheStatus.Disabled,
            0,
            versions: s_versions);
    }
}
