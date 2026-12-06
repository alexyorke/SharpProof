using System.Reflection;
using System.Runtime.Loader;
using Microsoft.CodeAnalysis;
using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class InternedStringEntryProbeTests
{
    [Test]
    public async Task MasterAssumesSeparateLiteralLoadsKeepTheSameIdentity()
    {
        var literal = "sp_identity_" + Guid.NewGuid().ToString("N");
        var source = "using SharpProof.Attributes; using System.Runtime.CompilerServices; public static class C { " +
            "[MethodImpl(MethodImplOptions.NoInlining)] static string First() => \"" + literal + "\"; " +
            "[MethodImpl(MethodImplOptions.NoInlining)] static string Second() => \"" + literal + "\"; " +
            "public static bool M(System.Action<string> hook) { Contract.Ensures(Contract.Result<bool>()); " +
            "string first=First(); hook(first); return object.ReferenceEquals(first,Second()); } }";
        using var project = new ShadowTestProject(source);
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));
        var claim = response.Manifest.Claims.Single(static item => item.CallableId.Contains("C.M", StringComparison.Ordinal) &&
            item.Kind == WorkerClaimKind.Postcondition);
        var result = response.ClaimResults.Single(item => item.ClaimId == claim.ClaimId);
        await TestContext.Progress.WriteLineAsync("Literal identity across a call: " + result.Outcome + ", " + result.Reason);
        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven));
    }

    [TestCase(false)]
    [TestCase(true)]
    [NonParallelizable]
    public void AWriteBetweenSeparateLiteralLoadsCanChangeTheirIdentity(bool release)
    {
        var literal = "sp_identity_" + Guid.NewGuid().ToString("N");
        var source = "using System.Runtime.CompilerServices; public static class C { " +
            "[MethodImpl(MethodImplOptions.NoInlining)] static string First() => \"" + literal + "\"; " +
            "[MethodImpl(MethodImplOptions.NoInlining)] static string Second() => \"" + literal + "\"; " +
            "public static bool M(System.Action<string> hook) { string first=First(); hook(first); return object.ReferenceEquals(first,Second()); } }";
        var compilation = TestCompilation.CreateExact("InternedIdentityOracle", [("Subject.cs", source)]);
        compilation = compilation.WithOptions(compilation.Options.WithOptimizationLevel(release ? OptimizationLevel.Release : OptimizationLevel.Debug));
        using var image = new MemoryStream();
        Assert.That(compilation.Emit(image).Success, Is.True);
        image.Position = 0;
        var runtime = new AssemblyLoadContext("InternedIdentityOracle", isCollectible: true);
        string? mutated = null;
        var originalLength = 0;
        var field = typeof(string).GetField("_stringLength", BindingFlags.Instance | BindingFlags.NonPublic)!;
        try
        {
            var subject = runtime.LoadFromStream(image).GetType("C")!;
            var target = subject.GetMethod("M")!.CreateDelegate<Func<Action<string>, bool>>();
            Action<string> hook = value => { mutated = value; originalLength = value.Length; field.SetValue(value, 1); };
            Assert.That(target(hook), Is.False);
        }
        finally
        {
            if (mutated != null)
            { field.SetValue(mutated, originalLength); }
            runtime.Unload();
        }
    }

    [Test]
    public async Task MasterAssumesTheEntryLiteralRetainsItsOriginalLength()
    {
        var literal = "sp_entry_" + Guid.NewGuid().ToString("N");
        var source = "using SharpProof.Attributes; public static class C { public static int M(string value) { " +
            "Contract.Requires(object.ReferenceEquals(value, \"" + literal + "\")); " +
            "Contract.Ensures(Contract.Result<int>()==" + literal.Length.ToString(System.Globalization.CultureInfo.InvariantCulture) + "); return value.Length; } }";
        using var project = new ShadowTestProject(source);
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));
        var claim = response.Manifest.Claims.Single(static item => item.CallableId.Contains("C.M", StringComparison.Ordinal) &&
            item.Kind == WorkerClaimKind.Postcondition);
        var result = response.ClaimResults.Single(item => item.ClaimId == claim.ClaimId);
        await TestContext.Progress.WriteLineAsync("Entry literal assumption: " + result.Outcome + ", " + result.Reason);
        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven));
    }

    [TestCase(false)]
    [TestCase(true)]
    [NonParallelizable]
    public void CorruptingAnInternedLiteralBeforeEntryChangesTheObservedLength(bool release)
    {
        var literal = "sp_entry_" + Guid.NewGuid().ToString("N");
        var source = "public static class C { public static string Literal() => \"" + literal + "\"; " +
            "public static int M(string value) => object.ReferenceEquals(value, \"" + literal + "\") ? value.Length : -1; " +
            "public static bool Folded() => \"" + literal + "\" == \"" + literal + "\"; }";
        var compilation = TestCompilation.CreateExact("InternedEntryOracle", [("Subject.cs", source)]);
        compilation = compilation.WithOptions(compilation.Options.WithOptimizationLevel(release ? OptimizationLevel.Release : OptimizationLevel.Debug));
        using var image = new MemoryStream();
        Assert.That(compilation.Emit(image).Success, Is.True);
        image.Position = 0;
        var runtime = new AssemblyLoadContext("InternedEntryOracle", isCollectible: true);
        string? interned = null;
        FieldInfo? lengthField = null;
        var originalLength = 0;
        try
        {
            var subject = runtime.LoadFromStream(image).GetType("C")!;
            interned = (string)subject.GetMethod("Literal")!.Invoke(null, null)!;
            Assert.That(string.IsInterned(interned), Is.SameAs(interned));
            originalLength = interned.Length;
            var target = subject.GetMethod("M")!.CreateDelegate<Func<string, int>>();
            Assert.That(target(interned), Is.EqualTo(originalLength));
            lengthField = typeof(string).GetField("_stringLength", BindingFlags.Instance | BindingFlags.NonPublic)!;
            lengthField.SetValue(interned, 1);
            Assert.That(target(interned), Is.EqualTo(1));
            Assert.That(subject.GetMethod("Folded")!.Invoke(null, null), Is.EqualTo(true));
        }
        finally
        {
            if (interned != null && lengthField != null)
            { lengthField.SetValue(interned, originalLength); }
            runtime.Unload();
        }
    }
}
