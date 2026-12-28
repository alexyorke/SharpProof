using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class EmptyArrayCollectionExpressionTests
{
    private const string Types = "using System.Collections.Generic;\nusing SharpProof.Attributes;\n";

    [TestCase("public static int M() { Contract.Ensures(Contract.Result<int>() == 0); int[] xs = []; return xs.Length; }")]
    [TestCase("public static int M() { Contract.Ensures(Contract.Result<int>() == 0); string[] xs = []; return xs.Length; }")]
    [TestCase("public static int M(int x) { Contract.Ensures(Contract.Result<int>() == x); int[] xs = []; return xs.Length + x; }")]
    [TestCase("public static bool M() { Contract.Ensures(Contract.Result<bool>()); int[] a = []; int[] b = []; return a == b; }")]
    [TestCase("public static bool M() { Contract.Ensures(Contract.Result<bool>()); int[] a = []; return a == System.Array.Empty<int>(); }")]
    [TestCase("public static bool M() { Contract.Ensures(Contract.Result<bool>()); IEnumerable<int> xs = []; return xs != null; }")]
    [TestCase("public static bool M() { Contract.Ensures(Contract.Result<bool>()); IReadOnlyList<string> xs = []; return xs != null; }")]
    [TestCase("public static bool M() { Contract.Ensures(Contract.Result<bool>()); IReadOnlyCollection<int> xs = []; return xs != null; }")]
    public async Task AClaimAboutAnEmptyCollectionIsProven(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase("public static int M() { Contract.Ensures(Contract.Result<int>() == 1); int[] xs = []; return xs.Length; }")]
    [TestCase("[DoesNotThrow] public static int M() { int[] xs = []; return xs[0]; }")]
    [TestCase(
        "public static bool M() { Contract.Ensures(Contract.Result<bool>()); int[] a = []; string[] b = []; return (object)a == b; }"
    )]
    public async Task AClaimTheEmptyArrayBreaksIsRefuted(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Refuted), result.Reason.ToString());
    }

    [TestCase(
        "public static int[] M(int x) { Contract.Ensures(Contract.Result<int[]>() == null); return Local(x); } static int[] Local(int x) { if (x > 0) { return []; } return null; }"
    )]
    [TestCase(
        "public static string[] M(int x) { Contract.Ensures(Contract.Result<string[]>() == null); return Local(x); } static string[] Local(int x) { if (x != 0) { return []; } return null; }"
    )]
    public async Task AClaimAboutACalleesEmptyArrayIsRefutedAndReplayed(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Refuted), result.Reason.ToString());
    }

    [TestCase(
        "public static IEnumerable<string> M(int x) { Contract.Ensures(Contract.Result<IEnumerable<string>>() == null); return Local(x); } static IEnumerable<string> Local(int x) { if (x > 0) { return []; } return null; }"
    )]
    [TestCase(
        "public static IReadOnlyList<int> M(int x) { Contract.Ensures(Contract.Result<IReadOnlyList<int>>() == null); return Local(x); } static IReadOnlyList<int> Local(int x) { if (x != 0) { return []; } return null; }"
    )]
    public async Task AClaimAboutACalleesEmptyInterfaceStaysUnknownAndTheRunCompletes(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Unknown), result.Reason.ToString());
    }

    [TestCase(
        "public static IEnumerable<string> M(int x) { Contract.Ensures(Contract.Result<IEnumerable<string>>() == null); if (x > 0) { return []; } return null; }"
    )]
    [TestCase("public static IReadOnlyList<int> M() { Contract.Ensures(Contract.Result<IReadOnlyList<int>>() == null); return []; }")]
    public async Task AClaimAboutAnEmptyInterfaceViewInTheVerifiedBodyIsRefutedAndReplayed(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Refuted), result.Reason.ToString());
    }

    [TestCase("public static bool M() { Contract.Ensures(Contract.Result<bool>()); ICollection<int> xs = []; return xs.Count == 0; }")]
    public async Task AClaimAboutAFreshListIsNotDecided(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Unknown), result.Reason.ToString());
    }

    private static async Task<WorkerClaimResult> ResultAsync(string member)
    {
        ArgumentNullException.ThrowIfNull(member);
        using var project = await ShadowTestProject.CreateAsync(Types + "public static class C { " + member + " }\n");
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete), string.Join("; ", response.Errors));
        var claim = response.Manifest.Claims.Single(static claim =>
            claim.CallableId.Contains("C.M", StringComparison.Ordinal)
            && claim.Kind is WorkerClaimKind.Postcondition or WorkerClaimKind.Effect
        );
        return response.ClaimResults.Single(result => result.ClaimId == claim.ClaimId);
    }
}
