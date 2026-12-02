using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class ImplicitStaticMethodGroupTests
{
    [TestCase("[DoesNotThrow] public static System.Action M() => Throws;")]
    [TestCase("[EnforcePure] public static System.Action M() => Writes;")]
    [TestCase("[DoesNotThrow] public static System.Func<int> M() => ThrowsInt;")]
    [TestCase("[EnforcePure] public static System.Func<int> M() => WritesInt;")]
    public async Task ConversionDoesNotRunTheMethodBody(string member)
    {
        var result = await ResultAsync(member);
        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase("[DoesNotThrow] public static void M() { System.Action a = Throws; a(); }")]
    [TestCase("[EnforcePure] public static void M() { System.Action a = Writes; a(); }")]
    [TestCase("[ZeroAllocations] public static System.Action M() => Writes;")]
    [TestCase("[DoesNotThrow] public static System.Action M() => Dangerous.Callback;")]
    [TestCase("[DoesNotThrow] public static int M() { System.Func<int> f = ThrowsInt; return f(); }")]
    [TestCase("[EnforcePure] public static int M() { System.Func<int> f = WritesInt; return f(); }")]
    [TestCase("[ZeroAllocations] public static System.Func<int> M() => WritesInt;")]
    [TestCase("[DoesNotThrow] public static System.Func<int> M() => Dangerous.Compute;")]
    public async Task InvocationAllocationAndTypeInitializationAreNotAssumedSafe(string member)
    {
        var result = await ResultAsync(member);
        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase("[DoesNotThrow] public static System.Action M() { static void Local() { throw new System.Exception(); } return Local; }")]
    [TestCase("[EnforcePure] public static System.Action M() { static void Local() { field++; } return Local; }")]
    public async Task StaticLocalConversionDoesNotRunItsBody(string member)
    {
        var result = await ResultAsync(member);
        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase("[DoesNotThrow] public static void M() { static void Local() { throw new System.Exception(); } System.Action callback = Local; callback(); }")]
    [TestCase("[EnforcePure] public static void M() { static void Local() { field++; } System.Action callback = Local; callback(); }")]
    [TestCase("[ZeroAllocations] public static System.Action M() { static void Local() { } return Local; }")]
    [TestCase("[ZeroAllocations] public static System.Action M(int value) { System.Action unused = () => System.GC.KeepAlive(value); static void Local() { } return Local; }")]
    public async Task StaticLocalInvocationAndAllocationRemainUnknown(string member)
    {
        var result = await ResultAsync(member);
        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [Test]
    public async Task CapturingLambdaAndStaticLocalCannotProveAStaleCapture()
    {
        var result = await ResultAsync("public static int M(int value, System.Action<System.Action, System.Action> attack) { " +
            "Contract.Ensures(Contract.Result<int>() == value); int x = value; " +
            "System.Action captured = () => System.GC.KeepAlive(x); " +
            "static void Local() { } attack(captured, Local); return x; }");
        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [Test]
    public async Task CapturingLambdaAndStaticLocalCannotProveAStaleReference()
    {
        var result = await ResultAsync("public static object M(object value, System.Action<System.Action, System.Action> attack) { " +
            "Contract.Ensures(Contract.Result<object>() == value); object x = value; " +
            "System.Action captured = () => System.GC.KeepAlive(x); " +
            "static void Local() { } attack(captured, Local); return x; }");
        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [Test]
    public async Task ReceiverCaptureAndStaticLocalCannotProveAStaleField()
    {
        const string source = "using SharpProof.Attributes; public sealed class C { public int Field; " +
            "public int M(int value, System.Action<System.Action, System.Action> attack) { " +
            "Contract.Ensures(Contract.Result<int>() == value); Field = value; " +
            "System.Action captured = () => System.GC.KeepAlive(this); " +
            "static void Local() { } attack(captured, Local); return Field; } }";
        var result = await ResultForSourceAsync(source);
        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    private static async Task<WorkerClaimResult> ResultAsync(string member)
    {
        System.ArgumentNullException.ThrowIfNull(member);
        const string types = "using SharpProof.Attributes; public static class Dangerous { " +
            "static Dangerous() { throw new System.Exception(); } public static void Callback() { } public static int Compute() => 42; } " +
            "public static class C { static int field; static void Throws() { throw new System.Exception(); } " +
            "static void Writes() { field++; } static int ThrowsInt() => throw new System.Exception(); " +
            "static int WritesInt() => field++; ";
        return await ResultForSourceAsync(types + member + " }");
    }

    private static async Task<WorkerClaimResult> ResultForSourceAsync(string source)
    {
        System.ArgumentNullException.ThrowIfNull(source);
        using var project = new ShadowTestProject(source);
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));
        var claim = response.Manifest.Claims.Single(static claim => claim.CallableId.Contains("C.M", StringComparison.Ordinal) &&
            claim.Kind is WorkerClaimKind.Postcondition or WorkerClaimKind.Effect);
        return response.ClaimResults.Single(result => result.ClaimId == claim.ClaimId);
    }
}
