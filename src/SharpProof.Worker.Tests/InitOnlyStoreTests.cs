using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

// An `init` accessor of an auto-property stores its backing field, as a `set` does, so what the object initializer
// stored is what the property holds.
[TestFixture]
public sealed class InitOnlyStoreTests
{
    private const string Types =
        "using SharpProof.Attributes;\n"
        + "public sealed class P { public int A { get; init; } public int B { get; init; } public P? Next { get; init; } }\n";

    [TestCase("public int M() { Contract.Ensures(Contract.Result<int>() == 5); var p = new P { A = 5 }; return p.A; }")]
    [TestCase("public int M() { Contract.Ensures(Contract.Result<int>() == 11); var p = new P { A = 5, B = 6 }; return p.A + p.B; }")]
    [TestCase("public int M() { Contract.Ensures(Contract.Result<int>() == 0); var p = new P { A = 5 }; return p.B; }")]
    [TestCase("public int M(int x) { Contract.Ensures(Contract.Result<int>() == x); var p = new P { A = x }; return p.A; }")]
    [TestCase(
        "public int M(int x) { Contract.Requires(x < 100 && x > -100); Contract.Ensures(Contract.Result<int>() == 1); var p = new P { A = x, B = x + 1 }; return p.B - p.A; }"
    )]
    [TestCase(
        "public int M(int x) { Contract.Requires(x < 100 && x > -100); Contract.Ensures(Contract.Result<int>() == 1); var p = new P { A = x }; var q = new P { A = x + 1 }; return q.A - p.A; }"
    )]
    [TestCase(
        "public int M(P n) { Contract.Requires(n != null); Contract.Ensures(Contract.Result<int>() == 1); var p = new P { Next = n }; return p.Next == n ? 1 : 0; }"
    )]
    [TestCase(
        "public int M() { Contract.Ensures(Contract.Result<int>() == 3); var p = new P { Next = new P { A = 3 } }; return p.Next!.A; }"
    )]
    public async Task AnInitOnlyStoreIsWhatTheObjectHolds(string member)
    {
        System.ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase("public int M(int x) { Contract.Ensures(Contract.Result<int>() == 0); var p = new P { A = x }; return p.A; }")]
    [TestCase(
        "public int M(int x) { Contract.Requires(x < 100 && x > -100); Contract.Ensures(Contract.Result<int>() == x + 1); var p = new P { A = x }; return p.A; }"
    )]
    [TestCase("public int M() { Contract.Ensures(Contract.Result<int>() == 5); var p = new P { A = 5 }; return p.B; }")]
    [TestCase("public int M(int x) { Contract.Ensures(Contract.Result<int>() == 1); var p = new P { A = x, B = 1 }; return p.A; }")]
    public async Task AnInitOnlyStoreIsNotMoreThanItIs(string member)
    {
        System.ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    private static async Task<WorkerClaimResult> ResultAsync(string member)
    {
        System.ArgumentNullException.ThrowIfNull(member);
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
