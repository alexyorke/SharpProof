using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
[Parallelizable(ParallelScope.Children)]
public sealed class AsyncEnsuresContractTests
{
    private const string Types = """
        using System.Threading.Tasks;
        using SharpProof.Attributes;
        public sealed class Box { public int F; }
        """;

    [Test]
    public async Task ParamOnlyEnsuresOnAsyncIsProven()
    {
        var result = await OutcomeAsync(
            "public static async Task<int> M(int x) { Contract.Requires(x > 0); Contract.Ensures(x > 0); await Task.Yield(); return x; }"
        );

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [Test]
    public async Task ParamOnlyEnsuresViolatedAfterAwaitIsNotProven()
    {
        var result = await OutcomeAsync(
            "public static async Task<int> M(int x) { Contract.Requires(x > 0); Contract.Ensures(x > 0); await Task.Yield(); x = 0; return x; }"
        );

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [Test]
    public async Task HeapFieldEnsuresViolatedAfterAwaitIsNotProven()
    {
        var result = await OutcomeAsync(
            "public static async Task M(Box b) { Contract.Requires(b != null); Contract.Ensures(b.F == 0); await Task.Yield(); b.F = 1; }"
        );

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [Test]
    public async Task ResultTaskEnsuresOnAsyncIsNotProven()
    {
        var result = await OutcomeAsync(
            "public static async Task<int> M(int x) { Contract.Ensures(Contract.Result<Task<int>>() != null); return x; }"
        );

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    private static async Task<WorkerClaimResult> OutcomeAsync(string member)
    {
        ArgumentNullException.ThrowIfNull(member);
        using var project = await ShadowTestProject.CreateAsync(Types + "\npublic sealed class C { " + member + " }\n");
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));
        var claim = response.Manifest.Claims.Single(static claim =>
            claim.CallableId.Contains("C.M", StringComparison.Ordinal)
            && claim.Kind is WorkerClaimKind.Postcondition or WorkerClaimKind.Effect);
        return response.ClaimResults.Single(result => result.ClaimId == claim.ClaimId);
    }
}
