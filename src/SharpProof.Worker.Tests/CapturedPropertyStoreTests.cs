using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

// A property of `this` assigned a value that branches is named before the
// branches run and stored after them, as a plain assignment is. The right-hand
// side runs once, and a fault in it leaves the property as it was.
[TestFixture]
public sealed class CapturedPropertyStoreTests
{
    private const string Types =
        "using SharpProof.Attributes;\n"
        + "public static class Helpers {\n"
        + "  public static bool Unknown(object o) { return o != null && o.GetHashCode() > 0; }\n"
        + "}\n";

    [TestCase(
        "public bool P { get; set; } public bool M(bool a, bool b) { Contract.Ensures(Contract.Result<bool>() == (a || b)); P = a || b; return P; }"
    )]
    [TestCase(
        "public bool P { get; private set; } public bool M(bool a, bool b) { Contract.Ensures(Contract.Result<bool>() == (a && b)); P = a && b; return P; }"
    )]
    [TestCase(
        "public int N { get; set; } public int M(bool a) { Contract.Ensures(Contract.Result<int>() == (a ? 1 : 2)); N = a ? 1 : 2; return N; }"
    )]
    [TestCase(
        "public int N { get; set; } public int M(int v) { Contract.Ensures(Contract.Result<int>() >= 0); N = v > 0 ? v : 0; return N; }"
    )]
    [TestCase(
        "public string? S { get; set; } public bool M(string? a) { Contract.Ensures(Contract.Result<bool>()); S = a ?? \"x\"; return S != null; }"
    )]
    // A setter with a body runs with the value the branches produced.
    [TestCase(
        "int n; public int N { get => n; set => n = value; } public int M(bool a) { Contract.Ensures(Contract.Result<int>() == (a ? 1 : 2)); N = a ? 1 : 2; return n; }"
    )]
    // The right-hand side runs once, left to right.
    [TestCase(
        "public bool P { get; set; } public int M(bool a) { Contract.Ensures(Contract.Result<int>() == (a ? 1 : 0)); int i = 0; P = a && i++ == 0; return i; }"
    )]
    // A fault in the right-hand side keeps the earlier value.
    [TestCase(
        "public bool P { get; set; } public bool M(bool a, int[]? arr) { Contract.Ensures(a || arr != null || !Contract.Result<bool>()); P = false; try { P = a || arr![0] > 0; } catch (System.Exception) { } return P; }"
    )]
    public async Task APropertyStoreWithABranchingValueIsStoredAfterTheBranches(string member)
    {
        System.ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    // What the right-hand side calls is unknown, so the stored value is too.
    [TestCase(
        "public bool P { get; set; } public bool M(object o) { Contract.Ensures(Contract.Result<bool>() == false); P = o == null || Helpers.Unknown(o); return P; }"
    )]
    // The value read back is the one stored, not another.
    [TestCase(
        "public int N { get; set; } public int M(bool a) { Contract.Ensures(Contract.Result<int>() == 1); N = a ? 1 : 2; return N; }"
    )]
    // A setter that throws leaves the earlier value only when it throws first.
    [TestCase(
        "int n; public int N { get => n; set { if (value < 0) throw new System.ArgumentException(); n = value; } } public int M(bool a) { Contract.Ensures(Contract.Result<int>() == 1); N = 1; try { N = a ? 5 : -1; } catch (System.ArgumentException) { } return n; }"
    )]
    public async Task APropertyStoreWithABranchingValueIsNotMoreThanItIs(string member)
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
