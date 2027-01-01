using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class AnonymousStaticLocalFunctionTests
{
    [TestCase(
        "[DoesNotThrow] public static System.Action M() { static void Local() { throw new System.Exception(); } return () => Local(); }"
    )]
    [TestCase(
        "[EnforcePure] public static System.Action M(int value) { static void Store(int x) { field = x; } System.Action f = () => Store(value); return f; }"
    )]
    public async Task CreatingTheLambdaDoesNotRunTheStaticLocalFunction(string member)
    {
        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase("[EnforcePure] public static System.Func<int> M(int n) { int Read() => n; return () => Read(); }")]
    [TestCase("[DoesNotThrow] public static System.Func<System.Func<int>> M(int n) { int Read() => n; return () => Read; }")]
    [TestCase("[EnforcePure] public static System.Func<int> M(int n) { int Read() => n; int Wrap() => Read(); return Wrap; }")]
    [TestCase("[EnforcePure] public static System.Action M(int n) { void Store() => field = n; return () => Store(); }")]
    public async Task CreatingADelegateCanCaptureAStableCellThroughALocalFunction(string member)
    {
        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase(
        "[DoesNotThrow] public static void M() { static void Local() { throw new System.Exception(); } System.Action f = () => Local(); f(); }"
    )]
    [TestCase(
        "public static int M() { Contract.Ensures(Contract.Result<int>() == 0); int x = 0; static void Bump(ref int y) { y++; } System.Action f = () => Bump(ref x); f(); return x; }"
    )]
    [TestCase(
        "public static int M() { Contract.Ensures(Contract.Result<int>() == 0); int x = 0; int Read() => x; System.Func<int> f = () => Read(); x++; return f(); }"
    )]
    [TestCase(
        "public static int M() { Contract.Ensures(Contract.Result<int>() == 0); int x = 0; int Read() => ++x; int Wrap() => Read(); System.Func<int> f = Wrap; return f(); }"
    )]
    [TestCase("[EnforcePure] public static void M(int n) { void Store() => field = n; System.Action f = () => Store(); f(); }")]
    public async Task InvocationAndMutableCapturesAreNotAssumedSafe(string member)
    {
        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    private static async Task<WorkerClaimResult> ResultAsync(string member)
    {
        ArgumentNullException.ThrowIfNull(member);
        using var project = await ShadowTestProject.CreateAsync(
            "using SharpProof.Attributes; public static class C { static int field; " + member + " }"
        );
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
