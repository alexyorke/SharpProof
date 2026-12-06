using System.Runtime.Loader;
using Microsoft.CodeAnalysis;
using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class MethodGroupInterfaceCaptureReviewTests
{
    [Test]
    public async Task InterfaceBindingCanMutateARegisteredCapture()
    {
        var source = "using SharpProof.Attributes; " + Subject(includeContract: true);
        using var project = new ShadowTestProject(source);
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));
        var claim = response.Manifest.Claims.Single(static item => item.CallableId.Contains("C.M", StringComparison.Ordinal) &&
            item.Kind == WorkerClaimKind.Postcondition);
        var result = response.ClaimResults.Single(item => item.ClaimId == claim.ClaimId);
        await TestContext.Progress.WriteLineAsync($"Interface binding outcome={result.Outcome}, reason={result.Reason}");
        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase(false)]
    [TestCase(true)]
    public void DynamicInterfaceBindingCanChangeTheCapturedCell(bool release)
    {
        var source = Subject(includeContract: false) +
            "[System.Runtime.InteropServices.DynamicInterfaceCastableImplementation] public interface IImplementation : I { void I.Callback() { } } " +
            "public sealed class Receiver : System.Runtime.InteropServices.IDynamicInterfaceCastable { public System.Action Capture = null!; " +
            "public bool IsInterfaceImplemented(System.RuntimeTypeHandle type, bool throwing) => type.Equals(typeof(I).TypeHandle); " +
            "public System.RuntimeTypeHandle GetInterfaceImplementation(System.RuntimeTypeHandle type) { var target = Capture.Target!; " +
            "var field = target.GetType().GetField(\"x\", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic)!; " +
            "field.SetValue(target, 7); return typeof(IImplementation).TypeHandle; } } " +
            "public static class Driver { public static int Run() { var receiver = new Receiver(); return C.M((I)(object)receiver, capture => receiver.Capture = capture); } }";
        var compilation = TestCompilation.CreateExact("InterfaceCaptureOracle", [("Subject.cs", source)]);
        compilation = compilation.WithOptions(compilation.Options.WithOptimizationLevel(release ? OptimizationLevel.Release : OptimizationLevel.Debug));
        using var image = new MemoryStream();
        Assert.That(compilation.Emit(image).Success, Is.True);
        image.Position = 0;
        var runtime = new AssemblyLoadContext("InterfaceCaptureOracle", isCollectible: true);
        try
        {
            var run = runtime.LoadFromStream(image).GetType("Driver")!.GetMethod("Run")!;
            Assert.That(run.Invoke(null, null), Is.EqualTo(7));
        }
        finally { runtime.Unload(); }
    }

    private static string Subject(bool includeContract)
    {
        return "public interface I { void Callback(); } public static class C { " +
            "public static int M(I receiver, System.Action<System.Action> register) { " +
            (includeContract ? "Contract.Ensures(Contract.Result<int>() == 5); " : "") +
            "int x = 5; System.Action capture = () => System.GC.KeepAlive(x); register(capture); x = 5; " +
            "System.Action group = receiver.Callback; if (group == null) throw new System.InvalidOperationException(); return x; } }";
    }
}
