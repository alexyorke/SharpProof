using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class EventAccessorBodyTests
{
    [TestCase("[DoesNotThrow] add { } remove => throw new System.Exception();", true)]
    [TestCase("add { throw new System.Exception(); } [DoesNotThrow] remove { }", true)]
    [TestCase("[DoesNotThrow] add { throw new System.Exception(); } remove { }", false)]
    [TestCase("add { } [DoesNotThrow] remove => throw new System.Exception();", false)]
    public async Task AccessorClaimsUseTheSelectedBody(string accessors, bool safe)
    {
        var source = $$"""
            using SharpProof.Attributes;
            public sealed class Events
            {
                public event System.Action Changed { {{accessors}} }
            }
            """;
        using var project = await ShadowTestProject.CreateAsync(source);
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));
        var result = response.ClaimResults.Single();
        Assert.That(result.Reason, Is.Not.EqualTo(WorkerClaimReason.UnsupportedCallable));
        Assert.That(result.Outcome == WorkerClaimOutcome.Proven, Is.EqualTo(safe), result.Reason.ToString());
    }
}
