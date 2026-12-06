using System.Runtime.Loader;
using Microsoft.CodeAnalysis;
using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class MethodGroupClosureReviewProbeTests
{
    [TestCase("StaticMethod")]
    [TestCase("receiver.InstanceMethod")]
    [TestCase("receiver.VirtualMethod")]
    [TestCase("LocalMethod")]
    public async Task UnknownCallerCannotProveCapturedScalarUnchanged(string group)
    {
        var local = group == "LocalMethod" ? "static void LocalMethod() { } " : "";
        var source = "using SharpProof.Attributes; public class C { " +
            "public static void StaticMethod() { } public void InstanceMethod() { } public virtual void VirtualMethod() { } " +
            "public static int M(int value, System.Action<System.Action, System.Action> attack, C receiver) { " +
            "Contract.Ensures(Contract.Result<int>() == value); int x = value; " +
            "System.Action captured = () => System.GC.KeepAlive(x); " + local +
            "attack(captured, " + group + "); return x; } }";
        using var project = new ShadowTestProject(source);
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));
        var claim = response.Manifest.Claims.Single(static item => item.CallableId.Contains("C.M", StringComparison.Ordinal) &&
            item.Kind == WorkerClaimKind.Postcondition);
        var result = response.ClaimResults.Single(item => item.ClaimId == claim.ClaimId);
        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), group + ": " + result.Reason);
    }

    [TestCase(false, "StaticMethod")]
    [TestCase(true, "StaticMethod")]
    [TestCase(false, "receiver.InstanceMethod")]
    [TestCase(true, "receiver.InstanceMethod")]
    [TestCase(false, "receiver.VirtualMethod")]
    [TestCase(true, "receiver.VirtualMethod")]
    [TestCase(false, "LocalMethod")]
    [TestCase(true, "LocalMethod")]
    public void CallbackCanMutateClosureInEmittedCode(bool release, string group)
    {
        var local = group == "LocalMethod" ? "static void LocalMethod() { } " : "";
        var source = "public class C { public static void StaticMethod() { } public void InstanceMethod() { } " +
            "public virtual void VirtualMethod() { } " +
            "public static int M(int value, System.Action<System.Action, System.Action> attack, C receiver) { " +
            "int x = value; System.Action captured = () => System.GC.KeepAlive(x); " + local +
            "attack(captured, " + group + "); return x; } }";
        var compilation = TestCompilation.CreateExact("MethodGroupClosureReviewProbe", [("Subject.cs", source)]);
        compilation = compilation.WithOptions(compilation.Options.WithOptimizationLevel(
            release ? OptimizationLevel.Release : OptimizationLevel.Debug));
        using var image = new MemoryStream();
        Assert.That(compilation.Emit(image).Success, Is.True);
        image.Position = 0;
        var runtime = new AssemblyLoadContext("MethodGroupClosureReviewProbe", isCollectible: true);
        try
        {
            var assembly = runtime.LoadFromStream(image);
            var type = assembly.GetType("C")!;
            var receiver = Activator.CreateInstance(type)!;
            Action<Action, Action> attack = static (captured, _) =>
            {
                var target = captured.Target!;
                var fields = target.GetType().GetFields(System.Reflection.BindingFlags.Instance |
                    System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
                fields.Single(static field => field.FieldType == typeof(int)).SetValue(target, 7);
            };
            var value = type.GetMethod("M")!.Invoke(null, [5, attack, receiver]);
            Assert.That(value, Is.EqualTo(7));
        }
        finally { runtime.Unload(); }
    }
}
