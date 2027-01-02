using System.Collections.Immutable;
using NUnit.Framework;
using SharpProof.CompilerArtifact;
using SharpProof.Ir;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

internal sealed partial class WorkerTests
{
    [Test]
    public async Task UnspecifiedCallMayCapabilitiesRemainUnknownWhenOnlySynchronizationIsAllowed()
    {
        const string source = """
            using System.Linq;
            using SharpProof.Attributes;
            public static class Subject {
                [AllowedCapabilities(SharpProofCapability.Synchronization)]
                public static void Target() { Enumerable.Empty<int>(); }
            }
            """;
        var artifact = CompilerTotalCallableArtifactTests.CreateArtifact(source);
        CompilerManifestArtifactJson.DeserializePrepared(
            CompilerManifestArtifactJson.SerializeProducerValidated(
                artifact,
                cancellationToken: TestContext.CurrentContext.CancellationToken
            ),
            out var preparations,
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );
        var preparation = preparations.Single();

        Assert.That(preparation.IsSuccess, Is.True, preparation.FailureReason.ToString());
        Assert.That(preparation.Total, Is.Not.Null);

        var total = preparation.Total!;
        var claim = preparation.EffectClaims.Single();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(claim.ContractKind, Is.EqualTo(WorkerEffectContractKind.AllowedCapabilities));
            Assert.That(claim.Constraint.AllowedCapabilities, Is.EqualTo(WorkerEffectCapabilitySet.Synchronization));
            Assert.That(total.ValidEffectClaimIds, Does.Contain(claim.ClaimId));
            Assert.That(total.IsBodyAbstraction, Is.False);
            Assert.That(total.EffectsCompleteAtEntry, Is.True);
        }

        var instructions = total.Program.Blocks.SelectMany(block => block.Instructions).ToImmutableArray();
        var call = instructions.OfType<IrCallInstruction>().Single();

        Assert.That(IrOpaqueCallSite.Effects(total.Program.Factory, call.Operation), Is.EqualTo(IrOpaqueCallEffects.All));
        Assert.That(
            instructions.OfType<IrHavocInstruction>().Any(instruction => instruction.Origin == IrHavocOrigin.Approximation),
            Is.True
        );

        var native = await NativeEffectSiteVerifier.VerifyCapabilitiesAsync(
            preparation,
            new WorkerBudgets(),
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );

        using (Assert.EnterMultipleScope())
        {
            Assert.That(native.Outcome, Is.Null);
            Assert.That(native.Reason, Is.EqualTo(WorkerClaimReason.CounterexampleNotReplayable));
            Assert.That(native.LockWitness, Is.Null);
            Assert.That(native.Core, Is.Empty);
        }

        using var project = await TestProject.CreateAsync(source);
        var request = await project.CreateRequestAsync(cacheEnabled: false);
        using var worker = SharpProofWorker.Create(request.Budgets);
        var response = await worker.VerifyAsync(request, cancellationToken: TestContext.CurrentContext.CancellationToken);
        var result = AssertClaimVerdict(response, WorkerClaimOutcome.Unknown, WorkerClaimReason.CounterexampleNotReplayable, WorkerVacuityKind.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));
            Assert.That(response.Errors, Is.Empty);
            Assert.That(result.EffectCertainty, Is.EqualTo(WorkerEffectEvidenceCertainty.Unavailable));
            Assert.That(result.ProofCore, Is.Empty);
            Assert.That(result.EffectWitness, Is.Null);
            Assert.That(WorkerProtocolJson.Validate(response).IsValid, Is.True);
        }
    }

    [TestCase(10, true)]
    [TestCase(6, false)]
    [TestCase(0, false)]
    public async Task SynchronizationAllowedLoopUsesInvariantProofWithoutTrustingBoundedSearch(int threshold, bool expectProven)
    {
        var source = $$"""
            using System.Linq;
            using SharpProof.Attributes;
            public static class Subject {
                [AllowedCapabilities(SharpProofCapability.Synchronization)]
                public static void Target(int n, object gate) {
                    Contract.Requires(n >= 0 && n <= 10);
                    Contract.Requires(gate != null);
                    for (int i = 0; i < n; i++) {
                        lock (gate) { }
                        if (i >= {{threshold}}) {
                            Enumerable.Empty<int>();
                        }
                    }
                }
            }
            """;
        using var project = await TestProject.CreateAsync(source);
        var request = await project.CreateRequestAsync(cacheEnabled: false);
        using var worker = SharpProofWorker.Create(request.Budgets);
        var response = await worker.VerifyAsync(request, cancellationToken: TestContext.CurrentContext.CancellationToken);
        var result = response.ClaimResults.Single();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));
            Assert.That(response.Errors, Is.Empty);
            Assert.That(
                result.Outcome,
                expectProven ? Is.EqualTo(WorkerClaimOutcome.Proven) : Is.Not.EqualTo(WorkerClaimOutcome.Proven),
                WorkerProtocolJson.SerializeResponse(response)
            );
            if (expectProven)
            {
                Assert.That(result.Reason, Is.EqualTo(WorkerClaimReason.None));
            }
            Assert.That(WorkerProtocolJson.Validate(response).IsValid, Is.True);
        }
    }
}
