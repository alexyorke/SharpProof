using System.Runtime.Loader;
using Microsoft.CodeAnalysis;
using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class AnonymousReferenceStorageTests
{
    [TestCase("System.Action callback=()=>System.GC.KeepAlive(x); return x;", true)]
    [TestCase("System.Action callback=()=>System.GC.KeepAlive(x); hook(callback); return x;", false)]
    [TestCase("System.Action callback=()=>System.GC.KeepAlive(x); hook(callback); x=expected; return x;", true)]
    [TestCase("System.Action first=()=>System.GC.KeepAlive(x); System.Action second=()=>{static void Local(){} Local();}; hook(first); return x;", false)]
    public async Task ReferenceCellFactsFollowPossibleWrites(string body, bool expectedProof)
    {
        var source = "using SharpProof.Attributes; public static class C { public static object M(object expected,System.Action<System.Action> hook) { " +
            "Contract.Ensures(Contract.Result<object>()==expected); object x=expected; " + body + " } }";
        var result = await ResultAsync(source);
        Assert.That(result.Outcome == WorkerClaimOutcome.Proven, Is.EqualTo(expectedProof), result.Reason.ToString());
    }

    [TestCase(false, false)]
    [TestCase(false, true)]
    [TestCase(true, false)]
    [TestCase(true, true)]
    public async Task InlinedSharedFiltersForgetReferenceCells(bool nested, bool restore)
    {
        var source = "using SharpProof.Attributes; public static class C { public static object M(object expected,System.Action<System.Action> hook) { " +
            "Contract.Ensures(Contract.Result<object>()==expected); try { return " + (nested ? "Middle(expected,hook)" : "Helper(expected,hook)") +
            "; } catch (System.Exception) when(expected!=null) { return expected; } } " +
            (nested ? "static object Middle(object expected,System.Action<System.Action> hook)=>Helper(expected,hook); " : "") +
            "static object Helper(object expected,System.Action<System.Action> hook) { object x=expected; System.Action callback=()=>System.GC.KeepAlive(x); " +
            "hook(callback); " + (restore ? "x=expected; " : "") + "return x; } }";
        var result = await ResultAsync(source);
        Assert.That(result.Outcome == WorkerClaimOutcome.Proven, Is.EqualTo(restore), result.Reason.ToString());
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task ArrayInterfaceProvenanceCannotSurviveReplacement(bool flowCapture)
    {
        var read = flowCapture ? "(choose ? items : items).Count" : "items.Count";
        var source = "using SharpProof.Attributes; public static class C { public static int M(bool choose,System.Action<System.Action> hook) { " +
            "Contract.Ensures(Contract.Result<int>()>=0); System.Collections.Generic.ICollection<int> items=new int[1]; " +
            "System.Action callback=()=>System.GC.KeepAlive(items); hook(callback); return " + read + "; } }";
        var result = await ResultAsync(source);
        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase("array")]
    [TestCase("list")]
    [TestCase("hash-set")]
    [TestCase("dictionary")]
    [TestCase("comparer")]
    public async Task SpecializedCollectionOrComparerCannotSurviveReplacement(string family)
    {
        var result = await ResultAsync("using SharpProof.Attributes; " + ProvenanceSubject(family, true));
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
    public void UnknownCallerCanReplaceACollectionOrComparer(string family, bool release)
    {
        var compilation = TestCompilation.CreateExact("ReferenceProvenanceOracle", [("Subject.cs", ProvenanceSubject(family, false))]);
        compilation = compilation.WithOptions(compilation.Options.WithOptimizationLevel(release ? OptimizationLevel.Release : OptimizationLevel.Debug));
        using var image = new MemoryStream();
        Assert.That(compilation.Emit(image).Success, Is.True);
        image.Position = 0;
        var runtime = new AssemblyLoadContext("ReferenceProvenanceOracle", isCollectible: true);
        try
        {
            var actual = runtime.LoadFromStream(image).GetType("Driver")!.GetMethod("Run")!.Invoke(null, null);
            Assert.That(actual, Is.EqualTo(family == "comparer" ? 1 : -1));
        }
        finally { runtime.Unload(); }
    }

    private static string ProvenanceSubject(string family, bool contract)
    {
        var type = family switch
        {
            "dictionary" => "System.Collections.Generic.IDictionary<int,int>",
            "comparer" => "System.Collections.Generic.Comparer<int>",
            _ => "System.Collections.Generic.ICollection<int>"
        };
        var initial = family switch
        {
            "array" => "new int[1]",
            "list" => "new System.Collections.Generic.List<int>()",
            "hash-set" => "new System.Collections.Generic.HashSet<int>()",
            "dictionary" => "new System.Collections.Generic.Dictionary<int,int>()",
            _ => "System.Collections.Generic.Comparer<int>.Default"
        };
        var expression = family == "comparer" ? "items.Compare(1,2)" : "items.Count";
        var replacement = family switch { "dictionary" => "new BadDictionary()", "comparer" => "new BadComparer()", _ => "new BadCollection()" };
        var ensure = family == "comparer" ? "Contract.Ensures(Contract.Result<int>()<0); " : "Contract.Ensures(Contract.Result<int>()>=0); ";
        return "public static class C { public static int M(System.Action<System.Action> hook) { " + (contract ? ensure : "") +
            type + " items=" + initial + "; System.Action callback=()=>System.GC.KeepAlive(items); hook(callback); return " + expression + "; } } " +
            "public sealed class BadCollection : System.Collections.Generic.ICollection<int> { public int Count=>-1; public bool IsReadOnly=>false; " +
            "public void Add(int x){} public void Clear(){} public bool Contains(int x)=>false; public void CopyTo(int[] a,int i){} public bool Remove(int x)=>false; " +
            "public System.Collections.Generic.IEnumerator<int> GetEnumerator()=>throw new System.NotImplementedException(); " +
            "System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator()=>GetEnumerator(); } " +
            "public sealed class BadDictionary : System.Collections.Generic.Dictionary<int,int>, System.Collections.Generic.ICollection<System.Collections.Generic.KeyValuePair<int,int>> { " +
            "int System.Collections.Generic.ICollection<System.Collections.Generic.KeyValuePair<int,int>>.Count=>-1; } " +
            "public sealed class BadComparer : System.Collections.Generic.Comparer<int> { public override int Compare(int x,int y)=>1; } " +
            "public static class Driver { public static int Run()=>C.M(Mutate); static void Mutate(System.Action callback) { var target=callback.Target!; " +
            "var field=target.GetType().GetField(\"items\",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.Public|System.Reflection.BindingFlags.NonPublic)!; " +
            "field.SetValue(target," + replacement + "); } }";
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
