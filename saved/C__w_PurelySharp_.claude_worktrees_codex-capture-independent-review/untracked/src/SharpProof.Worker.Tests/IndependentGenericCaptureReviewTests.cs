using System.Runtime.Loader;
using Microsoft.CodeAnalysis;
using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class IndependentGenericCaptureReviewTests
{
    [TestCase("public static bool M(System.Func<object> value, System.Action<System.Func<object>> hook) { " +
        "Contract.Requires(value != null && hook != null); Contract.Ensures(Contract.Result<bool>()); return Source<object>(value, hook); } " +
        "static bool Source<T>(System.Func<T> value, System.Action<System.Func<T>> hook) where T : class { " +
        "T Local() => value(); System.Func<T> callback = Local; hook(callback); return value != null; }")]
    [TestCase("public static bool M<T>(System.Func<T> value, System.Action<System.Func<T>> hook) where T : class { " +
        "Contract.Requires(value != null && hook != null); Contract.Ensures(Contract.Result<bool>()); return Source<T>(value, hook); } " +
        "static bool Source<T>(System.Func<T> value, System.Action<System.Func<T>> hook) where T : class { " +
        "T Local() => value(); System.Func<T> callback = Local; hook(callback); return value != null; }")]
    [TestCase("public static bool M(System.Func<object> value, System.Action<System.Func<object>> hook) { " +
        "Contract.Requires(value != null && hook != null); Contract.Ensures(Contract.Result<bool>()); return Middle<object>(value, hook); } " +
        "static bool Middle<T>(System.Func<T> value, System.Action<System.Func<T>> hook) where T : class => Source<T>(value, hook); " +
        "static bool Source<T>(System.Func<T> value, System.Action<System.Func<T>> hook) where T : class { " +
        "T Local() => value(); System.Func<T> callback = Local; hook(callback); return value != null; }")]
    public async Task InlinedGenericSourceCallCannotKeepCapturedCellAfterUnknownHook(string member)
    {
        var result = await ResultAsync(member);
        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [Test]
    public async Task SharedFilterFrameCannotKeepCapturedDelegateAfterUnknownHook()
    {
        const string member = "public static bool M(System.Func<object> value, System.Action<System.Func<object>> hook, bool filter) { " +
            "Contract.Requires(value != null && hook != null); Contract.Ensures(Contract.Result<bool>()); " +
            "try { return Source<object>(value, hook); } catch (System.Exception) when (filter) { return true; } } " +
            "static bool Source<T>(System.Func<T> value, System.Action<System.Func<T>> hook) where T : class { " +
            "T Local() => value(); System.Func<T> callback = Local; hook(callback); return value != null; }";
        var result = await ResultAsync(member);
        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [Test]
    public async Task InlinedGenericSourceCallKeepsCellWithoutWritingHook()
    {
        const string member = "public static bool M(System.Func<object> value) { Contract.Requires(value != null); " +
            "Contract.Ensures(Contract.Result<bool>()); return Source<object>(value); } " +
            "static bool Source<T>(System.Func<T> value) where T : class { T Local() => value(); " +
            "System.Func<T> callback = Local; return value != null; }";
        var result = await ResultAsync(member);
        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [Test]
    public async Task CalleeCapturedDelegateCannotKeepItsEntryReferenceAfterHook()
    {
        const string member = "public static System.Func<object> M(System.Func<object> value, System.Action<System.Func<object>> hook) { " +
            "Contract.Requires(value != null && hook != null); " +
            "Contract.Ensures(object.ReferenceEquals(Contract.Result<System.Func<object>>(), Contract.Old(value))); return Source<object>(value, hook); } " +
            "static System.Func<T> Source<T>(System.Func<T> value, System.Action<System.Func<T>> hook) where T : class { " +
            "T Local() => value(); System.Func<T> callback = Local; hook(callback); return value; }";
        var result = await ResultAsync(member);
        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [Test]
    public async Task CallerByValueDelegateRetainsItsEntryReferenceAcrossSourceCall()
    {
        const string member = "public static System.Func<object> M(System.Func<object> value, System.Action<System.Func<object>> hook) { " +
            "Contract.Requires(value != null && hook != null); " +
            "Contract.Ensures(object.ReferenceEquals(Contract.Result<System.Func<object>>(), Contract.Old(value))); Source<object>(value, hook); return value; } " +
            "static System.Func<T> Source<T>(System.Func<T> value, System.Action<System.Func<T>> hook) where T : class { " +
            "T Local() => value(); System.Func<T> callback = Local; hook(callback); return value; }";
        var result = await ResultAsync(member);
        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [Test]
    public async Task MixedOpenDelegateAndScalarCellsCannotSurviveUnknownHook()
    {
        const string member = "public static bool M<T>(System.Func<T> provider, int n, System.Action<System.Func<int>> hook) where T : class { " +
            "Contract.Requires(provider != null && n == 1 && hook != null); Contract.Ensures(Contract.Result<bool>()); " +
            "int Local() { System.GC.KeepAlive(provider); return n; } System.Func<int> callback = Local; " +
            "hook(callback); return provider != null && n == 1; }";
        var result = await ResultAsync(member);
        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [Test]
    public async Task MixedOpenDelegateAndScalarCellsSurviveWithoutWritingHook()
    {
        const string member = "public static bool M<T>(System.Func<T> provider, int n) where T : class { " +
            "Contract.Requires(provider != null && n == 1); Contract.Ensures(Contract.Result<bool>()); " +
            "int Local() { System.GC.KeepAlive(provider); return n; } System.Func<int> callback = Local; " +
            "return provider != null && n == 1; }";
        var result = await ResultAsync(member);
        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [Test]
    public async Task CapturedDelegateVariancePreservesTheReference()
    {
        const string member = "public static bool M(System.Func<Box> value) { Contract.Ensures(Contract.Result<bool>()); " +
            "Box Local() => value(); System.Func<Box> callback = Local; System.Func<object> wider = callback; " +
            "return object.ReferenceEquals(callback, wider); }";
        var result = await ResultAsync(member, "public sealed class Box { }");
        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [Test]
    public async Task CapturedVariantDelegateArrayStoreCannotProveNoThrow()
    {
        const string member = "[DoesNotThrow] public static void M(System.Func<object>[] values, System.Func<Box> value) { " +
            "Contract.Requires(values != null && values.Length > 0 && value != null); Box Local() => value(); " +
            "System.Func<Box> callback = Local; System.Func<object> wider = callback; values[0] = wider; }";
        var result = await ResultAsync(member, "public sealed class Box { }");
        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase(false)]
    [TestCase(true)]
    public void CapturedVariantDelegateArrayStoreCanThrowAtRuntime(bool release)
    {
        const string source = "public sealed class Box { } public sealed class Other { } public static class C { " +
            "public static bool Probe() { System.Func<Box> value = () => new Box(); Box Local() => value(); " +
            "System.Func<Box> callback = Local; System.Func<object> wider = callback; " +
            "System.Func<Other>[] narrow = new System.Func<Other>[1]; System.Func<object>[] values = narrow; " +
            "try { values[0] = wider; return false; } catch (System.ArrayTypeMismatchException) { return true; } } }";
        var compilation = TestCompilation.CreateExact("CapturedDelegateVarianceArrayOracle", [("Subject.cs", source)]);
        compilation = compilation.WithOptions(compilation.Options.WithOptimizationLevel(
            release ? OptimizationLevel.Release : OptimizationLevel.Debug));
        using var image = new MemoryStream();
        Assert.That(compilation.Emit(image).Success, Is.True);
        image.Position = 0;
        var runtime = new AssemblyLoadContext("CapturedDelegateVarianceArrayOracle", isCollectible: true);
        try
        {
            var probe = runtime.LoadFromStream(image).GetType("C")!.GetMethod("Probe")!.CreateDelegate<Func<bool>>();
            Assert.That(probe(), Is.True);
        }
        finally { runtime.Unload(); }
    }

    private static async Task<WorkerClaimResult> ResultAsync(string member, string additionalSource = "")
    {
        ArgumentNullException.ThrowIfNull(member);
        ArgumentNullException.ThrowIfNull(additionalSource);
        using var project = new ShadowTestProject("using SharpProof.Attributes; " + additionalSource + " public static class C { " + member + " }");
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));
        var claim = response.Manifest.Claims.Single(static claim => claim.CallableId.Contains("C.M", StringComparison.Ordinal) &&
            claim.Kind is WorkerClaimKind.Postcondition or WorkerClaimKind.Effect);
        return response.ClaimResults.Single(result => result.ClaimId == claim.ClaimId);
    }
}
