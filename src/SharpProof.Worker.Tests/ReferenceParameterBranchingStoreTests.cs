using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class ReferenceParameterBranchingStoreTests
{
    private const string Types = "using SharpProof.Attributes;\n";

    [TestCase("public static void M(bool h, out int y) { Contract.Ensures(Contract.ValueAtReturn(out y) == (h ? 1 : 2)); y = h ? 1 : 2; }")]
    [TestCase(
        "public static void M(bool a, bool b, out bool r) { Contract.Ensures(Contract.ValueAtReturn(out r) == (a && b)); r = a && b; }"
    )]
    [TestCase(
        "public static void M(bool a, bool b, out bool r) { Contract.Ensures(Contract.ValueAtReturn(out r) == (a || b)); r = a || b; }"
    )]
    [TestCase(
        "public static void M(int x, out int n) { Contract.Ensures(Contract.ValueAtReturn(out n) == (x > 3 ? (x > 9 ? 2 : 1) : 0)); n = x > 3 ? (x > 9 ? 2 : 1) : 0; }"
    )]
    [TestCase(
        "public static void M(int n, out int a, out int b) { Contract.Requires(n > -1000 && n < 1000); Contract.Ensures(Contract.ValueAtReturn(out b) == (n > 5 && n < 10 ? 1 : 0)); a = n > 0 ? n : -n; b = n > 5 && n < 10 ? 1 : 0; }"
    )]
    [TestCase(
        "public static int M(bool h, out int y) { Contract.Ensures(Contract.Result<int>() == Contract.ValueAtReturn(out y)); y = h ? 1 : 2; return y; }"
    )]
    [TestCase(
        "public static void M(bool h, out int y) { Contract.Ensures(Contract.ValueAtReturn(out y) == (h ? 3 : 4)); y = h ? 1 : 2; y = h ? 3 : 4; }"
    )]
    public async Task AStoreOfABranchingValueToAnOutParameterStoresTheValue(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase("public static void M(bool h, out int y) { Contract.Ensures(Contract.ValueAtReturn(out y) == 1); y = h ? 1 : 2; }")]
    [TestCase(
        "public static void M(bool a, bool b, out bool r) { Contract.Ensures(Contract.ValueAtReturn(out r) == (a || b)); r = a && b; }"
    )]
    [TestCase("public static void M(bool h, out int y) { Contract.Ensures(Contract.ValueAtReturn(out y) == (h ? 1 : 2)); y = h ? 3 : 4; }")]
    [TestCase("[DoesNotThrow] public static void M(int d, out int y) { y = d > 0 ? 1 : 10 / d; }")]
    [TestCase("[DoesNotThrow] public static void M(int x, bool h, out int y) { checked { y = h ? x + 1 : x - 1; } }")]
    [TestCase(
        "public static void M(int n, out int a, out int b) { Contract.Requires(n > -1000 && n < 1000); Contract.Ensures(Contract.ValueAtReturn(out a) == (n > 0 ? n : -n)); a = n > 0 ? n : -n; b = n > 5 && n < 10 ? 1 : 0; }"
    )]
    [TestCase(
        "public static int Value; public static int M(bool h, out int written) { Contract.Requires(Value == 0); Contract.Ensures(Contract.Result<int>() == 0); written = h ? 1 : 2; return Value; }"
    )]
    public async Task AStoreOfABranchingValueToAnOutParameterIsNotMoreThanItIs(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [Test]
    public async Task APurityClaimOnABranchingStoreToAnOutParameterIsRefuted()
    {
        var result = await ResultAsync("[EnforcePure] public static int M(bool h, out int y) { y = h ? 1 : 2; return 0; }");

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Refuted), result.Reason.ToString());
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
