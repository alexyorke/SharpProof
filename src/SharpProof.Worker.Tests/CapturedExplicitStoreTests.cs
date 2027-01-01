using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class CapturedExplicitStoreTests
{
    private const string Types =
        "using SharpProof.Attributes;\n"
        + "public static class Helpers {\n"
        + "  public static bool Unknown(object o) { return o != null && o.GetHashCode() > 0; }\n"
        + "}\n"
        + "public sealed class Box {\n"
        + "  public int N { get; set; } public bool P { get; set; } public int F; public Box? Next { get; set; }\n"
        + "  int n; public int W { get => n; set => n = value; }\n"
        + "}\n"
        + "public struct Sv { public int N { get; set; } }\n";

    [TestCase(
        "public bool M(Box b, bool x, bool y) { Contract.Requires(b != null); Contract.Ensures(Contract.Result<bool>() == (x || y)); b.P = x || y; return b.P; }"
    )]
    [TestCase(
        "public int M(Box b, bool x) { Contract.Requires(b != null); Contract.Ensures(Contract.Result<int>() == (x ? 1 : 2)); b.N = x ? 1 : 2; return b.N; }"
    )]
    [TestCase(
        "public int M(Box b, bool x) { Contract.Requires(b != null); Contract.Ensures(Contract.Result<int>() == (x ? 1 : 2)); b.F = x ? 1 : 2; return b.F; }"
    )]
    [TestCase(
        "public int M(Box b, bool x) { Contract.Requires(b != null); Contract.Ensures(Contract.Result<int>() == (x ? 1 : 2)); b.W = x ? 1 : 2; return b.W; }"
    )]
    [TestCase(
        "public int M(Box b, int v) { Contract.Requires(b != null); Contract.Ensures(Contract.Result<int>() >= 0); b.N = v > 0 ? v : 0; return b.N; }"
    )]
    [TestCase(
        "public int M(Box b, bool x) { Contract.Requires(b != null); Contract.Ensures(Contract.Result<int>() == (x ? 1 : 0)); int i = 0; b.P = x && i++ == 0; return i; }"
    )]
    [TestCase(
        "public int M(Box? b, bool x) { Contract.Ensures(Contract.Result<int>() == (x ? 1 : 0)); int i = 0; try { b!.P = x && i++ == 0; } catch (System.Exception) { } return i; }"
    )]
    [TestCase(
        "public int M(int?[,] a, bool x) { Contract.Ensures(Contract.Result<int>() == (x ? 3 : 2)); int i = 0; try { a[i++, i++] = x ? i++ : null; } catch (System.Exception) { } return i; }"
    )]
    [TestCase(
        "public int M(int?[] a, bool x) { Contract.Ensures(Contract.Result<int>() == (x ? 2 : 1)); int i = 0; try { a[i++] = x ? i++ : null; } catch (System.Exception) { } return i; }"
    )]
    [TestCase(
        "[DoesNotThrow] public void M(Box a, Box c, bool x) { Contract.Requires(a != null); var p = a; p.N = ((p = c) != null && x) ? 1 : 2; }"
    )]
    [TestCase(
        "[DoesNotThrow] public void M(Box a, Box c, bool x) { Contract.Requires(a != null); var p = a; p.F = ((p = c) != null && x) ? 1 : 2; }"
    )]
    [TestCase(
        "[DoesNotThrow] public void M(Box a, Box c, bool x) { Contract.Requires(a != null); var p = a; p.W = ((p = c) != null && x) ? 1 : 2; }"
    )]
    [TestCase(
        "public int M(Box a, Box c, bool x) { Contract.Requires(a != null && c != null); Contract.Ensures(Contract.Result<int>() == (x ? 1 : 2)); var p = a; p.N = ((p = c) != null && x) ? 1 : 2; return a.N; }"
    )]
    [TestCase(
        "static Box Same(Box b) { return b; } public int M(Box b, bool x) { Contract.Requires(b != null); Contract.Ensures(Contract.Result<int>() == (x ? 1 : 2)); Same(b).N = x ? 1 : 2; return b.N; }"
    )]
    [TestCase(
        "[DoesNotThrow] public void M(Box b, Box other, bool x) { Contract.Requires(b != null && b.Next != null); b.Next!.N = ((b.Next = other) != null && x) ? 1 : 2; }"
    )]
    [TestCase(
        "public int M(bool x) { Contract.Ensures(Contract.Result<int>() == (x ? 1 : 2)); var s = new Sv(); s.N = x ? 1 : 2; return s.N; }"
    )]
    [TestCase(
        "public int M(bool x) { Contract.Ensures(Contract.Result<int>() == 0); var s = new Sv(); var previous = s; s.N = x ? 1 : 2; return previous.N; }"
    )]
    public async Task AStoreThroughAReceiverWithABranchingValueGoesToTheReceiverEvaluatedFirst(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase(
        "public bool M(Box b, object o) { Contract.Requires(b != null); Contract.Ensures(Contract.Result<bool>() == false); b.P = o == null || Helpers.Unknown(o); return b.P; }"
    )]
    [TestCase(
        "public int M(Box b, bool x) { Contract.Requires(b != null); Contract.Ensures(Contract.Result<int>() == 1); b.N = x ? 1 : 2; return b.N; }"
    )]
    [TestCase(
        "public int M(bool x) { Contract.Ensures(Contract.Result<int>() == 1); var s = new Sv(); s.N = x ? 1 : 2; return s.N; }"
    )]
    [TestCase(
        "public int M(bool x) { Contract.Ensures(Contract.Result<int>() == (x ? 1 : 2)); var s = new Sv(); var previous = s; s.N = x ? 1 : 2; return previous.N; }"
    )]
    [TestCase(
        "public int M(Box a, Box c, bool x) { Contract.Requires(a != null && c != null); Contract.Ensures(Contract.Result<int>() == ((c != null && x) ? 1 : 2)); var p = a; p.N = ((p = c) != null && x) ? 1 : 2; return c.N; }"
    )]
    [TestCase(
        "public int M(Box a, Box c, bool x) { Contract.Requires(a != null && c != null); Contract.Ensures(Contract.Result<int>() == ((c != null && x) ? 1 : 2)); var p = a; p.F = ((p = c) != null && x) ? 1 : 2; return c.F; }"
    )]
    [TestCase("[DoesNotThrow] public void M(Box b, bool x) { b.N = x ? 1 : 2; }")]
    public async Task AStoreThroughAReceiverWithABranchingValueIsNotMoreThanItIs(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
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
