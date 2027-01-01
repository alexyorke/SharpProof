using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class ArrayLoopElementTests
{
    private const string Types = "using SharpProof.Attributes;\n" + "public sealed class Box { public int Value; }\n";

    [TestCase(
        "public static int M(string[] a) { Contract.Ensures(Contract.Result<int>() == 0 || Contract.Result<int>() == 1); bool any = false; foreach (var s in a) { if (s == null) { any = true; } } return any ? 1 : 0; }"
    )]
    [TestCase(
        "public static int M(Box[] a) { Contract.Ensures(Contract.Result<int>() == 0 || Contract.Result<int>() == 1); bool any = false; foreach (Box b in a) { if (b != null) { any = true; } } return any ? 1 : 0; }"
    )]
    [TestCase(
        "public static int M(System.Collections.Generic.IList<int>[] a) { Contract.Ensures(Contract.Result<int>() == 0 || Contract.Result<int>() == 1); bool any = false; foreach (var l in a) { if (l == null) { any = true; } } return any ? 1 : 0; }"
    )]
    [TestCase("public static int M(string[] a) { Contract.Ensures(Contract.Result<int>() == 7); foreach (var s in a) { } return 7; }")]
    [TestCase(
        "public static int M(int[][][] batches) { Contract.Ensures(Contract.Result<int>() == 0 || Contract.Result<int>() == 1); foreach (var batch in batches) { if (batch != null) return 1; } return 0; }"
    )]
    [TestCase(
        "public static int M(int[][][] batches) { Contract.Ensures(Contract.Result<int>() >= 0); foreach (var batch in batches) { if (batch != null) return batch.Length; } return 0; }"
    )]
    public async Task AClaimThatHoldsForEveryElementIsProven(string member)
    {
        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase(
        "public static int M(string[] a) { Contract.Ensures(Contract.Result<int>() == 0); bool any = false; foreach (var s in a) { if (s == null) { any = true; } } return any ? 1 : 0; }"
    )]
    [TestCase(
        "public static int M(Box[] a) { Contract.Ensures(Contract.Result<int>() == 1); bool any = false; foreach (var b in a) { if (b != null) { any = true; } } return any ? 1 : 0; }"
    )]
    [TestCase(
        "public static int M(string[] a) { Contract.Ensures(Contract.Result<int>() == 0); string first = null; foreach (var s in a) { first = s; } return first == null ? 0 : 1; }"
    )]
    [TestCase(
        "public static int M(int[][][] batches) { Contract.Ensures(Contract.Result<int>() == 0); foreach (var batch in batches) { if (batch != null) return 1; } return 0; }"
    )]
    public async Task AClaimThatDependsOnAnElementIsNotDecided(string member)
    {
        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Unknown), result.Reason.ToString());
    }

    private static async Task<WorkerClaimResult> ResultAsync(string member)
    {
        ArgumentNullException.ThrowIfNull(member);
        using var project = await ShadowTestProject.CreateAsync(Types + "public sealed class C { " + member + " }\n");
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
