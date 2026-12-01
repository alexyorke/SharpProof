using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class ImplicitInstanceMethodGroupTests
{
    [TestCase("[EnforcePure] public static System.Action M(Receiver receiver) => receiver.Writes;")]
    [TestCase("[DoesNotThrow] public static System.Action M() => new Receiver().Throws;")]
    public async Task CreationDoesNotRunTheTarget(string member)
    {
        var result = await ResultAsync(member);
        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase("[DoesNotThrow] public static System.Action M(Receiver receiver) => receiver.Throws;")]
    [TestCase("[ZeroAllocations] public static System.Action M(Receiver receiver) => receiver.Writes;")]
    [TestCase("[EnforcePure] public static System.Action M() => GetReceiver().Writes;")]
    [TestCase("[DoesNotThrow] public static void M(Receiver receiver) { System.Action a = receiver.Throws; a(); }")]
    [TestCase("[EnforcePure] public static void M(Receiver receiver) { System.Action a = receiver.Writes; a(); }")]
    [TestCase("[DoesNotThrow] public static System.Action M(DangerousReceiver receiver) => receiver.Callback;")]
    [TestCase("[EnforcePure] public static System.Action M() => GetReceiver().Extension;")]
    public async Task ReceiverAndInvocationEffectsAreNotAssumedSafe(string member)
    {
        var result = await ResultAsync(member);
        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    private static async Task<WorkerClaimResult> ResultAsync(string member)
    {
        ArgumentNullException.ThrowIfNull(member);
        const string types = "using SharpProof.Attributes; public static class ReceiverExtensions { " +
            "public static void Extension(this Receiver receiver) { } } public sealed class DangerousReceiver { " +
            "static DangerousReceiver() { throw new System.Exception(); } public void Callback() { } } " +
            "public sealed class Receiver { " +
            "public void Throws() { throw new System.Exception(); } public void Writes() { Subject.Field++; } } " +
            "public static class Subject { public static int Field; static Receiver GetReceiver() { Field++; return null; } ";
        using var project = new ShadowTestProject(types + member + " }");
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));
        var claim = response.Manifest.Claims.Single(static claim => claim.CallableId.Contains("Subject.M", StringComparison.Ordinal) &&
            claim.Kind is WorkerClaimKind.Postcondition or WorkerClaimKind.Effect);
        return response.ClaimResults.Single(result => result.ClaimId == claim.ClaimId);
    }
}
