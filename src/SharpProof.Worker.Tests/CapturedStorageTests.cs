using System.Linq;
using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

// A captured variable is one piece of storage that the owner and its delegates
// share. An unknown call may run a delegate,
// keep it for later or reflect into its target, so after it the owner knows no
// captured value. Each case first proves the claim without the call, so a
// refusal to lower cannot pass for an invalidation.
[TestFixture]
public sealed class CapturedStorageTests
{
    private const string Helpers =
        "using SharpProof.Attributes;\n"
        + "public static class C { static System.Func<int> s_kept; "
        + "static void Invoke(System.Func<int> f) { f(); } "
        + "static void Keep(System.Func<int> f) { s_kept = f; } "
        + "static void Retarget(System.Func<int> f) { var target = f.Target; target.GetType().GetFields()[0].SetValue(target, 100); } "
        + "static void ThrowThenRun(System.Func<int> f) { try { throw new System.InvalidOperationException(); } finally { f(); } } ";

    private const string Claim = "public static int M(int n) { Contract.Ensures(Contract.Result<int>() == n); ";

    [TestCase("int x = n; x = x + 1; System.Func<int> f = () => x; x = n; return x;")]
    [TestCase("int x = 0; System.Func<int> f = () => x; x = n; return x;")]
    [TestCase("int x = n; System.Func<int> f = () => x; System.Func<int> g = () => x + 1; return x;")]
    [TestCase("int x = n; { int z = x; System.Func<int> f = () => x + z; x = z; } return x;")]
    public async Task CapturedValuesAreKnownWithoutAnUnknownCall(string body)
    {
        System.ArgumentNullException.ThrowIfNull(body);

        var result = await ResultAsync(Claim + body + " }");

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    // An invoking callee, a retaining one followed by a later call, one that
    // reflects into the delegate's target, and two delegates over one variable.
    [TestCase("int x = n; System.Func<int> f = () => x; Invoke(f); return x;")]
    [TestCase("int x = n; System.Func<int> f = () => x; f(); return x;")]
    [TestCase("int x = n; System.Func<int> f = () => x; Keep(f); x = n; System.Console.Read(); return x;")]
    [TestCase("int x = n; System.Func<int> f = () => x; Retarget(f); return x;")]
    [TestCase("int x = n; System.Func<int> f = () => x; System.Func<int> g = () => x + 1; Invoke(g); return x;")]
    [TestCase("int y = n; for (int i = 0; i < 2; i++) { int x = y; System.Func<int> f = () => x; Invoke(f); y = x; } return y;")]
    [TestCase("int x = n; { int z = x; System.Func<int> f = () => x + z; Invoke(f); x = z; } return x;")]
    // The read on the left happens before the call on the right changes x.
    [TestCase("int x = n; System.Func<int> f = () => x; return x - (f() * 0 + x) + n;")]
    public async Task UnknownCallsForgetCapturedValues(string body)
    {
        System.ArgumentNullException.ThrowIfNull(body);

        var result = await ResultAsync(Claim + body + " }");

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Unknown), result.Reason.ToString());
        Assert.That(result.Reason, Is.EqualTo(WorkerClaimReason.CounterexampleNotReplayable));
    }

    // A filter runs before the finally blocks below its frame, and those can
    // run the delegate before the handler does, so what the filter learned
    // about a captured variable does not hold in the handler.
    [TestCase(
        "int x = n; System.Func<int> f = () => x; try { ThrowThenRun(f); } catch (System.InvalidOperationException) when (x == n) { return x; } return n;"
    )]
    [TestCase(
        "int x = n; System.Func<int> f = () => x; try { ThrowThenRun(f); } catch (System.InvalidOperationException) { return x; } return n;"
    )]
    public async Task FilteredHandlersDoNotKeepCapturedValues(string body)
    {
        System.ArgumentNullException.ThrowIfNull(body);

        var result = await ResultAsync(Claim + body + " }");

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase("[EnforcePure] public static int M(int n) { int x = n; System.Func<int> f = () => x; Invoke(f); return x; }")]
    [TestCase("[EnforcePure] public static void M(int n) { int x = n; System.Func<int> f = () => x; Keep(f); }")]
    [TestCase("[EnforcePure] public static void M(int n) { int x = n; System.Func<int> f = () => x; Retarget(f); }")]
    public async Task PurityFailsWhereADelegateReachesUnknownCode(string member)
    {
        System.ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    // A lambda that writes a captured scalar leaves it alone until invoked.
    [TestCase("int x = n; System.Action a = () => x++; return x;")]
    [TestCase("int x = 0; System.Action a = () => { x = 1; }; x = n; return x;")]
    public async Task AnUninvokedWritingLambdaKeepsTheValue(string body)
    {
        System.ArgumentNullException.ThrowIfNull(body);

        var result = await ResultAsync(Claim + body + " }");

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase("int x = n; System.Func<int> a = () => x++; a(); return x;")]
    [TestCase("int x = n; System.Func<int> a = () => x = 0; Invoke(a); return x;")]
    [TestCase("int x = n; System.Func<int> a = () => x += 1; Keep(a); x = n; System.Console.Read(); return x;")]
    [TestCase("int x = n; System.Func<int> a = () => x--; Retarget(a); return x;")]
    [TestCase("int x = n; System.Func<int> a = () => { Set(out x); return 0; }; a(); return x;")]
    [TestCase("int x = n; int y = 0; System.Func<int> a = () => { (x, y) = (y, x); return 0; }; a(); return x;")]
    [TestCase("int x = n; System.Func<int> f = () => x; System.Func<int> a = () => x++; Invoke(a); return x;")]
    [TestCase("int x = n; System.Func<int> a = () => x++; return x - (a() * 0 + x) + n;")]
    public async Task InvokingAWritingLambdaForgetsTheValue(string body)
    {
        System.ArgumentNullException.ThrowIfNull(body);

        var result = await ResultAsync("static void Set(out int value) { value = 0; } " + Claim + body + " }");

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Unknown), result.Reason.ToString());
        Assert.That(result.Reason, Is.EqualTo(WorkerClaimReason.CounterexampleNotReplayable));
    }

    // The finally below the filter runs the writing lambda before the handler.
    [TestCase(
        "int x = n; System.Func<int> a = () => x++; try { ThrowThenRun(a); } catch (System.InvalidOperationException) when (x == n) { return x; } return n;"
    )]
    [TestCase(
        "int x = n; System.Func<int> a = () => x++; try { ThrowThenRun(a); } catch (System.InvalidOperationException) { return x; } return n;"
    )]
    public async Task FilteredHandlersDoNotKeepValuesALambdaWrites(string body)
    {
        System.ArgumentNullException.ThrowIfNull(body);

        var result = await ResultAsync(Claim + body + " }");

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    // An expanded callee's captured cells are forgotten as the root's are.
    [TestCase("", true)]
    [TestCase("a(); ", false)]
    public async Task ACalleesCapturedCellIsItsOwnSharedStorage(string call, bool proven)
    {
        var result = await ResultAsync(
            "static int Count(int n) { int x = n; System.Func<int> a = () => x++; " + call + "return x; } " + Claim + "return Count(n); }"
        );

        Assert.That(result.Outcome == WorkerClaimOutcome.Proven, Is.EqualTo(proven), result.Reason.ToString());
    }

    private static async Task<WorkerClaimResult> ResultAsync(string member)
    {
        using var project = await ShadowTestProject.CreateAsync(Helpers + member + " }\n");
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
