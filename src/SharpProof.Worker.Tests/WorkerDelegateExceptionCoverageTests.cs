using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

internal sealed partial class WorkerTests
{
    [TestCase("AllowedExceptions(typeof(System.ArgumentException))", WorkerClaimOutcome.Proven)]
    [TestCase("AllowedExceptions(typeof(System.NullReferenceException))", WorkerClaimOutcome.Refuted)]
    [TestCase("ZeroAllocations", WorkerClaimOutcome.Unknown, WorkerClaimReason.CounterexampleNotReplayable)]
    [TestCase("EnforcePure", WorkerClaimOutcome.Proven)]
    public async Task ExplicitDelegateCopiesPreserveAllocationAndBindingEffects(
        string attribute,
        WorkerClaimOutcome expected,
        WorkerClaimReason reason = WorkerClaimReason.None
    )
    {
        using var project = await TestProject.CreateAsync(
            $$"""
            using SharpProof.Attributes;
            public static class Subject {
                [{{attribute}}]
                public static System.Action Target(System.Action input) => new System.Action(input);
            }
            """
        );
        var request = await project.CreateRequestAsync(cacheEnabled: false);
        using var worker = SharpProofWorker.Create(request.Budgets);
        var response = await worker.VerifyAsync(request, cancellationToken: TestContext.CurrentContext.CancellationToken);

        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));
        AssertClaimVerdict(response, expected, reason);
    }

    [TestCase("System.ArgumentException", WorkerClaimOutcome.Proven)]
    [TestCase("System.ArithmeticException", WorkerClaimOutcome.Refuted)]
    public async Task InstanceDelegateConstructionPreservesDeclaredExceptionBoundary(string allowedException, WorkerClaimOutcome expected)
    {
        ArgumentNullException.ThrowIfNull(allowedException);

        using var project = await TestProject.CreateAsync(
            $$"""
            using SharpProof.Attributes;
            public class Receiver { public void Sink() { } }
            public static class Subject {
                [AllowedExceptions(typeof({{allowedException}}))]
                public static System.Action Target(Receiver instance) {
                    return new System.Action(instance.Sink);
                }
            }
            """
        );
        var request = await project.CreateRequestAsync(cacheEnabled: false);
        using var worker = SharpProofWorker.Create(request.Budgets);

        var response = await worker.VerifyAsync(request, cancellationToken: TestContext.CurrentContext.CancellationToken);
        var claim = AssertClaimVerdict(response, expected, WorkerClaimReason.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));
            Assert.That(WorkerProtocolJson.Validate(response).IsValid, Is.True);
            if (expected == WorkerClaimOutcome.Refuted)
            {
                Assert.That(claim.EffectWitness?.Kind, Is.EqualTo("implicit-throw"));
                Assert.That(claim.EffectWitness?.Detail, Is.EqualTo("System.ArgumentException"));
                Assert.That(claim.EffectWitness?.Effects, Is.EqualTo(WorkerEffectSet.Throws));
            }
            else
            {
                Assert.That(claim.ProofCore, Is.Not.Empty);
                Assert.That(claim.EffectWitness, Is.Null);
            }
        }
    }
}
