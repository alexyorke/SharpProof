using System.Runtime.Loader;
using Microsoft.CodeAnalysis;
using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class AnonymousFunctionReflectionTests
{
    [Test]
    public async Task OmittedLambdaDoesNotCreateANestedLocalFrame()
    {
        const string source =
            "using SharpProof.Attributes; public static class C { "
            + "[System.Diagnostics.Conditional(\"ABSENT\")] static void Sink(System.Action a) { } "
            + "[ZeroAllocations] public static void M(int n) { Sink(() => { void Local() { System.GC.KeepAlive(n); } Local(); }); } }";
        using var project = await ShadowTestProject.CreateAsync(source);
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);

        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));

        var claim = response.Manifest.Claims.Single(static claim =>
            claim.CallableId.Contains("C.M", StringComparison.Ordinal) && claim.Kind == WorkerClaimKind.Effect
        );
        var result = response.ClaimResults.Single(result => result.ClaimId == claim.ClaimId);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [Test]
    public async Task UnreachedNestedLocalCaptureCannotProveNoAllocation()
    {
        const string source =
            "using SharpProof.Attributes; public static class C { [ZeroAllocations] public static int M(int n) { "
            + "if (n != n) { System.Action a = () => { void Local() { System.GC.KeepAlive(n); } Local(); }; System.GC.KeepAlive(a); } return n; } }";
        using var project = await ShadowTestProject.CreateAsync(source);
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);

        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));

        var claim = response.Manifest.Claims.Single(static claim =>
            claim.CallableId.Contains("C.M", StringComparison.Ordinal) && claim.Kind == WorkerClaimKind.Effect
        );
        var result = response.ClaimResults.Single(result => result.ClaimId == claim.ClaimId);

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase(false)]
    [TestCase(true)]
    public void ObserveUnreachedNestedLocalCaptureAllocation(bool release)
    {
        const string source =
            "public static class Subject { public static int M(int n) { "
            + "if (n != n) { System.Action a = () => { void Local() { System.GC.KeepAlive(n); } Local(); }; System.GC.KeepAlive(a); } return n; } }";
        var compilation = TestCompilation.CreateExact("NestedLocalFrameOracle", [("Subject.cs", source)]);
        compilation = compilation.WithOptions(
            compilation.Options.WithOptimizationLevel(release ? OptimizationLevel.Release : OptimizationLevel.Debug)
        );
        using var image = new MemoryStream();

        Assert.That(compilation.Emit(image).Success, Is.True);
        image.Position = 0;
        var runtime = new AssemblyLoadContext("NestedLocalFrameOracle", isCollectible: true);
        try
        {
            var method = runtime.LoadFromStream(image).GetType("Subject")!.GetMethod("M")!;
            var call = method.CreateDelegate<Func<int, int>>();
            for (var index = 0; index < 50; index++)
            {
                _ = call(index);
            }
            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var index = 0; index < 1000; index++)
            {
                _ = call(index);
            }
            var bytes = GC.GetAllocatedBytesForCurrentThread() - before;
            TestContext.Progress.WriteLine($"Nested local: release={release}, allocated bytes={bytes}");
            Assert.That(call(123), Is.EqualTo(123));
        }
        finally
        {
            runtime.Unload();
        }
    }

    [Test]
    public async Task UnreachedLambdaCallingAnOwnerLocalCannotProveNoAllocation()
    {
        const string source =
            "using SharpProof.Attributes; public static class C { [ZeroAllocations] public static int M(int n) { "
            + "void Local() { System.GC.KeepAlive(n); } if (n != n) { System.Action a = () => Local(); } return n; } }";
        using var project = await ShadowTestProject.CreateAsync(source);
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);

        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));

        var claim = response.Manifest.Claims.Single(static claim =>
            claim.CallableId.Contains("C.M", StringComparison.Ordinal) && claim.Kind == WorkerClaimKind.Effect
        );
        var result = response.ClaimResults.Single(result => result.ClaimId == claim.ClaimId);

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase(false)]
    [TestCase(true)]
    public void ObserveUnreachedLambdaCallingAnOwnerLocalAllocation(bool release)
    {
        const string source =
            "public static class Subject { public static int M(int n) { "
            + "void Local() { System.GC.KeepAlive(n); } if (n != n) { System.Action a = () => Local(); } return n; } }";
        var compilation = TestCompilation.CreateExact("OwnerLocalFrameOracle", [("Subject.cs", source)]);
        compilation = compilation.WithOptions(
            compilation.Options.WithOptimizationLevel(release ? OptimizationLevel.Release : OptimizationLevel.Debug)
        );
        using var image = new MemoryStream();

        Assert.That(compilation.Emit(image).Success, Is.True);
        image.Position = 0;
        var runtime = new AssemblyLoadContext("OwnerLocalFrameOracle", isCollectible: true);
        try
        {
            var method = runtime.LoadFromStream(image).GetType("Subject")!.GetMethod("M")!;
            var call = method.CreateDelegate<Func<int, int>>();
            for (var index = 0; index < 50; index++)
            {
                _ = call(index);
            }
            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var index = 0; index < 1000; index++)
            {
                _ = call(index);
            }
            var bytes = GC.GetAllocatedBytesForCurrentThread() - before;
            TestContext.Progress.WriteLine($"Owner local: release={release}, allocated bytes={bytes}");
            Assert.That(call(123), Is.EqualTo(123));
        }
        finally
        {
            runtime.Unload();
        }
    }

    [TestCase(false, false)]
    [TestCase(false, true)]
    [TestCase(true, false)]
    [TestCase(true, true)]
    public async Task UnknownCallCannotPreserveAReflectivelyMutableCapture(bool primary, bool sibling)
    {
        var callback = primary ? "() => System.GC.KeepAlive(value)" : "() => { static void Local() { } Local(); }";
        var direct = primary
            ? "() => System.GC.KeepAlive(x + value)"
            : "() => { static void Local() { } Local(); System.GC.KeepAlive(x); }";
        var body = sibling
            ? "System.Action first = () => System.GC.KeepAlive(x); System.Action second = " + callback + "; hook(first, second); "
            : "System.Action first = " + direct + "; hook(first); ";
        var hook = sibling ? "System.Action<System.Action, System.Action>" : "System.Action<System.Action>";
        var source =
            (primary ? "public sealed class C(int value) { public int M(" : "public static class C { public static int M(")
            + hook
            + " hook) { Contract.Ensures(Contract.Result<int>() == 5); int x = 5; "
            + body
            + "return x; } }";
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

    [TestCase(false, false, false)]
    [TestCase(false, false, true)]
    [TestCase(false, true, false)]
    [TestCase(false, true, true)]
    [TestCase(true, false, false)]
    [TestCase(true, false, true)]
    [TestCase(true, true, false)]
    [TestCase(true, true, true)]
    public void ReflectionCanChangeTheCapturedLocal(bool primary, bool sibling, bool release)
    {
        var callback = primary ? "() => System.GC.KeepAlive(value)" : "() => { static void Local() { } Local(); }";
        var direct = primary
            ? "() => System.GC.KeepAlive(x + value)"
            : "() => { static void Local() { } Local(); System.GC.KeepAlive(x); }";
        var body = sibling
            ? "System.Action first = () => System.GC.KeepAlive(x); System.Action second = " + callback + "; hook(first, second); "
            : "System.Action first = " + direct + "; hook(first); ";
        var hook = sibling ? "System.Action<System.Action, System.Action>" : "System.Action<System.Action>";
        var method =
            (primary ? "public sealed class C(int value) { public int M(" : "public static class C { public static int M(")
            + hook
            + " hook) { int x = 5; "
            + body
            + "return x; } } ";
        var call = primary ? "new C(1).M(Mutate)" : "C.M(Mutate)";
        var parameter = sibling ? "System.Action callback, System.Action unused" : "System.Action callback";
        var source =
            method
            + "public static class Driver { public static int Run() => "
            + call
            + "; static void Mutate("
            + parameter
            + ") { var target = callback.Target!; "
            + "var field = target.GetType().GetField(\"x\", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic)!; "
            + "field.SetValue(target, 7); } }";
        var compilation = TestCompilation.CreateExact("LambdaReflectionSoundnessProbe", [("Subject.cs", source)]);
        compilation = compilation.WithOptions(
            compilation.Options.WithOptimizationLevel(release ? OptimizationLevel.Release : OptimizationLevel.Debug)
        );
        using var image = new MemoryStream();

        Assert.That(compilation.Emit(image).Success, Is.True);
        image.Position = 0;
        var runtime = new AssemblyLoadContext("LambdaReflectionSoundnessProbe", isCollectible: true);
        try
        {
            var run = runtime.LoadFromStream(image).GetType("Driver")!.GetMethod("Run")!;
            Assert.That(run.Invoke(null, null), Is.EqualTo(7));
        }
        finally
        {
            runtime.Unload();
        }
    }
}
