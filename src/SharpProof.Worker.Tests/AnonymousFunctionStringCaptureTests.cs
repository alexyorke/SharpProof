using System.Runtime.Loader;
using Microsoft.CodeAnalysis;
using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class AnonymousFunctionStringCaptureTests
{
    [TestCase("length", true)]
    [TestCase("text.Length", false)]
    public async Task AStringCallbackPreservesOnlyTheEarlierLength(string returned, bool proven)
    {
        var result = await ResultForSourceAsync(
            "using SharpProof.Attributes; public static class C { public static int M() { "
                + "Contract.Ensures(Contract.Result<int>() == 5); string text = \"ready\"; "
                + "System.Action change = () => text = \"changed\"; int length = text.Length; change(); return "
                + returned + "; } }"
        );
        Assert.That(result.Outcome == WorkerClaimOutcome.Proven, Is.EqualTo(proven), result.Reason.ToString());
    }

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

    [TestCase(">= 0", true)]
    [TestCase("> 0", false)]
    public async Task LoopInitializerStringCanChangeAtAnEscapedCallback(string comparison, bool proven)
    {
        var result = await ResultForSourceAsync(
            "using SharpProof.Attributes; public static class C { public static int M(string n, System.Action<System.Func<int>> sink) { "
            + "Contract.Requires(n != null && n.Length > 0); Contract.Ensures(Contract.Result<int>() " + comparison + "); "
            + "for (string label = n; label != null;) { int length = label.Length; sink(() => label.Length); "
            + "return label == null ? 0 : length; } return 0; } }"
        );

        Assert.That(result.Outcome == WorkerClaimOutcome.Proven, Is.EqualTo(proven), result.Reason + " " + result.Diagnostic);
        Assert.That(result.Reason, Is.Not.EqualTo(WorkerClaimReason.UnsupportedBody), result.Diagnostic?.ToString());
    }

    [TestCase("() => n = null")]
    [TestCase("() => System.GC.KeepAlive(n)")]
    public async Task APostconditionReadsTheCurrentStringEvenWhenItPrecedesTheCallbackInSource(string callback)
    {
        var result = await ResultAsync(
            "Contract.Requires(n != null); Contract.Ensures(n != null); hook(" + callback + "); return null;"
        );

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

    [TestCase("if (n == \"before\") hook(() => System.GC.KeepAlive(n)); else n = \"before\"; return n;")]
    [TestCase("if (n == \"before\") hook(() => System.GC.KeepAlive(n)); else n = \"before\"; return copy;")]
    public async Task ACallbackInTheCapturingBranchCanChangeTheStringAndItsCopies(string body)
    {
        ArgumentNullException.ThrowIfNull(body);
        var result = await ResultAsync(
            "Contract.Requires(n == \"before\"); Contract.Ensures(Contract.Result<string>() == \"before\"); string copy = n; " + body
        );

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [Test]
    public async Task OwnerWriteAfterCallbackDoesNotProveTheWrittenContent()
    {
        const string body =
            "Contract.Ensures(Contract.Result<string>() == \"after\"); string x=\"before\"; "
            + "System.Action callback=()=>{static void Local(){} Local(); System.GC.KeepAlive(x);}; hook(callback); x=\"after\"; return x;";
        var result = await ResultAsync(body);

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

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

    [Test]
    public async Task OwnerWriteAndEntrySnapshotRemainDistinct()
    {
        const string body =
            "Contract.Requires(n==\"before\"); Contract.Ensures(Contract.Result<string>() == Contract.Old(n)); "
            + "System.Action callback=()=>{static void Local(){} Local(); System.GC.KeepAlive(n);}; hook(callback); n=\"before\"; return n;";
        var result = await ResultAsync(body);

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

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
    public async Task CallerCopiesOfAStringExposedByTheCalleeMayAlsoChange()
    {
        const string source =
            "using SharpProof.Attributes; public static class C { public static string M(string n, System.Action<System.Action> hook) { "
            + "Contract.Requires(n == \"aaaa\"); Contract.Ensures(Contract.Result<string>() == \"aaaa\"); string copy=n; "
            + "Helper(n,hook); return copy; } static void Helper(string captured, System.Action<System.Action> hook) { "
            + "hook(() => System.GC.KeepAlive(captured)); } }";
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

    [TestCase(">= 0", true)]
    [TestCase("> 0", false)]
    public async Task ByRefOwnerForgetsCapturedStringAfterCallback(string comparison, bool proven)
    {
        var result = await ResultForSourceAsync(
            "using SharpProof.Attributes; public static class C { public static int M(string n, System.Action<System.Func<int>> sink) { "
                + "Contract.Requires(n != null && n.Length > 0); Contract.Ensures(Contract.Result<int>() " + comparison + "); "
                + "int flag = 0; return Helper(n, sink, in flag); } "
                + "static int Helper(string s, System.Action<System.Func<int>> sink, in int flag) { "
                + "int fallback = flag; int length = s.Length; System.Func<int> f = () => s.Length; sink(f); return s == null ? fallback : length; } }"
        );
        Assert.That(result.Outcome == WorkerClaimOutcome.Proven, Is.EqualTo(proven), result.Reason + " " + result.Diagnostic);
        Assert.That(result.Reason, Is.Not.EqualTo(WorkerClaimReason.UnsupportedBody), result.Diagnostic?.ToString());
    }

    [Test]
    public async Task CallerCopySurvivingRefStringCalleeIsNotProven()
    {
        var result = await ResultForSourceAsync(
            "using SharpProof.Attributes; public static class C { public static string M(string n, System.Action<System.Action> hook) { "
                + "Contract.Requires(n == \"before\"); Contract.Ensures(Contract.Result<string>() == \"before\"); "
                + "string copy = n; Helper(n, ref n, hook); return copy; } "
                + "static void Helper(string captured, ref string alias, System.Action<System.Action> hook) { "
                + "hook(() => System.GC.KeepAlive(captured)); } }"
        );
        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase(">= 0", true)]
    [TestCase("> 0", false)]
    public async Task LocalStringSplitAcrossBranchesForgetsOnlyTheCapturingBranch(string comparison, bool proven)
    {
        var result = await ResultForSourceAsync(
            "using SharpProof.Attributes; public static class C { public static int M(string n, bool pick, System.Action<System.Func<string>> hook) { "
                + "Contract.Requires(n != null && n.Length > 0); Contract.Ensures(Contract.Result<int>() " + comparison + "); "
                + "string word = n; int length = word.Length; if (pick) hook(() => word); else word = \"other\"; "
                + "return word == null ? 0 : length; } }"
        );
        Assert.That(result.Outcome == WorkerClaimOutcome.Proven, Is.EqualTo(proven), result.Reason + " " + result.Diagnostic);
        Assert.That(result.Reason, Is.Not.EqualTo(WorkerClaimReason.UnsupportedBody), result.Diagnostic?.ToString());
    }

    [TestCase(">= 0", true)]
    [TestCase("> 0", false)]
    public async Task IndexerGetterForgetsCapturedStringAfterCallback(string comparison, bool proven)
    {
        var result = await ResultForSourceAsync(
            "using SharpProof.Attributes; public sealed class Box { "
                + "public int this[string s, System.Action<System.Func<int>> sink] { get { "
                + "int length = s.Length; System.Func<int> f = () => s.Length; sink(f); return s == null ? 0 : length; } } } "
                + "public static class C { public static int M(Box box, string n, System.Action<System.Func<int>> sink) { "
                + "Contract.Requires(box != null && n != null && n.Length > 0); Contract.Ensures(Contract.Result<int>() " + comparison + "); "
                + "return box[n, sink]; } }"
        );
        Assert.That(result.Outcome == WorkerClaimOutcome.Proven, Is.EqualTo(proven), result.Reason + " " + result.Diagnostic);
        Assert.That(result.Reason, Is.Not.EqualTo(WorkerClaimReason.UnsupportedBody), result.Diagnostic?.ToString());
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
