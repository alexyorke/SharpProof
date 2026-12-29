using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class SourceStructConstructionTests
{
    private const string Types =
        "using SharpProof.Attributes;\n"
        + "public sealed class Box { public int N; }\n"
        + "public readonly struct Dv { public double V { get; } public Dv(double v) { V = v; } }\n"
        + "public readonly struct Guarded { public double V { get; } public Guarded(double v) { if (v < 0) throw new System.ArgumentException(\"v\"); V = v; } }\n"
        + "public readonly struct Holder { public double V { get; } public Holder(double v, Box box) { V = v; box.N = 9; } }\n"
        + "public readonly struct Late { public static readonly System.DateTime Now = System.DateTime.Now; public double V { get; } public Late(double v) { V = v; } }\n";

    [TestCase("public static int M(double n) { Contract.Ensures(Contract.Result<int>() == 7); var created = new Dv(n); return 7; }")]
    [TestCase("public static int M() { Contract.Ensures(Contract.Result<int>() == 1); int i = 0; var created = new Dv(i++); return i; }")]
    [TestCase("public static int M(double n) { Contract.Ensures(Contract.Result<int>() == 3); Dv created = new(n); return 3; }")]
    [TestCase(
        "public static int M(double n) { Contract.Ensures(Contract.Result<int>() == 4); try { var created = new Guarded(n); } catch (System.ArgumentException) { } return 4; }"
    )]
    public async Task ConstructingASourceStructKeepsTheLocalsItDoesNotTouch(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase("public static int M() { Contract.Ensures(Contract.Result<int>() == 0); int i = 0; var created = new Dv(i++); return i; }")]
    [TestCase(
        "public static int M(double n) { Contract.Ensures(Contract.Result<int>() == 1); int r = 0; try { var created = new Guarded(n); r = 1; } catch (System.ArgumentException) { r = 2; } return r; }"
    )]
    [TestCase(
        "public static int M(double n) { Contract.Ensures(Contract.Result<int>() == 2); int r = 0; try { var created = new Guarded(n); r = 1; } catch (System.ArgumentException) { r = 2; } return r; }"
    )]
    [TestCase("public static double M(double n) { Contract.Ensures(Contract.Result<double>() == n); return new Dv(n).V; }")]
    [TestCase(
        "public static int M(Box box) { Contract.Requires(box != null); Contract.Ensures(Contract.Result<int>() == 1); box.N = 1; var created = new Holder(1, box); return box.N; }"
    )]
    [TestCase("public static int M(double n) { Contract.Ensures(Contract.Result<int>() == 1); var created = new Late(n); return 1; }")]
    public async Task ConstructingASourceStructIsAnUnknownCall(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [Test]
    public async Task AConstructorRequiresClauseIsCheckedAtTheCall()
    {
        const string source =
            "using SharpProof.Attributes;\n"
            + "public readonly struct Pre { public double V { get; } public Pre(int n, double v) { Contract.Requires(n > 0); V = v; } }\n"
            + "public static class C {\n"
            + "  public static int Good(int n) { Contract.Requires(n > 0); var created = new Pre(n, 1.5); return n; }\n"
            + "  public static int Bad(int n) { var created = new Pre(n, 1.5); return n; }\n}\n";
        using var project = await ShadowTestProject.CreateAsync(source);
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);

        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));
        WorkerClaimResult CallResult(string caller)
        {
            var claim = response.Manifest.Claims.Single(item =>
                item.Kind == WorkerClaimKind.CallPrecondition && item.CallableId.Contains(caller, StringComparison.Ordinal)
            );
            return response.ClaimResults.Single(result => result.ClaimId == claim.ClaimId);
        }

        Assert.That(CallResult("C.Good").Outcome, Is.EqualTo(WorkerClaimOutcome.Proven));
        Assert.That(CallResult("C.Bad").Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven));
    }

    private static async Task<WorkerClaimResult> ResultAsync(string member)
    {
        ArgumentNullException.ThrowIfNull(member);
        using var project = await ShadowTestProject.CreateAsync(Types + "public static class C { " + member + " }\n");
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));
        var claim = response.Manifest.Claims.Single(static claim =>
            claim.CallableId.Contains("C.M", StringComparison.Ordinal)
            && claim.Kind is WorkerClaimKind.Postcondition or WorkerClaimKind.Effect
        );
        return response.ClaimResults.Single(result => result.ClaimId == claim.ClaimId);
    }
}
