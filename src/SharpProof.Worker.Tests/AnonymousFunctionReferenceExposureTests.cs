using System.Runtime.Loader;
using Microsoft.CodeAnalysis;
using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

// Reference-valued captured storage is either never read after the first
// function conversion or forgotten after what may write. These cases check that
// both keep every fact a callback can invalidate out of a proof.
[TestFixture]
public sealed class AnonymousFunctionReferenceExposureTests
{
    // Each body ends after an unknown call that receives a delegate over the
    // frame; the callee can invoke it or replace its fields by reflection.
    [TestCase(
        "var items = new System.Collections.Generic.List<int>(); var copy = items; System.Action a = () => items.Add(1); hook(a); return copy.Count;"
    )]
    [TestCase("var items = new int[1]; var copy = items; System.Action a = () => items[0] = 1; hook(a); return copy[0];")]
    [TestCase("var box = new Box(); var copy = box; System.Action a = () => box.Value = 1; hook(a); return copy.Value;")]
    [TestCase(
        "var box = new Box(); System.Action a = new System.Action(() => System.GC.KeepAlive(box)); var held = a; hook(held); return box.Value;"
    )]
    [TestCase(
        "var box = new Box(); System.Action a = () => System.GC.KeepAlive(box); for (var i = 0; i < 2; i++) { if (box.Value != 0) { return 1; } hook(a); } return 0;"
    )]
    [TestCase("var items = new System.Collections.Generic.List<int>(); System.Action a = () => items.Add(1); hook(a); return items.Count;")]
    [TestCase(
        "var box = new Box(); for (var i = 0; i < 2; i++) { if (box.Value != 0) { return 1; } System.Action a = () => System.GC.KeepAlive(box); hook(a); } return 0;"
    )]
    [TestCase("var box = new Box(); System.Action a = () => System.GC.KeepAlive(box); hook(a); return Read(box);")]
    [TestCase(
        "var box = new Box(); System.Action a = () => System.GC.KeepAlive(box); try { hook(a); } finally { box.Value = box.Value; } return box.Value;"
    )]
    [TestCase("var box = new Box(); System.Func<Box> get = () => box; hook(() => get().Value = 1); return box.Value;")]
    public async Task UnknownCallCanChangeWhatACapturedReferenceShows(string body)
    {
        var result = await ResultAsync(body);

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [Test]
    public void CallbackCanChangeACopiedCapturedListThroughTheDelegate()
    {
        var source =
            Source(
                "var items = new System.Collections.Generic.List<int>(); var copy = items; System.Action a = () => items.Add(1); hook(a); return copy.Count;",
                false
            ) + " public static class Driver { public static int Run() => C.Entry(static callback => callback()); }";
        var compilation = TestCompilation.CreateExact("ReferenceExposureOracle", [("Subject.cs", source)]);
        compilation = compilation.WithOptions(compilation.Options.WithOptimizationLevel(OptimizationLevel.Release));
        using var image = new MemoryStream();

        Assert.That(compilation.Emit(image).Success, Is.True);
        image.Position = 0;
        var runtime = new AssemblyLoadContext("ReferenceExposureOracle", isCollectible: true);
        try
        {
            var run = runtime.LoadFromStream(image).GetType("Driver")!.GetMethod("Run")!;
            Assert.That(run.Invoke(null, null), Is.EqualTo(1));
        }
        finally
        {
            runtime.Unload();
        }
    }

    // Reads of the captured reference finish before any delegate exists, so
    // the result does not depend on the frame after the unknown call.
    [TestCase("if (f == null) { return 0; } System.Action a = () => f(1); hook(a); return 0;")]
    [TestCase(
        "var box = new Box(); box.Value = 0; var read = box.Value; System.Action a = () => System.GC.KeepAlive(box); hook(a); return read;"
    )]
    [TestCase(
        "var box = new Box(); System.Action a = () => System.GC.KeepAlive(box); box.Value = 0; var read = box.Value; hook(a); return read;"
    )]
    public async Task ReadsBeforeExposureRemainUsable(string body)
    {
        var result = await ResultAsync(body);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    private static string Source(string body, bool contract)
    {
        return "public sealed class Box { public int Value; } public static class C { "
            + "static int Read(Box box) => box.Value; "
            + "public static int Entry(System.Action<System.Action> hook) => M(hook, static value => value); "
            + "public static int M(System.Action<System.Action> hook, System.Func<int, int> f) { "
            + (contract ? "Contract.Ensures(Contract.Result<int>() == 0); " : "")
            + body
            + " } }";
    }

    private static async Task<WorkerClaimResult> ResultAsync(string body)
    {
        using var project = await ShadowTestProject.CreateAsync("using SharpProof.Attributes; " + Source(body, true));
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));
        var claim = response.Manifest.Claims.Single(static claim =>
            claim.CallableId.Contains("C.M(", StringComparison.Ordinal) && claim.Kind == WorkerClaimKind.Postcondition
        );
        return response.ClaimResults.Single(result => result.ClaimId == claim.ClaimId);
    }
}
