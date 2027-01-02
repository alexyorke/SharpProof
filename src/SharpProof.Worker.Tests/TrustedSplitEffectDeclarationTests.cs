using System.Collections.Immutable;
using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
[Parallelizable(ParallelScope.Children)]
public sealed class TrustedSplitEffectDeclarationTests
{
    private const string Source = """
        using System;
        using System.IO;
        using SharpProof.Attributes;
        public static class Subject {
            [SharpProofTrusted("Split declaration test.")]
            [AllowedCapabilities(SharpProofCapability.IO)]
            [AllowedExceptions(typeof(IOException))]
            [EffectContract(SharpProofEffect.Throws, Capabilities = SharpProofCapability.IO | SharpProofCapability.Synchronization, ThrownExceptions = new[] { typeof(IOException), typeof(InvalidOperationException) }, Complete = true)]
            public static extern int Work(int x);
        }
        [ContractFor(typeof(Subject))]
        public static class Contracts {
            [AllowedCapabilities(SharpProofCapability.Synchronization)]
            [AllowedExceptions(typeof(InvalidOperationException))]
            public static int Work(int x) => x;
        }
        """;

    [Test]
    public async Task TrustedExternSplitDeclarationsProve()
    {
        var outcomes = await OutcomesAsync(Source);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(outcomes[WorkerEffectContractKind.AllowedCapabilities], Has.Length.EqualTo(2));
            Assert.That(outcomes[WorkerEffectContractKind.AllowedCapabilities], Is.All.EqualTo(WorkerClaimOutcome.Proven));
            Assert.That(outcomes[WorkerEffectContractKind.AllowedExceptions], Has.Length.EqualTo(1));
            Assert.That(outcomes[WorkerEffectContractKind.AllowedExceptions], Is.All.EqualTo(WorkerClaimOutcome.Proven));
        }
    }

    [Test]
    public async Task InvalidCompanionCapabilitiesStayUnproven()
    {
        var source = Source.Replace(
            "[AllowedCapabilities(SharpProofCapability.Synchronization)]",
            "[AllowedCapabilities((SharpProofCapability)(1 << 30))]",
            StringComparison.Ordinal);
        var outcomes = await OutcomesAsync(source);

        Assert.That(outcomes[WorkerEffectContractKind.AllowedCapabilities], Is.All.Not.EqualTo(WorkerClaimOutcome.Proven));
    }

    private static async Task<ImmutableDictionary<WorkerEffectContractKind, ImmutableArray<WorkerClaimOutcome>>> OutcomesAsync(string source)
    {
        using var project = await ShadowTestProject.CreateAsync(source);
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));
        return response.Manifest.Claims
            .Where(static claim => claim.CallableId.Contains("Subject.Work", StringComparison.Ordinal)
                && claim.Kind == WorkerClaimKind.Effect
                && claim.EffectContractKind is WorkerEffectContractKind.AllowedCapabilities or WorkerEffectContractKind.AllowedExceptions)
            .GroupBy(static claim => claim.EffectContractKind)
            .ToImmutableDictionary(
                static group => group.Key,
                group => group.Select(claim => response.ClaimResults.Single(r => r.ClaimId == claim.ClaimId).Outcome).ToImmutableArray());
    }
}
