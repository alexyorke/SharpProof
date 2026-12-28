using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

// `[]` whose target is an array, or IEnumerable<T>, IReadOnlyCollection<T> or IReadOnlyList<T>, is the cached empty
// array the compiler returns, as `Array.Empty<T>()`.
[TestFixture]
public sealed class EmptyArrayCollectionExpressionTests
{
    private const string Types = "using System.Collections.Generic;\nusing SharpProof.Attributes;\n";

    [TestCase("public static int M() { Contract.Ensures(Contract.Result<int>() == 0); int[] xs = []; return xs.Length; }")]
    [TestCase("public static int M() { Contract.Ensures(Contract.Result<int>() == 0); string[] xs = []; return xs.Length; }")]
    [TestCase("public static int M(int x) { Contract.Ensures(Contract.Result<int>() == x); int[] xs = []; return xs.Length + x; }")]
    // One cached array per element type, whatever wrote it.
    [TestCase("public static bool M() { Contract.Ensures(Contract.Result<bool>()); int[] a = []; int[] b = []; return a == b; }")]
    [TestCase("public static bool M() { Contract.Ensures(Contract.Result<bool>()); int[] a = []; return a == System.Array.Empty<int>(); }")]
    [TestCase("public static bool M() { Contract.Ensures(Contract.Result<bool>()); IEnumerable<int> xs = []; return xs != null; }")]
    [TestCase("public static bool M() { Contract.Ensures(Contract.Result<bool>()); IReadOnlyList<string> xs = []; return xs != null; }")]
    [TestCase("public static bool M() { Contract.Ensures(Contract.Result<bool>()); IReadOnlyCollection<int> xs = []; return xs != null; }")]
    public async Task AClaimAboutAnEmptyCollectionIsProven(string member)
    {
        System.ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    // Nothing can be read from it, and it has no element to be found.
    [TestCase("public static int M() { Contract.Ensures(Contract.Result<int>() == 1); int[] xs = []; return xs.Length; }")]
    [TestCase("[DoesNotThrow] public static int M() { int[] xs = []; return xs[0]; }")]
    [TestCase(
        "public static bool M() { Contract.Ensures(Contract.Result<bool>()); int[] a = []; string[] b = []; return (object)a == b; }"
    )]
    public async Task AClaimTheEmptyArrayBreaksIsRefuted(string member)
    {
        System.ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Refuted), result.Reason.ToString());
    }

    // A callee that returns the empty array as an array under a branch is expanded, and the counterexample the claim has is replayed.
    [TestCase(
        "public static int[] M(int x) { Contract.Ensures(Contract.Result<int[]>() == null); return Local(x); } static int[] Local(int x) { if (x > 0) { return []; } return null; }"
    )]
    [TestCase(
        "public static string[] M(int x) { Contract.Ensures(Contract.Result<string[]>() == null); return Local(x); } static string[] Local(int x) { if (x != 0) { return []; } return null; }"
    )]
    public async Task AClaimAboutACalleesEmptyArrayIsRefutedAndReplayed(string member)
    {
        System.ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Refuted), result.Reason.ToString());
    }

    // A callee that returns it as an interface stays an unknown call: its model of an array held as an interface gives the worker
    // a counterexample it cannot replay, and the run would fail instead of the claim staying unknown.
    [TestCase(
        "public static IEnumerable<string> M(int x) { Contract.Ensures(Contract.Result<IEnumerable<string>>() == null); return Local(x); } static IEnumerable<string> Local(int x) { if (x > 0) { return []; } return null; }"
    )]
    [TestCase(
        "public static IReadOnlyList<int> M(int x) { Contract.Ensures(Contract.Result<IReadOnlyList<int>>() == null); return Local(x); } static IReadOnlyList<int> Local(int x) { if (x != 0) { return []; } return null; }"
    )]
    public async Task AClaimAboutACalleesEmptyInterfaceStaysUnknownAndTheRunCompletes(string member)
    {
        System.ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Unknown), result.Reason.ToString());
    }

    // In the body being verified the interface view is modeled, and the claim is refuted and replayed.
    [TestCase(
        "public static IEnumerable<string> M(int x) { Contract.Ensures(Contract.Result<IEnumerable<string>>() == null); if (x > 0) { return []; } return null; }"
    )]
    [TestCase("public static IReadOnlyList<int> M() { Contract.Ensures(Contract.Result<IReadOnlyList<int>>() == null); return []; }")]
    public async Task AClaimAboutAnEmptyInterfaceViewInTheVerifiedBodyIsRefutedAndReplayed(string member)
    {
        System.ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Refuted), result.Reason.ToString());
    }

    // An ICollection<T> holds a fresh list that the model does not know, so a claim about it is not decided.
    [TestCase("public static bool M() { Contract.Ensures(Contract.Result<bool>()); ICollection<int> xs = []; return xs.Count == 0; }")]
    public async Task AClaimAboutAFreshListIsNotDecided(string member)
    {
        System.ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Unknown), result.Reason.ToString());
    }

    private static async Task<WorkerClaimResult> ResultAsync(string member)
    {
        System.ArgumentNullException.ThrowIfNull(member);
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
