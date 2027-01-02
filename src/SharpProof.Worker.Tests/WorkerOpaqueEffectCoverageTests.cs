using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

internal sealed partial class WorkerTests
{
    [TestCase("ReadsAmbientState", "None")]
    [TestCase("WritesAmbientState", "None")]
    [TestCase("Allocates", "None")]
    [TestCase("Synchronizes", "Synchronization")]
    [TestCase("UsesNondeterminism", "Randomness")]
    [TestCase("UsesNativeCode", "NativeInterop")]
    [TestCase("UsesReflection", "Reflection")]
    public async Task CompleteEffectContractAllowsReviewedOpaqueCall(string effect, string capability)
    {
        ArgumentNullException.ThrowIfNull(capability);
        ArgumentNullException.ThrowIfNull(effect);

        var deterministic = effect == "UsesNondeterminism" ? "false" : "true";
        using var project = await TestProject.CreateAsync(
            $$"""
            using SharpProof.Attributes;
            public class Subject {
                [EffectContract(
                    SharpProofEffect.ReadsReceiverState | SharpProofEffect.ReadsArgumentState |
                    SharpProofEffect.ReadsCapturedState | SharpProofEffect.ReadsStaticState |
                    SharpProofEffect.ReadsAmbientState | SharpProofEffect.WritesReceiverState |
                    SharpProofEffect.WritesArgumentState | SharpProofEffect.WritesCapturedState |
                    SharpProofEffect.WritesStaticState | SharpProofEffect.WritesAmbientState |
                    SharpProofEffect.Allocates | SharpProofEffect.Synchronizes |
                    SharpProofEffect.UsesNondeterminism | SharpProofEffect.UsesNativeCode |
                    SharpProofEffect.UsesReflection,
                    Capabilities = SharpProofCapability.{{capability}}, Complete = true)]
                public void Caller(object argument) { ReviewedBoundary.Invoke(); }
            }
            """
        );
        project.AddImplementationReference(
            $$"""
            using SharpProof.Attributes;
            public static class ReviewedBoundary {
                [SharpProofTrusted("Reviewed external boundary for this test.")]
                [EffectContract(SharpProofEffect.{{effect}},
                    Capabilities = SharpProofCapability.{{capability}},
                    IsDeterministic = {{deterministic}}, PreconditionFree = true, Complete = true)]
                public static extern void Invoke();
            }
            """
        );
        var request = await project.CreateRequestAsync(cacheEnabled: false);
        using var worker = SharpProofWorker.Create(request.Budgets);

        var response = await worker.VerifyAsync(request, cancellationToken: TestContext.CurrentContext.CancellationToken);
        var result = response.ClaimResults.Single(claim => GetCallableId(response, claim).Contains(".Caller(", StringComparison.Ordinal));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));
            Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), WorkerProtocolJson.SerializeResponse(response));
            Assert.That(result.Reason, Is.EqualTo(WorkerClaimReason.None));
            Assert.That(WorkerProtocolJson.Validate(response).IsValid, Is.True);
        }
    }

    [Test]
    public void EffectAndCapabilityProjectionBitLayoutsMatchAcrossProtocolAndSemantics()
    {
        var workerEffects = Enum.GetNames<WorkerEffectSet>()
            .Where(static name => name != nameof(WorkerEffectSet.AllKnown))
            .ToArray();
        var semanticEffects = Enum.GetNames<SharpProof.Compiler.Semantics.EffectContractKind>();
        var workerCaps = Enum.GetNames<WorkerEffectCapabilitySet>()
            .Where(static name => name != nameof(WorkerEffectCapabilitySet.AllKnown))
            .ToArray();
        var semanticCaps = Enum.GetNames<SharpProof.Compiler.Semantics.EffectContractCapabilityKind>();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(workerEffects, Is.EquivalentTo(semanticEffects));
            foreach (var name in workerEffects)
            {
                Assert.That(
                    (long)Enum.Parse<WorkerEffectSet>(name),
                    Is.EqualTo((long)Enum.Parse<SharpProof.Compiler.Semantics.EffectContractKind>(name)),
                    $"Effect bit mismatch for {name}"
                );
            }
            Assert.That(
                (long)WorkerEffectSet.AllKnown,
                Is.EqualTo(SharpProof.Ir.IrOpaqueCallSite.AllEffectsMask)
            );
            Assert.That(
                (long)(
                    WorkerEffectSet.ReadsReceiverState
                    | WorkerEffectSet.ReadsArgumentState
                    | WorkerEffectSet.ReadsCapturedState
                    | WorkerEffectSet.ReadsStaticState
                    | WorkerEffectSet.ReadsAmbientState
                ),
                Is.EqualTo(SharpProof.Ir.IrOpaqueCallSite.AnyStateReadsMask)
            );
            Assert.That(
                (long)(
                    WorkerEffectSet.WritesReceiverState
                    | WorkerEffectSet.WritesArgumentState
                    | WorkerEffectSet.WritesCapturedState
                    | WorkerEffectSet.WritesStaticState
                    | WorkerEffectSet.WritesAmbientState
                ),
                Is.EqualTo(SharpProof.Ir.IrOpaqueCallSite.AnyStateWritesMask)
            );

            Assert.That(workerCaps, Is.EquivalentTo(semanticCaps));
            foreach (var name in workerCaps)
            {
                Assert.That(
                    (int)Enum.Parse<WorkerEffectCapabilitySet>(name),
                    Is.EqualTo((int)Enum.Parse<SharpProof.Compiler.Semantics.EffectContractCapabilityKind>(name)),
                    $"Capability bit mismatch for {name}"
                );
            }
            Assert.That(
                (int)WorkerEffectCapabilitySet.AllKnown,
                Is.EqualTo(SharpProof.Ir.IrOpaqueCallSite.ProjectCapabilityBits(SharpProof.Ir.IrOpaqueCallEffects.All))
            );
        }
    }

    [TestCase("ReadsAmbientState", true)]
    [TestCase("None", false)]
    public async Task ReadsAmbientOpaqueCallIsEnforcedByWorkerEffectContract(string callerEffect, bool expectProven)
    {
        ArgumentNullException.ThrowIfNull(callerEffect);

        using var project = await TestProject.CreateAsync(
            $$"""
            using SharpProof.Attributes;
            public class Subject {
                [EffectContract(SharpProofEffect.{{callerEffect}}, Complete = true)]
                public void Caller() { AmbientBoundary.Read(); }
            }
            """
        );
        project.AddImplementationReference(
            """
            using SharpProof.Attributes;
            public static class AmbientBoundary {
                [SharpProofTrusted("Reviewed ambient-read boundary for this test.")]
                [EffectContract(SharpProofEffect.ReadsAmbientState,
                    IsDeterministic = true, PreconditionFree = true, Complete = true)]
                public static extern void Read();
            }
            """
        );
        var request = await project.CreateRequestAsync(cacheEnabled: false);
        using var worker = SharpProofWorker.Create(request.Budgets);

        var response = await worker.VerifyAsync(request, cancellationToken: TestContext.CurrentContext.CancellationToken);
        var result = response.ClaimResults.Single(claim => GetCallableId(response, claim).Contains(".Caller(", StringComparison.Ordinal));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));
            if (expectProven)
            {
                Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), WorkerProtocolJson.SerializeResponse(response));
                Assert.That(result.Reason, Is.EqualTo(WorkerClaimReason.None));
            }
            else
            {
                Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), WorkerProtocolJson.SerializeResponse(response));
            }
            Assert.That(WorkerProtocolJson.Validate(response).IsValid, Is.True);
        }
    }
}
