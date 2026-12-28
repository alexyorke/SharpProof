using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

internal sealed partial class WorkerTests
{
    [TestCase("[ZeroAllocations]", false)]
    [TestCase("[ZeroAllocations]", true)]
    [TestCase("[AllowedCapabilities(SharpProofCapability.None)]", false)]
    [TestCase("[AllowedCapabilities(SharpProofCapability.None)]", true)]
    [TestCase("[EffectContract(SharpProofEffect.None, Complete = true)]", false)]
    [TestCase("[EffectContract(SharpProofEffect.None, Complete = true)]", true)]
    public async Task EntryInitializationCompletenessDistinguishesMutableAndReadonlyScalarState(string attribute, bool readonlyState)
    {
        System.ArgumentNullException.ThrowIfNull(attribute);

        var modifier = readonlyState ? "readonly " : "";
        var source = $$"""
            using SharpProof.Attributes;
            public static class Subject {
                public static {{modifier}}int State = 1;
                {{attribute}}
                public static int Target(int value) { return value; }
            }
            """;
        var artifact = CompilerTotalCallableArtifactTests.CreateArtifact(source);
        var target = artifact.Callables.Single(callable => callable.EffectClaims.Length != 0);

        Assert.That(target.Total, Is.Not.Null);
        Assert.That(target.Total!.EffectsCompleteAtEntry, Is.EqualTo(readonlyState));

        using var project = await TestProject.CreateAsync(source);
        var request = await project.CreateRequestAsync(cacheEnabled: false);
        using var worker = SharpProofWorker.Create(request.Budgets);

        var response = await worker.VerifyAsync(request, cancellationToken: TestContext.CurrentContext.CancellationToken);
        var result = response.ClaimResults.Single();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));
            Assert.That(response.Errors, Is.Empty);
            // Storing into a mutable static is classed with fresh values:
            // capability claims accept it, while allocation and complete
            // effect contracts count it.
            var proven = readonlyState || attribute.StartsWith("[AllowedCapabilities", StringComparison.Ordinal);
            Assert.That(
                result.Outcome,
                Is.EqualTo(proven ? WorkerClaimOutcome.Proven : WorkerClaimOutcome.Unknown),
                WorkerProtocolJson.SerializeResponse(response)
            );
            Assert.That(result.Reason, Is.EqualTo(proven ? WorkerClaimReason.None : WorkerClaimReason.UnsupportedBody));
            Assert.That(WorkerProtocolJson.Validate(response).IsValid, Is.True);
        }
    }
}
