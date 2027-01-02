using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
[Parallelizable(ParallelScope.Children)]
public sealed class DecimalArithmeticContractTests
{
    private const string Types = "#nullable enable\nusing System;\nusing SharpProof.Attributes;\n";

    [TestCase("[DoesNotThrow] public static decimal M(decimal a) { return a % 0.5m; }")]
    [TestCase("[DoesNotThrow] public static decimal M(decimal a) { a %= 0.5m; return a; }")]
    [TestCase("[AllowedExceptions(typeof(DivideByZeroException))] public static decimal M(decimal a, decimal b) { return a % b; }")]
    [TestCase("[AllowedExceptions(typeof(DivideByZeroException))] public static decimal? M(decimal? a, decimal? b) { return a % b; }")]
    public async Task DecimalRemainderFaultClaimsAreProven(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await OutcomeAsync(member);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase("[DoesNotThrow] public static decimal M(decimal a, decimal b) { return a % b; }")]
    [TestCase("[AllowedExceptions(typeof(DivideByZeroException))] public static decimal M(decimal a, decimal b) { return a / b; }")]
    [TestCase("[DoesNotThrow] public static decimal M(decimal a, decimal b) { return a / 0.5m; }")]
    [TestCase("[DoesNotThrow] public static decimal M(decimal a) { return a + 1m; }")]
    [TestCase("[DoesNotThrow] public static decimal M(decimal a, decimal b) { return a * b; }")]
    public async Task ClaimsBeyondDecimalRemainderFaultsAreNotProven(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await OutcomeAsync(member);

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
        Assert.That(result.Reason, Is.Not.EqualTo(WorkerClaimReason.UnsupportedBody));
    }

    private static async Task<WorkerClaimResult> OutcomeAsync(string member)
    {
        ArgumentNullException.ThrowIfNull(member);
        using var project = await ShadowTestProject.CreateAsync(Types + "public static class C { " + member + " }\n");
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));
        var claim = response.Manifest.Claims.Single(static claim =>
            claim.CallableId.Contains("C.M", StringComparison.Ordinal)
            && claim.Kind is WorkerClaimKind.Postcondition or WorkerClaimKind.Effect);
        return response.ClaimResults.Single(result => result.ClaimId == claim.ClaimId);
    }
}
