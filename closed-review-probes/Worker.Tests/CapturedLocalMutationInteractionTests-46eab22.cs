using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class CapturedLocalMutationInteractionTests
{
    [TestCase("int value = 5; int Local() => value; System.Func<int> callback = Local; value = 6; Tamper(callback); return value;", 6)]
    [TestCase("int value = 5; int Local() => value; void Sibling() { value++; } System.Func<int> callback = Local; Sibling(); return value;", 5)]
    [TestCase("int value = 5; int Local() => value; System.Action sibling = () => value++; System.Func<int> callback = Local; sibling(); return value;", 5)]
    [TestCase("int value = 5; int Local() { int Inner() => value; return Inner(); } System.Func<int> callback = Local; Tamper(callback); return value;", 5)]
    [TestCase("int value = 5; int Local() => value; System.Func<int> callback = Local; try { TamperAndThrow(callback); } catch (System.Exception) when (value > 0) { return value; } return 5;", 5)]
    public async Task MutationAndCallbacksCannotProveAStaleValue(string body, int expected)
    {
        var result = await ResultAsync(body, expected);
        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [Test]
    public async Task OwnerWriteAfterCallbackCanRestoreTheValue()
    {
        const string body = "int value = 5; int Local() => value; System.Func<int> callback = Local; Tamper(callback); value = 6; return value;";
        var result = await ResultAsync(body, 6);
        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    private static async Task<WorkerClaimResult> ResultAsync(string body, int expected)
    {
        System.ArgumentNullException.ThrowIfNull(body);
        var source = "using SharpProof.Attributes; public static class C { " +
            "static void Tamper(System.Delegate callback) { foreach (var f in callback.Target!.GetType().GetFields(" +
            "System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic)) " +
            "{ if (f.FieldType == typeof(int)) f.SetValue(callback.Target, 42); } } " +
            "static void TamperAndThrow(System.Delegate callback) { Tamper(callback); throw new System.Exception(); } " +
            "public static int M() { Contract.Ensures(Contract.Result<int>() == " + expected.ToString(System.Globalization.CultureInfo.InvariantCulture) + "); " + body + " } }";
        using var project = new ShadowTestProject(source);
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));
        var claim = response.Manifest.Claims.Single(static claim => claim.CallableId.Contains("C.M", StringComparison.Ordinal) &&
            claim.Kind == WorkerClaimKind.Postcondition);
        return response.ClaimResults.Single(result => result.ClaimId == claim.ClaimId);
    }
}
