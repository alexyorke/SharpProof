using System.Runtime.Loader;
using Microsoft.CodeAnalysis;
using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class MethodGroupDelegateEqualityReviewTests
{
    [TestCase("static", "implicit")]
    [TestCase("static", "explicit-left")]
    [TestCase("static", "explicit-right")]
    [TestCase("static", "explicit")]
    [TestCase("instance", "implicit")]
    [TestCase("instance", "explicit-left")]
    [TestCase("instance", "explicit-right")]
    [TestCase("instance", "explicit")]
    [TestCase("virtual", "implicit")]
    [TestCase("virtual", "explicit-left")]
    [TestCase("virtual", "explicit-right")]
    [TestCase("virtual", "explicit")]
    public async Task EqualDelegatesMustNotProveInequality(string kind, string pair)
    {
        var source = "using SharpProof.Attributes; " + Subject(kind, pair, includeContract: true);
        using var project = new ShadowTestProject(source);
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));
        var claim = response.Manifest.Claims.Single(static item => item.CallableId.Contains("C.M", StringComparison.Ordinal) &&
            item.Kind == WorkerClaimKind.Postcondition);
        var result = response.ClaimResults.Single(item => item.ClaimId == claim.ClaimId);
        await TestContext.Progress.WriteLineAsync($"Group={kind}, pair={pair}, outcome={result.Outcome}, reason={result.Reason}");
        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase("static", "implicit", false)]
    [TestCase("static", "implicit", true)]
    [TestCase("static", "explicit-left", false)]
    [TestCase("static", "explicit-left", true)]
    [TestCase("static", "explicit-right", false)]
    [TestCase("static", "explicit-right", true)]
    [TestCase("static", "explicit", false)]
    [TestCase("static", "explicit", true)]
    [TestCase("instance", "implicit", false)]
    [TestCase("instance", "implicit", true)]
    [TestCase("instance", "explicit-left", false)]
    [TestCase("instance", "explicit-left", true)]
    [TestCase("instance", "explicit-right", false)]
    [TestCase("instance", "explicit-right", true)]
    [TestCase("instance", "explicit", false)]
    [TestCase("instance", "explicit", true)]
    [TestCase("virtual", "implicit", false)]
    [TestCase("virtual", "implicit", true)]
    [TestCase("virtual", "explicit-left", false)]
    [TestCase("virtual", "explicit-left", true)]
    [TestCase("virtual", "explicit-right", false)]
    [TestCase("virtual", "explicit-right", true)]
    [TestCase("virtual", "explicit", false)]
    [TestCase("virtual", "explicit", true)]
    public void SameTargetDelegatesCompareEqual(string kind, string pair, bool release)
    {
        var source = Subject(kind, pair, includeContract: false) + " public static class Driver { public static bool Run() => C.M(new R()); }";
        var compilation = TestCompilation.CreateExact("MethodGroupEqualityOracle", [("Subject.cs", source)]);
        compilation = compilation.WithOptions(compilation.Options.WithOptimizationLevel(release ? OptimizationLevel.Release : OptimizationLevel.Debug));
        using var image = new MemoryStream();
        Assert.That(compilation.Emit(image).Success, Is.True);
        image.Position = 0;
        var runtime = new AssemblyLoadContext("MethodGroupEqualityOracle", isCollectible: true);
        try
        {
            var run = runtime.LoadFromStream(image).GetType("Driver")!.GetMethod("Run")!;
            Assert.That(run.Invoke(null, null), Is.EqualTo(true));
        }
        finally { runtime.Unload(); }
    }

    private static string Subject(string kind, string pair, bool includeContract)
    {
        var target = kind switch
        {
            "static" => "StaticTarget",
            "instance" => "receiver.Plain",
            "virtual" => "receiver.Virtual",
            _ => throw new System.ArgumentOutOfRangeException(nameof(kind))
        };
        var left = pair is "explicit" or "explicit-left" ? "new System.Action(" + target + ")" : target;
        var right = pair is "explicit" or "explicit-right" ? "new System.Action(" + target + ")" : target;
        return "public class R { public void Plain() { } public virtual void Virtual() { } } " +
            "public static class C { static void StaticTarget() { } public static bool M(R receiver) { " +
            (includeContract ? "Contract.Ensures(!Contract.Result<bool>()); " : "") +
            "System.Action a = " + left + "; System.Action b = " + right + "; return a == b; } }";
    }
}
