using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

// An indexer assigned a value that branches holds its receiver and arguments
// before the branches run, and its setter runs after them.
[TestFixture]
public sealed class CapturedIndexerStoreTests
{
    private const string Types = "using SharpProof.Attributes;\n" +
        "using System.Collections.Generic;\n";

    // A source setter runs with the index and the value the branches produced.
    [TestCase("int at; public int this[int i] { get => at; set => at = value * 10 + i; } public int M(bool a) { Contract.Ensures(Contract.Result<int>() == (a ? 13 : 23)); int i = 3; this[i] = a ? 1 : 2; return at; }")]
    // The index is read before the right-hand side changes it.
    [TestCase("public int M(Dictionary<int, int> d, bool a) { Contract.Ensures(Contract.Result<int>() == (a ? 2 : 1)); int i = 0; d[i++] = a && i++ == 1 ? 1 : 2; return i; }")]
    public async Task AnIndexerStoreWithABranchingValueIsStoredAfterTheBranches(string member)
    {
        System.ArgumentNullException.ThrowIfNull(member);
        var result = await ResultAsync(member);
        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    // The unknown setter can write any field.
    [TestCase("public int F; public int M(Dictionary<int, int> d, bool a) { Contract.Ensures(Contract.Result<int>() == 1); F = 1; d[0] = a ? 1 : 2; return F; }")]
    // The value stored is the one the branches produced, not another.
    [TestCase("int at; public int this[int i] { get => at; set => at = value; } public int M(bool a) { Contract.Ensures(Contract.Result<int>() == 1); this[0] = a ? 1 : 2; return at; }")]
    [TestCase("[DoesNotThrow] public void M(Dictionary<int, int> d, bool a) { d[0] = a ? 1 : 2; }")]
    [TestCase("[EnforcePure] public void M(Dictionary<int, int> d, bool a) { d[0] = a ? 1 : 2; }")]
    public async Task AnIndexerStoreWithABranchingValueIsNotMoreThanItIs(string member)
    {
        System.ArgumentNullException.ThrowIfNull(member);
        var result = await ResultAsync(member);
        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    private static async Task<WorkerClaimResult> ResultAsync(string member)
    {
        System.ArgumentNullException.ThrowIfNull(member);
        using var project = new ShadowTestProject(Types + "public sealed class C { " + member + " }\n");
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete), string.Join("; ", response.Errors));
        var claim = response.Manifest.Claims.Single(static claim => claim.CallableId.Contains("C.M", StringComparison.Ordinal) &&
            claim.Kind is WorkerClaimKind.Postcondition or WorkerClaimKind.Effect);
        return response.ClaimResults.Single(result => result.ClaimId == claim.ClaimId);
    }
}
