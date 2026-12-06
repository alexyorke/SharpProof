using System.Runtime.Loader;
using Microsoft.CodeAnalysis;
using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class AnonymousReferenceIndependentReviewTests
{
    [TestCase(false)]
    [TestCase(true)]
    public async Task CapturedParameterCanChangeWhileOldRemainsAnEntrySnapshot(bool restore)
    {
        var source = "using SharpProof.Attributes; public static class C { " +
            "public static object M(object value, System.Action<System.Action> hook) { " +
            "Contract.Ensures(Contract.Result<object>() == Contract.Old(value)); " +
            "object original = value; System.Action callback = () => System.GC.KeepAlive(value); " +
            "hook(callback); " + (restore ? "value = original; " : "") + "return value; } }";
        var result = await ResultAsync(source);
        Assert.That(result.Outcome == WorkerClaimOutcome.Proven, Is.EqualTo(restore), result.Reason.ToString());
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task ArgumentEvaluatedBeforeCallbackKeepsItsValue(bool captureBeforeCallback)
    {
        var expression = captureBeforeCallback ? "First(x, Touch(hook, callback))" : "Second(Touch(hook, callback), x)";
        var source = "using SharpProof.Attributes; public static class C { " +
            "public static object M(object expected, System.Action<System.Action> hook) { " +
            "Contract.Ensures(Contract.Result<object>() == expected); object x = expected; " +
            "System.Action callback = () => System.GC.KeepAlive(x); return " + expression + "; } " +
            "static int Touch(System.Action<System.Action> hook, System.Action callback) { hook(callback); return 0; } " +
            "static object First(object value, int ignored) => value; " +
            "static object Second(int ignored, object value) => value; }";
        var result = await ResultAsync(source);
        Assert.That(result.Outcome == WorkerClaimOutcome.Proven, Is.EqualTo(captureBeforeCallback), result.Reason.ToString());
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task CallerFilterReadsTheCapturedOwnerCellAfterCallbackThrows(bool returnCurrent)
    {
        var result = await ResultAsync("using SharpProof.Attributes; " + FilterSubject(true, returnCurrent));
        Assert.That(result.Outcome == WorkerClaimOutcome.Proven, Is.EqualTo(!returnCurrent), result.Reason.ToString());
    }

    [TestCase(false)]
    [TestCase(true)]
    public void ThrowingCallbackCanChangeTheCellReadByAFilter(bool release)
    {
        var compilation = TestCompilation.CreateExact("CapturedFilterOracle", [("Subject.cs", FilterSubject(false, true))]);
        compilation = compilation.WithOptions(compilation.Options.WithOptimizationLevel(release ? OptimizationLevel.Release : OptimizationLevel.Debug));
        using var image = new MemoryStream();
        Assert.That(compilation.Emit(image).Success, Is.True);
        image.Position = 0;
        var runtime = new AssemblyLoadContext("CapturedFilterOracle", isCollectible: true);
        try
        {
            var actual = runtime.LoadFromStream(image).GetType("Driver")!.GetMethod("Run")!.Invoke(null, null);
            Assert.That(actual, Is.EqualTo(false));
        }
        finally { runtime.Unload(); }
    }

    [TestCase("array")]
    [TestCase("list")]
    [TestCase("hash-set")]
    [TestCase("dictionary")]
    [TestCase("comparer")]
    [TestCase("nullable-comparer")]
    public async Task SourceCalleeCannotKeepSpecializedReferenceAfterCallback(string family)
    {
        ArgumentNullException.ThrowIfNull(family);
        var result = await ResultAsync("using SharpProof.Attributes; " + SourceCallSubject(family, true));
        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase("array", false)]
    [TestCase("array", true)]
    [TestCase("list", false)]
    [TestCase("list", true)]
    [TestCase("hash-set", false)]
    [TestCase("hash-set", true)]
    [TestCase("dictionary", false)]
    [TestCase("dictionary", true)]
    [TestCase("comparer", false)]
    [TestCase("comparer", true)]
    [TestCase("nullable-comparer", false)]
    [TestCase("nullable-comparer", true)]
    public void SourceCalleeReferenceCanBeReplacedByCallback(string family, bool release)
    {
        ArgumentNullException.ThrowIfNull(family);
        var compilation = TestCompilation.CreateExact("SourceCallReferenceOracle", [("Subject.cs", SourceCallSubject(family, false))]);
        compilation = compilation.WithOptions(compilation.Options.WithOptimizationLevel(release ? OptimizationLevel.Release : OptimizationLevel.Debug));
        using var image = new MemoryStream();
        Assert.That(compilation.Emit(image).Success, Is.True);
        image.Position = 0;
        var runtime = new AssemblyLoadContext("SourceCallReferenceOracle", isCollectible: true);
        try
        {
            var actual = runtime.LoadFromStream(image).GetType("Driver")!.GetMethod("Run")!.Invoke(null, null);
            Assert.That(actual, Is.EqualTo(family.Contains("comparer", StringComparison.Ordinal) ? 1 : -1));
        }
        finally { runtime.Unload(); }
    }

    private static string FilterSubject(bool contract, bool returnCurrent)
    {
        return "public static class C { public static object M(object expected, System.Action<System.Action> hook) { " +
            (contract ? "Contract.Ensures(Contract.Result<object>() == expected); " : "") +
            "object x = expected; System.Action callback = () => System.GC.KeepAlive(x); " +
            "try { Helper(); return expected; } catch (System.Exception) when (x != null) { return " +
            (returnCurrent ? "x" : "expected") + "; } catch { return expected; } " +
            "void Helper() { hook(callback); } } } " +
            "public static class Driver { public static bool Run() { var expected = new object(); " +
            "return object.ReferenceEquals(expected, C.M(expected, Mutate)); } " +
            "static void Mutate(System.Action callback) { var target = callback.Target!; " +
            "var field = target.GetType().GetField(\"x\", System.Reflection.BindingFlags.Instance | " +
            "System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic)!; " +
            "field.SetValue(target, new object()); throw new System.InvalidOperationException(); } }";
    }

    private static string SourceCallSubject(string family, bool contract)
    {
        var comparer = family.Contains("comparer", StringComparison.Ordinal);
        var type = family switch
        {
            "dictionary" => "System.Collections.Generic.IDictionary<int,int>",
            "comparer" or "nullable-comparer" => "System.Collections.Generic.Comparer<int>",
            _ => "System.Collections.Generic.ICollection<int>"
        };
        var initial = family switch
        {
            "array" => "new int[1]",
            "list" => "new System.Collections.Generic.List<int>()",
            "hash-set" => "new System.Collections.Generic.HashSet<int>()",
            "dictionary" => "new System.Collections.Generic.Dictionary<int,int>()",
            "nullable-comparer" => "(choose ? null : System.Collections.Generic.Comparer<int>.Default)",
            _ => "System.Collections.Generic.Comparer<int>.Default"
        };
        var expression = comparer ? "items.Compare(1,2)" : "items.Count";
        var replacement = family switch { "dictionary" => "new BadDictionary()", "comparer" or "nullable-comparer" => "new BadComparer()", _ => "new BadCollection()" };
        var ensure = comparer ? "Contract.Ensures(Contract.Result<int>() < 0); " : "Contract.Ensures(Contract.Result<int>() >= 0); ";
        return "public static class C { public static int M(bool choose, System.Action<System.Action> hook) { " + (contract ? ensure : "") +
            "return Helper(" + initial + ", hook); } static int Helper(" + type + " items, System.Action<System.Action> hook) { " +
            (family == "nullable-comparer" ? "items ??= System.Collections.Generic.Comparer<int>.Default; " : "") +
            "System.Action callback = () => System.GC.KeepAlive(items); hook(callback); return " + expression + "; } } " +
            "public sealed class BadCollection : System.Collections.Generic.ICollection<int> { public int Count => -1; public bool IsReadOnly => false; " +
            "public void Add(int value) { } public void Clear() { } public bool Contains(int value) => false; public void CopyTo(int[] array, int index) { } " +
            "public bool Remove(int value) => false; public System.Collections.Generic.IEnumerator<int> GetEnumerator() => throw new System.NotImplementedException(); " +
            "System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator(); } " +
            "public sealed class BadDictionary : System.Collections.Generic.Dictionary<int,int>, " +
            "System.Collections.Generic.ICollection<System.Collections.Generic.KeyValuePair<int,int>> { " +
            "int System.Collections.Generic.ICollection<System.Collections.Generic.KeyValuePair<int,int>>.Count => -1; } " +
            "public sealed class BadComparer : System.Collections.Generic.Comparer<int> { public override int Compare(int x, int y) => 1; } " +
            "public static class Driver { public static int Run() => C.M(false, Mutate); static void Mutate(System.Action callback) { " +
            "var target = callback.Target!; var field = target.GetType().GetField(\"items\", System.Reflection.BindingFlags.Instance | " +
            "System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic)!; field.SetValue(target, " + replacement + "); } }";
    }

    private static async Task<WorkerClaimResult> ResultAsync(string source)
    {
        using var project = new ShadowTestProject(source);
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));
        var claim = response.Manifest.Claims.Single(static claim => claim.CallableId.Contains("C.M", StringComparison.Ordinal) &&
            claim.Kind == WorkerClaimKind.Postcondition);
        return response.ClaimResults.Single(result => result.ClaimId == claim.ClaimId);
    }
}
