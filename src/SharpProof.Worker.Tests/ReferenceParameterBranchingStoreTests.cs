using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

// A branching value stored to an out parameter is a write of the caller's storage that C# makes after the branches.
// The claims name the parameter's final value through Contract.ValueAtReturn. The worker verifies no ref parameter; the
// frontend tests cover those.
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
    // A nested conditional over an int branches as well.
    [TestCase(
        "public static void M(int x, out int n) { Contract.Ensures(Contract.ValueAtReturn(out n) == (x > 3 ? (x > 9 ? 2 : 1) : 0)); n = x > 3 ? (x > 9 ? 2 : 1) : 0; }"
    )]
    // Two out parameters: the one written last holds the value stored.
    [TestCase(
        "public static void M(int n, out int a, out int b) { Contract.Requires(n > -1000 && n < 1000); Contract.Ensures(Contract.ValueAtReturn(out b) == (n > 5 && n < 10 ? 1 : 0)); a = n > 0 ? n : -n; b = n > 5 && n < 10 ? 1 : 0; }"
    )]
    // The returned value and the out value agree.
    [TestCase(
        "public static int M(bool h, out int y) { Contract.Ensures(Contract.Result<int>() == Contract.ValueAtReturn(out y)); y = h ? 1 : 2; return y; }"
    )]
    // A later store of a branching value replaces an earlier one.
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
    // A division in the value can fault, and a checked result can leave the range.
    [TestCase("[DoesNotThrow] public static void M(int d, out int y) { y = d > 0 ? 1 : 10 / d; }")]
    [TestCase("[DoesNotThrow] public static void M(int x, bool h, out int y) { checked { y = h ? x + 1 : x - 1; } }")]
    // Another out parameter may be the same variable: the second store can change what the first one stored.
    [TestCase(
        "public static void M(int n, out int a, out int b) { Contract.Requires(n > -1000 && n < 1000); Contract.Ensures(Contract.ValueAtReturn(out a) == (n > 0 ? n : -n)); a = n > 0 ? n : -n; b = n > 5 && n < 10 ? 1 : 0; }"
    )]
    // The store may change a field the caller passed, so a claim about the field is not proven.
    [TestCase(
        "public static int Value; public static int M(bool h, out int written) { Contract.Requires(Value == 0); Contract.Ensures(Contract.Result<int>() == 0); written = h ? 1 : 2; return Value; }"
    )]
    public async Task AStoreOfABranchingValueToAnOutParameterIsNotMoreThanItIs(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    // A store to an out parameter writes the caller's storage, so a method that stores a branching value is not pure.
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
