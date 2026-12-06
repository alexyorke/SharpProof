using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class CapturedLocalMethodGroupTests
{
    [TestCase("[DoesNotThrow] public static System.Func<int> M(int n) { int Local() { System.GC.KeepAlive(n); throw new System.Exception(); } return Local; }")]
    [TestCase("[EnforcePure] public static System.Action M(int n) { void Local() { System.GC.KeepAlive(n); field++; } return Local; }")]
    public async Task ConversionDoesNotRunTheLocalFunction(string member)
    {
        var result = await ResultAsync(member);
        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase("[DoesNotThrow] public static int M(int n) { int Local() { System.GC.KeepAlive(n); throw new System.Exception(); } System.Func<int> callback = Local; return callback(); }")]
    [TestCase("[EnforcePure] public static void M(int n) { void Local() { System.GC.KeepAlive(n); field++; } System.Action callback = Local; callback(); }")]
    [TestCase("[ZeroAllocations] public static System.Func<int> M(int n) { int Local() => n; return Local; }")]
    [TestCase("[ZeroAllocations] public static int M(int n) { if (n != n) { int Local() => n; System.Func<int> callback = Local; System.GC.KeepAlive(callback); } return n; }")]
    public async Task InvocationAndFrameAllocationRemainUnknown(string member)
    {
        var result = await ResultAsync(member);
        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [Test]
    public async Task UnknownCallerCanChangeTheCompilerFrame()
    {
        const string member = "public static int M(int n) { Contract.Ensures(Contract.Result<int>() == n); " +
            "int value = n; int Local() => value; System.Func<int> callback = Local; Tamper(callback); return value; }";
        var result = await ResultAsync(member);
        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase("public static int M(int n) { Contract.Ensures(Contract.Result<int>() == 1); " +
        "int value = 1; int Local() => value; System.Func<int> callback = Local; " +
        "if (value == 1) { Tamper(callback); return value; } return 1; }")]
    [TestCase("public static int M(int n) { Contract.Requires(n == 1); Contract.Ensures(Contract.Result<int>() == n); " +
        "int Local() => n; System.Func<int> callback = Local; Tamper(callback); return 1; }")]
    public async Task CallbackInvalidatesBranchFactsAndExitParameters(string member)
    {
        var result = await ResultAsync(member);
        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task CallbackInSharedFilterFrameInvalidatesCapturedLocal(bool nested)
    {
        var member = "public static int M(int n) { Contract.Ensures(Contract.Result<int>() == 1); " +
            "try { return " + (nested ? "Middle()" : "Helper()") + "; } catch (System.Exception) when (n > 0) { return 1; } } " +
            (nested ? "static int Middle() => Helper(); " : "") +
            "static int Helper() { int value = 1; int Local() => value; System.Func<int> callback = Local; " +
            "if (value == 1) { Tamper(callback); return value; } return 1; }";
        var result = await ResultAsync(member);
        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [Test]
    public async Task CallbackPreservesEntryAndOldParameterValues()
    {
        const string member = "public static int M(int n) { Contract.Requires(n == 1); " +
            "Contract.Ensures(Contract.Result<int>() == Contract.Old(n)); int Local() => n; " +
            "System.Func<int> callback = Local; Tamper(callback); return 1; }";
        var result = await ResultAsync(member);
        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [Test]
    public async Task NoWritingCallKeepsTheCapturedValue()
    {
        const string member = "public static int M(int n) { Contract.Ensures(Contract.Result<int>() == n); " +
            "int Local() => n; System.Func<int> callback = Local; return n; }";
        var result = await ResultAsync(member);
        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [Test]
    public async Task ThrowingCallbackCannotLeaveAStaleCatchValue()
    {
        const string member = "public static int M(int n) { Contract.Ensures(Contract.Result<int>() == 1); " +
            "int value = 1; int Local() => value; System.Func<int> callback = Local; " +
            "try { TamperAndThrow(callback); } catch (System.Exception) { return value; } return 1; }";
        var result = await ResultAsync(member);
        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    private static async Task<WorkerClaimResult> ResultAsync(string member)
    {
        System.ArgumentNullException.ThrowIfNull(member);
        const string prefix = "using SharpProof.Attributes; public static class C { static int field; " +
            "static void Tamper(System.Delegate callback) { foreach (var f in callback.Target!.GetType().GetFields(" +
            "System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic)) " +
            "{ if (f.FieldType == typeof(int)) f.SetValue(callback.Target, 42); } } " +
            "static void TamperAndThrow(System.Delegate callback) { Tamper(callback); throw new System.Exception(); } ";
        using var project = new ShadowTestProject(prefix + member + " }");
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));
        var claim = response.Manifest.Claims.Single(static claim => claim.CallableId.Contains("C.M", StringComparison.Ordinal) &&
            claim.Kind is WorkerClaimKind.Postcondition or WorkerClaimKind.Effect);
        return response.ClaimResults.Single(result => result.ClaimId == claim.ClaimId);
    }
}
