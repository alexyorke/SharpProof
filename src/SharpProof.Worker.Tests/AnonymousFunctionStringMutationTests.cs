using System.Runtime.Loader;
using Microsoft.CodeAnalysis;
using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class AnonymousFunctionStringMutationTests
{
    [TestCase(false)]
    [TestCase(true)]
    public async Task UnknownCallerCannotPreserveAnAliasedStringContentFact(bool newShape)
    {
        var callback = newShape ? "()=>{static void Local(){} Local();System.GC.KeepAlive(x);}" : "()=>System.GC.KeepAlive(x)";
        var source =
            "using SharpProof.Attributes; public static class C { public static string M(string n, System.Action<System.Action> hook) { "
            + "Contract.Requires(n==\"aaaa\"); Contract.Ensures(Contract.Result<string>()==\"aaaa\"); string x=n; string copy=x; "
            + "System.Action callback="
            + callback
            + "; hook(callback); return copy; } }";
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

    [TestCase(false, false, "character")]
    [TestCase(false, true, "character")]
    [TestCase(true, false, "character")]
    [TestCase(true, true, "character")]
    [TestCase(false, false, "span")]
    [TestCase(false, true, "span")]
    [TestCase(true, false, "span")]
    [TestCase(true, true, "span")]
    public void UnknownCallerCanMutateTheAliasedString(bool newShape, bool release, string attack)
    {
        var callback = newShape ? "()=>{static void Local(){} Local();System.GC.KeepAlive(x);}" : "()=>System.GC.KeepAlive(x)";
        var mutation = attack switch
        {
            "character" =>
                "typeof(string).GetField(\"_firstChar\",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic)!.SetValue(value,'X');",
            _ => "ref char first=ref System.Runtime.InteropServices.MemoryMarshal.GetReference(value.AsSpan());first='X';",
        };
        var source =
            "using System; public static class C { public static string M(string n, Action<Action> hook) { string x=n; string copy=x; "
            + "Action callback="
            + callback
            + "; hook(callback); return copy; } } public static class Driver { public static string Run() { "
            + "string input=new string('a',4); return C.M(input,Mutate); } static void Mutate(Action callback) { var target=callback.Target!; "
            + "var field=target.GetType().GetField(\"x\",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.Public|System.Reflection.BindingFlags.NonPublic)!; "
            + "string value=(string)field.GetValue(target)!; "
            + mutation
            + " } }";
        var compilation = TestCompilation.CreateExact("StringMutationOracle", [("Subject.cs", source)]);
        compilation = compilation.WithOptions(
            compilation.Options.WithOptimizationLevel(release ? OptimizationLevel.Release : OptimizationLevel.Debug)
        );
        using var image = new MemoryStream();

        Assert.That(compilation.Emit(image).Success, Is.True);
        image.Position = 0;
        var runtime = new AssemblyLoadContext("StringMutationOracle", isCollectible: true);
        try
        {
            var actual = runtime.LoadFromStream(image).GetType("Driver")!.GetMethod("Run")!.Invoke(null, null);
            Assert.That(actual, Is.EqualTo("Xaaa"));
        }
        finally
        {
            runtime.Unload();
        }
    }
}
