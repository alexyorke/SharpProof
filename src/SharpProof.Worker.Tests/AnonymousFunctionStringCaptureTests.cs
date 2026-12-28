using System.Runtime.Loader;
using Microsoft.CodeAnalysis;
using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class AnonymousFunctionStringCaptureTests
{
    [TestCase(false, false)]
    [TestCase(false, true)]
    [TestCase(true, false)]
    [TestCase(true, true)]
    public async Task UnknownCallCanReplaceCapturedString(bool newShape, bool branch)
    {
        var callback = newShape ? "() => { static void Local() { } Local(); System.GC.KeepAlive(x); }" : "() => System.GC.KeepAlive(x)";
        var body =
            "string x=\"before\"; System.Action callback="
            + callback
            + "; "
            + (branch ? "if (x==\"before\") { hook(callback); return x; } return \"before\";" : "hook(callback); return x;");
        var result = await ResultAsync("Contract.Ensures(Contract.Result<string>() == \"before\"); " + body);

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [Test]
    public async Task EntrySnapshotSurvivesWhileCurrentStringMayChange()
    {
        const string body =
            "Contract.Requires(n==\"before\"); Contract.Ensures(Contract.Result<string>() == Contract.Old(n)); "
            + "System.Action callback=()=>{static void Local(){} Local(); System.GC.KeepAlive(n);}; hook(callback); return n;";
        var result = await ResultAsync(body);

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    // The callback can mutate the string object that x refers to before the owner rewrites x, and the rewrite replaces
    // only the reference. Literal comparisons are not exempt from the string rule.
    [Test]
    public async Task OwnerWriteAfterCallbackDoesNotProveTheWrittenContent()
    {
        const string body =
            "Contract.Ensures(Contract.Result<string>() == \"after\"); string x=\"before\"; "
            + "System.Action callback=()=>{static void Local(){} Local(); System.GC.KeepAlive(x);}; hook(callback); x=\"after\"; return x;";
        var result = await ResultAsync(body);

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    // The restore variant stays so the write-after-callback path remains exercised by coverage. A rewrite does not
    // restore the literal's contents, so neither variant is proven.
    [TestCase(false)]
    [TestCase(true)]
    public async Task PrimaryConstructorAndStringCaptureShareTheSameSoundnessBoundary(bool restore)
    {
        var source =
            "using SharpProof.Attributes; public sealed class C(int value) { public string M(string n, System.Action<System.Action> hook) { "
            + "Contract.Ensures(Contract.Result<string>() == \"before\"); string x=\"before\"; "
            + "System.Action callback=()=>{System.GC.KeepAlive(value);System.GC.KeepAlive(x);}; hook(callback); "
            + (restore ? "x=\"before\"; " : "")
            + "return x; } }";
        var result = await ResultForSourceAsync(source);

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    // Contract.Old(n) on a string names the entry reference. The caller-supplied hook can mutate that object's
    // contents, so the restored literal need not equal the old value at exit.
    [Test]
    public async Task OwnerWriteAndEntrySnapshotRemainDistinct()
    {
        const string body =
            "Contract.Requires(n==\"before\"); Contract.Ensures(Contract.Result<string>() == Contract.Old(n)); "
            + "System.Action callback=()=>{static void Local(){} Local(); System.GC.KeepAlive(n);}; hook(callback); n=\"before\"; return n;";
        var result = await ResultAsync(body);

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    // The copy and x share one string object, and the callback can mutate that object, so the copy's contents are not
    // stable across the call even though the owner never rewrites either variable.
    [Test]
    public async Task CopiedStringValueIsNotStableAcrossACallbackThatCanMutateIt()
    {
        const string body =
            "Contract.Ensures(Contract.Result<string>() == \"before\"); string x=\"before\"; string copy=x; "
            + "System.Action callback=()=>{static void Local(){} Local(); System.GC.KeepAlive(x);}; hook(callback); return copy;";
        var result = await ResultAsync(body);

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task UnknownCallerCanMutateTheContentsOfAFormerlyCopiedString(bool newShape)
    {
        var callback = newShape ? "()=>{static void Local(){} Local();System.GC.KeepAlive(x);}" : "()=>System.GC.KeepAlive(x)";
        var source =
            "using SharpProof.Attributes; public static class C { public static string M(string n, System.Action<System.Action> hook) { "
            + "Contract.Requires(n == \"aaaa\"); Contract.Ensures(Contract.Result<string>() == \"aaaa\"); string x=n; string copy=x; "
            + "System.Action callback="
            + callback
            + "; hook(callback); return copy; } }";
        var result = await ResultForSourceAsync(source);

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [Test]
    public async Task StringConcatenationUsesTheValueAfterTheCallback()
    {
        const string body =
            "Contract.Ensures(Contract.Result<string>() == \"before-suffix\"); string x=\"before\"; "
            + "System.Action callback=()=>{static void Local(){} Local();System.GC.KeepAlive(x);}; hook(callback); return x+\"-suffix\";";
        var result = await ResultAsync(body);

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [Test]
    public async Task StringLengthAndNullnessCanChangeAfterTheCallback()
    {
        const string source =
            "using SharpProof.Attributes; public static class C { public static int M(string n, System.Action<System.Action> hook) { "
            + "Contract.Ensures(Contract.Result<int>()==4); string x=\"long\"; "
            + "System.Action callback=()=>{static void Local(){} Local();System.GC.KeepAlive(x);}; hook(callback); return x==null ? -1 : x.Length; } }";
        var result = await ResultForSourceAsync(source);

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [Test]
    public async Task ExceptionalContinuationCannotReuseTheCapturedString()
    {
        const string body =
            "Contract.Ensures(Contract.Result<string>() == \"before\"); string x=\"before\"; "
            + "System.Action callback=()=>{static void Local(){} Local();System.GC.KeepAlive(x);}; "
            + "try { hook(callback); } catch (System.Exception) when (n!=null) { return x; } return x;";
        var result = await ResultAsync(body);

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [Test]
    public async Task AsyncContinuationCannotReuseTheCapturedString()
    {
        const string source =
            "using SharpProof.Attributes; public static class C { public static string M(string n, System.Action<System.Action> hook) { "
            + "Contract.Ensures(Contract.Result<string>()==\"before\"); return Helper(hook).GetAwaiter().GetResult(); } "
            + "static async System.Threading.Tasks.Task<string> Helper(System.Action<System.Action> hook) { string x=\"before\"; "
            + "System.Action callback=()=>{static void Local(){} Local();System.GC.KeepAlive(x);}; hook(callback); await System.Threading.Tasks.Task.Yield(); return x; } }";
        var result = await ResultForSourceAsync(source);

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task GenericSourceSpecializationDoesNotPreserveAReplacedString(bool restore)
    {
        var source =
            "using SharpProof.Attributes; public static class C { public static string M(string n, System.Action<System.Action> hook) { "
            + "Contract.Ensures(Contract.Result<string>() == \"before\"); return Helper<int>(hook); } "
            + "static string Helper<T>(System.Action<System.Action> hook) { string x=\"before\"; "
            + "System.Action callback=()=>{static void Local(){} Local(); System.GC.KeepAlive(x);}; hook(callback); "
            + (restore ? "x=\"before\"; " : "")
            + "return x; } }";
        var result = await ResultForSourceAsync(source);

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase(false, false)]
    [TestCase(false, true)]
    [TestCase(true, false)]
    [TestCase(true, true)]
    public async Task SharedFilterFramesInvalidateStringCells(bool nested, bool restore)
    {
        var source =
            "using SharpProof.Attributes; public static class C { public static string M(string n, System.Action<System.Action> hook) { "
            + "Contract.Ensures(Contract.Result<string>() == \"before\"); try { return "
            + (nested ? "Middle(hook)" : "Helper(hook)")
            + "; } catch (System.Exception) when (n!=null) { return \"before\"; } } "
            + (nested ? "static string Middle(System.Action<System.Action> hook)=>Helper(hook); " : "")
            + "static string Helper(System.Action<System.Action> hook) { string x=\"before\"; "
            + "System.Action callback=()=>{static void Local(){} Local();System.GC.KeepAlive(x);}; hook(callback); "
            + (restore ? "x=\"before\"; " : "")
            + "return x; } }";
        var result = await ResultForSourceAsync(source);

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase(false, false)]
    [TestCase(false, true)]
    [TestCase(true, false)]
    [TestCase(true, true)]
    public void ReflectionCanReplaceTheStringWithNullOrAnotherValue(bool replaceWithNull, bool release)
    {
        var replacement = replaceWithNull ? "null" : "\"after\"";
        var source =
            "public static class C { public static string M(System.Action<System.Action> hook) { string x=\"before\"; "
            + "System.Action callback=()=>{static void Local(){} Local();System.GC.KeepAlive(x);}; hook(callback);return x;} } "
            + "public static class Driver { public static string Run()=>C.M(Mutate); static void Mutate(System.Action callback) { var target=callback.Target!; "
            + "var field=target.GetType().GetField(\"x\",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.Public|System.Reflection.BindingFlags.NonPublic)!; "
            + "field.SetValue(target,"
            + replacement
            + "); } }";
        var compilation = TestCompilation.CreateExact("StringClosureOracle", [("Subject.cs", source)]);
        compilation = compilation.WithOptions(
            compilation.Options.WithOptimizationLevel(release ? OptimizationLevel.Release : OptimizationLevel.Debug)
        );
        using var image = new MemoryStream();

        Assert.That(compilation.Emit(image).Success, Is.True);
        image.Position = 0;
        var runtime = new AssemblyLoadContext("StringClosureOracle", isCollectible: true);
        try
        {
            var actual = runtime.LoadFromStream(image).GetType("Driver")!.GetMethod("Run")!.Invoke(null, null);
            Assert.That(actual, Is.EqualTo(replaceWithNull ? null : "after"));
        }
        finally
        {
            runtime.Unload();
        }
    }

    private static Task<WorkerClaimResult> ResultAsync(string body)
    {
        var source =
            "using SharpProof.Attributes; public static class C { public static string M(string n, System.Action<System.Action> hook) { "
            + body
            + " } }";
        return ResultForSourceAsync(source);
    }

    private static async Task<WorkerClaimResult> ResultForSourceAsync(string source)
    {
        using var project = await ShadowTestProject.CreateAsync(source);
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));
        var claim = response.Manifest.Claims.Single(static claim =>
            claim.CallableId.Contains("C.M", StringComparison.Ordinal) && claim.Kind == WorkerClaimKind.Postcondition
        );
        return response.ClaimResults.Single(result => result.ClaimId == claim.ClaimId);
    }
}
