using System.Runtime.Loader;
using Microsoft.CodeAnalysis;
using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class AnonymousFunctionListProvenanceTests
{
    [TestCase(false)]
    [TestCase(true)]
    public async Task CallbackCannotPreserveSpecializedListDispatch(bool newShape)
    {
        var source = "using SharpProof.Attributes; " + Subject(newShape, true);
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

    [TestCase(false, false)]
    [TestCase(false, true)]
    [TestCase(true, false)]
    [TestCase(true, true)]
    public void CallbackCanReplaceTheListWithAnotherImplementation(bool newShape, bool release)
    {
        var compilation = TestCompilation.CreateExact("ListProvenanceOracle", [("Subject.cs", Subject(newShape, false))]);
        compilation = compilation.WithOptions(
            compilation.Options.WithOptimizationLevel(release ? OptimizationLevel.Release : OptimizationLevel.Debug)
        );
        using var image = new MemoryStream();

        Assert.That(compilation.Emit(image).Success, Is.True);
        image.Position = 0;
        var runtime = new AssemblyLoadContext("ListProvenanceOracle", isCollectible: true);
        try
        {
            var run = runtime.LoadFromStream(image).GetType("Driver")!.GetMethod("Run")!;
            Assert.That(run.Invoke(null, null), Is.EqualTo(-1));
        }
        finally
        {
            runtime.Unload();
        }
    }

    private static string Subject(bool newShape, bool contract)
    {
        var callback = newShape
            ? "() => { static void Local() { } Local(); System.GC.KeepAlive(items); }"
            : "() => System.GC.KeepAlive(items)";
        return "public static class C { public static int M(System.Action<System.Action> hook) { "
            + (contract ? "Contract.Ensures(Contract.Result<int>() >= 0); " : "")
            + "return Helper(new System.Collections.Generic.List<int>(), hook); } "
            + "static int Helper(System.Collections.Generic.ICollection<int> items, System.Action<System.Action> hook) { "
            + "System.Action callback = "
            + callback
            + "; hook(callback); return items.Count; } } "
            + "public sealed class Bad : System.Collections.Generic.ICollection<int> { public int Count => -1; public bool IsReadOnly => false; "
            + "public void Add(int item) { } public void Clear() { } public bool Contains(int item) => false; "
            + "public void CopyTo(int[] array, int index) { } public bool Remove(int item) => false; "
            + "public System.Collections.Generic.IEnumerator<int> GetEnumerator() => throw new System.NotImplementedException(); "
            + "System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator(); } "
            + "public static class Driver { public static int Run() => C.M(Mutate); static void Mutate(System.Action callback) { var target = callback.Target!; "
            + "var field = target.GetType().GetField(\"items\", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic)!; "
            + "field.SetValue(target, new Bad()); } }";
    }
}
