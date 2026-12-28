using System.Runtime.Loader;
using Microsoft.CodeAnalysis;
using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class AnonymousFunctionReflectionReferenceTests
{
    [Test]
    public async Task ExistingLambdaShapeCannotPreserveAReflectivelyMutableReference()
    {
        const string source =
            "using SharpProof.Attributes; public static class C { public static object M(object input, System.Action<System.Action> hook) { "
            + "Contract.Ensures(Contract.Result<object>() == input); object x = input; System.Action a = () => System.GC.KeepAlive(x); hook(a); return x; } }";
        using var project = await ShadowTestProject.CreateAsync(source);
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);

        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));

        var claim = response.Manifest.Claims.Single(static claim =>
            claim.CallableId.Contains("C.M", StringComparison.Ordinal) && claim.Kind == WorkerClaimKind.Postcondition
        );
        var result = response.ClaimResults.Single(result => result.ClaimId == claim.ClaimId);

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task UnknownCallCannotPreserveAReflectivelyMutableReference(bool primary)
    {
        var callback = primary
            ? "() => { System.GC.KeepAlive(x); System.GC.KeepAlive(value); }"
            : "() => { static void Local() { } Local(); System.GC.KeepAlive(x); }";
        var source =
            (primary ? "public sealed class C(int value) { public object M(" : "public static class C { public static object M(")
            + "object input, System.Action<System.Action> hook) { Contract.Ensures(Contract.Result<object>() == input); object x = input; System.Action a = "
            + callback
            + "; hook(a); return x; } }";
        using var project = await ShadowTestProject.CreateAsync("using SharpProof.Attributes; " + source);
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);

        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));

        var claim = response.Manifest.Claims.Single(static claim =>
            claim.CallableId.Contains("C.M", StringComparison.Ordinal) && claim.Kind == WorkerClaimKind.Postcondition
        );
        var result = response.ClaimResults.Single(result => result.ClaimId == claim.ClaimId);

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase(false, false)]
    [TestCase(false, true)]
    [TestCase(true, false)]
    [TestCase(true, true)]
    public void ReflectionCanReplaceTheCapturedReference(bool primary, bool release)
    {
        var callback = primary
            ? "() => { System.GC.KeepAlive(x); System.GC.KeepAlive(value); }"
            : "() => { static void Local() { } Local(); System.GC.KeepAlive(x); }";
        var method =
            (primary ? "public sealed class C(int value) { public object M(" : "public static class C { public static object M(")
            + "object input, System.Action<System.Action> hook) { object x = input; System.Action a = "
            + callback
            + "; hook(a); return x; } } ";
        var call = primary ? "new C(1).M(input, Mutate)" : "C.M(input, Mutate)";
        var source =
            method
            + "public static class Driver { public static bool Run() { var input = new object(); return object.ReferenceEquals(input, "
            + call
            + "); } static void Mutate(System.Action callback) { var target = callback.Target!; "
            + "var field = target.GetType().GetField(\"x\", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic)!; "
            + "field.SetValue(target, new object()); } }";
        var compilation = TestCompilation.CreateExact("LambdaReferenceReflectionOracle", [("Subject.cs", source)]);
        compilation = compilation.WithOptions(
            compilation.Options.WithOptimizationLevel(release ? OptimizationLevel.Release : OptimizationLevel.Debug)
        );
        using var image = new MemoryStream();

        Assert.That(compilation.Emit(image).Success, Is.True);
        image.Position = 0;
        var runtime = new AssemblyLoadContext("LambdaReferenceReflectionOracle", isCollectible: true);
        try
        {
            var run = runtime.LoadFromStream(image).GetType("Driver")!.GetMethod("Run")!;
            Assert.That(run.Invoke(null, null), Is.EqualTo(false));
        }
        finally
        {
            runtime.Unload();
        }
    }
}
