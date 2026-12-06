using System.Runtime.Loader;
using Microsoft.CodeAnalysis;
using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class MethodGroupSiblingCaptureReviewTests
{
    [TestCase("static", false)]
    [TestCase("instance", false)]
    [TestCase("virtual", false)]
    [TestCase("static", true)]
    [TestCase("instance", true)]
    [TestCase("virtual", true)]
    public async Task CallbackCanMutateSiblingLambdaCapture(string kind, bool reference)
    {
        var source = "using SharpProof.Attributes; " + Subject(kind, reference, includeContract: true);
        using var project = new ShadowTestProject(source);
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));
        var claim = response.Manifest.Claims.Single(static item => item.CallableId.Contains("C.M", StringComparison.Ordinal) &&
            item.Kind == WorkerClaimKind.Postcondition);
        var result = response.ClaimResults.Single(item => item.ClaimId == claim.ClaimId);
        await TestContext.Progress.WriteLineAsync($"Group={kind}, reference={reference}, outcome={result.Outcome}, reason={result.Reason}");
        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase("static", false, false)]
    [TestCase("static", false, true)]
    [TestCase("instance", false, false)]
    [TestCase("instance", false, true)]
    [TestCase("virtual", false, false)]
    [TestCase("virtual", false, true)]
    [TestCase("static", true, false)]
    [TestCase("static", true, true)]
    [TestCase("instance", true, false)]
    [TestCase("instance", true, true)]
    [TestCase("virtual", true, false)]
    [TestCase("virtual", true, true)]
    public void ReflectionChangesTheSharedCapture(string kind, bool reference, bool release)
    {
        var driver = reference
            ? "public static bool Run() { var input = new object(); return object.ReferenceEquals(input, C.M(input, new R(), Mutate)); } "
            : "public static int Run() => C.M(new R(), Mutate); ";
        var replacement = reference ? "new object()" : "7";
        var source = Subject(kind, reference, includeContract: false) + " public static class Driver { " + driver +
            "static void Mutate(System.Action capture, System.Action group) { var target = capture.Target!; " +
            "var field = target.GetType().GetField(\"x\", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic)!; " +
            "field.SetValue(target, " + replacement + "); } }";
        var compilation = TestCompilation.CreateExact("MethodGroupSiblingCaptureOracle", [("Subject.cs", source)]);
        compilation = compilation.WithOptions(compilation.Options.WithOptimizationLevel(release ? OptimizationLevel.Release : OptimizationLevel.Debug));
        using var image = new MemoryStream();
        Assert.That(compilation.Emit(image).Success, Is.True);
        image.Position = 0;
        var runtime = new AssemblyLoadContext("MethodGroupSiblingCaptureOracle", isCollectible: true);
        try
        {
            var run = runtime.LoadFromStream(image).GetType("Driver")!.GetMethod("Run")!;
            Assert.That(run.Invoke(null, null), Is.EqualTo(reference ? false : 7));
        }
        finally { runtime.Unload(); }
    }

    private static string Subject(string kind, bool reference, bool includeContract)
    {
        var group = kind switch
        {
            "static" => "StaticTarget",
            "instance" => "receiver.Plain",
            "virtual" => "receiver.Virtual",
            _ => throw new System.ArgumentOutOfRangeException(nameof(kind))
        };
        var resultType = reference ? "object" : "int";
        var parameter = reference ? "object input, " : "";
        var initial = reference ? "input" : "5";
        var assertion = reference ? "Contract.Result<object>() == input" : "Contract.Result<int>() == 5";
        return "public class R { public void Plain() { } public virtual void Virtual() { } } " +
            "public static class C { static void StaticTarget() { } public static " + resultType + " M(" + parameter +
            "R receiver, System.Action<System.Action, System.Action> hook) { " +
            (includeContract ? "Contract.Ensures(" + assertion + "); " : "") + resultType + " x = " + initial + "; " +
            "System.Action capture = () => System.GC.KeepAlive(x); System.Action group = " + group + "; " +
            "hook(capture, group); return x; } }";
    }
}
