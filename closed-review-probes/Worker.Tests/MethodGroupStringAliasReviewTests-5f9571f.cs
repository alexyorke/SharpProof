using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class MethodGroupStringAliasReviewTests
{
    [TestCase("static")]
    [TestCase("instance")]
    [TestCase("virtual")]
    public async Task UnknownCallbackCannotPreserveAnAliasedStringObservation(string kind)
    {
        var group = kind switch
        {
            "static" => "StaticTarget",
            "instance" => "receiver.Plain",
            "virtual" => "receiver.Virtual",
            _ => throw new System.ArgumentOutOfRangeException(nameof(kind))
        };
        var source = "using SharpProof.Attributes; public class R { public void Plain() { } public virtual void Virtual() { } } " +
            "public static class C { static void StaticTarget() { } public static string M(string n, R receiver, System.Action<System.Action> hook) { " +
            "Contract.Requires(n == \"aaaa\"); Contract.Ensures(Contract.Result<string>() == \"aaaa\"); " +
            "System.Action group = " + group + "; hook(group); return n; } }";
        using var project = new ShadowTestProject(source);
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));
        var claim = response.Manifest.Claims.Single(static item => item.CallableId.Contains("C.M", StringComparison.Ordinal) &&
            item.Kind == WorkerClaimKind.Postcondition);
        var result = response.ClaimResults.Single(item => item.ClaimId == claim.ClaimId);
        await TestContext.Progress.WriteLineAsync($"Group={kind}, outcome={result.Outcome}, reason={result.Reason}");
        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }
}
