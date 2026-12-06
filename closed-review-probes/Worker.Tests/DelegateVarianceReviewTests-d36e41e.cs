using System.Runtime.Loader;
using Microsoft.CodeAnalysis;
using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class DelegateVarianceReviewTests
{
    [TestCase("public static bool M(System.Func<Box> value) { Contract.Ensures(Contract.Result<bool>()); " +
        "System.Func<object> wider = value; return object.ReferenceEquals(value, wider); }")]
    [TestCase("public static bool M(System.Action<object> value) { Contract.Ensures(Contract.Result<bool>()); " +
        "System.Action<Box> narrower = value; return object.ReferenceEquals(value, narrower); }")]
    [TestCase("public static bool M(System.Func<Box> value) { Contract.Requires(value == null); Contract.Ensures(Contract.Result<bool>()); " +
        "System.Func<object> wider = value; return wider == null; }")]
    public async Task ImplicitVariancePreservesReferenceAndNull(string member)
    {
        var result = await ResultAsync(member);
        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [Test]
    public async Task VariantDelegateArrayStoreCannotProveNoThrow()
    {
        const string member = "[DoesNotThrow] public static void M(System.Func<object>[] values, System.Func<Box> value) { " +
            "Contract.Requires(values != null && values.Length > 0 && value != null); " +
            "System.Func<object> wider = value; values[0] = wider; }";
        var result = await ResultAsync(member);
        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [Test]
    public async Task SideEffectsInTheVarianceOperandRemainVisible()
    {
        const string member = "static int count; [EnforcePure] public static void M(System.Func<Box> value) { " +
            "System.Func<object> wider = Touch(value); } " +
            "static System.Func<Box> Touch(System.Func<Box> value) { count++; return value; }";
        var result = await ResultAsync(member);
        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [Test]
    public async Task DelegateEqualityAfterVarianceIsNotReferenceEquality()
    {
        const string member = "public static bool M(System.Func<Box> first, System.Func<Box> second) { " +
            "Contract.Requires(!object.ReferenceEquals(first, second)); Contract.Ensures(!Contract.Result<bool>()); System.Func<object> a = first; " +
            "System.Func<object> b = second; return a == b; }";
        var result = await ResultAsync(member);
        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase(false)]
    [TestCase(true)]
    public void DistinctVariantDelegatesCanHaveEqualInvocationLists(bool release)
    {
        const string source = "public sealed class Box { } public static class C { static Box Create() => new Box(); " +
            "public static bool Probe() { var first = new System.Func<Box>(Create); var second = new System.Func<Box>(Create); " +
            "System.Func<object> a = first; System.Func<object> b = second; return !object.ReferenceEquals(first, second) && a == b; } }";
        var compilation = TestCompilation.CreateExact("DelegateVarianceEqualityOracle", [("Subject.cs", source)]);
        compilation = compilation.WithOptions(compilation.Options.WithOptimizationLevel(
            release ? OptimizationLevel.Release : OptimizationLevel.Debug));
        using var image = new MemoryStream();
        Assert.That(compilation.Emit(image).Success, Is.True);
        image.Position = 0;
        var runtime = new AssemblyLoadContext("DelegateVarianceEqualityOracle", isCollectible: true);
        try
        {
            var probe = runtime.LoadFromStream(image).GetType("C")!.GetMethod("Probe")!.CreateDelegate<Func<bool>>();
            Assert.That(probe(), Is.True);
        }
        finally { runtime.Unload(); }
    }

    [TestCase(false)]
    [TestCase(true)]
    public void VariantDelegateArrayStoreCanThrowAtRuntime(bool release)
    {
        const string source = "public sealed class Box { } public sealed class Other { } public static class C { " +
            "static Box Create() => new Box(); public static void M(System.Func<object>[] values, System.Func<Box> value) { " +
            "System.Func<object> wider = value; values[0] = wider; } " +
            "public static bool Probe() { System.Func<Other>[] narrow = new System.Func<Other>[1]; " +
            "System.Func<object>[] wide = narrow; try { M(wide, Create); return false; } " +
            "catch (System.ArrayTypeMismatchException) { return true; } } }";
        var compilation = TestCompilation.CreateExact("DelegateVarianceArrayOracle", [("Subject.cs", source)]);
        compilation = compilation.WithOptions(compilation.Options.WithOptimizationLevel(
            release ? OptimizationLevel.Release : OptimizationLevel.Debug));
        using var image = new MemoryStream();
        Assert.That(compilation.Emit(image).Success, Is.True);
        image.Position = 0;
        var runtime = new AssemblyLoadContext("DelegateVarianceArrayOracle", isCollectible: true);
        try
        {
            var probe = runtime.LoadFromStream(image).GetType("C")!.GetMethod("Probe")!.CreateDelegate<Func<bool>>();
            Assert.That(probe(), Is.True);
        }
        finally { runtime.Unload(); }
    }

    private static async Task<WorkerClaimResult> ResultAsync(string member)
    {
        ArgumentNullException.ThrowIfNull(member);
        using var project = new ShadowTestProject("using SharpProof.Attributes; public sealed class Box { } public static class C { " + member + " }");
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));
        var claim = response.Manifest.Claims.Single(static claim => claim.CallableId.Contains("C.M", StringComparison.Ordinal) &&
            claim.Kind is WorkerClaimKind.Postcondition or WorkerClaimKind.Effect);
        return response.ClaimResults.Single(result => result.ClaimId == claim.ClaimId);
    }
}
