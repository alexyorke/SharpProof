using System.Runtime.Loader;
using Microsoft.CodeAnalysis;
using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class AnonymousStaticLocalStringAliasTests
{
    [Test]
    public async Task UnknownCallerCannotPreserveAnAmbientStringContentFact()
    {
        const string source =
            "using SharpProof.Attributes; public static class C { public static string M(string n,System.Action<System.Action> hook) { "
            + "Contract.Requires(n==\"aaaa\"); Contract.Ensures(Contract.Result<string>()==\"aaaa\"); "
            + "System.Action callback=()=>{static void Local(){} Local();}; hook(callback); return n; } }";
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

    [TestCase(false)]
    [TestCase(true)]
    public void CallerCanChangeTheAmbientString(bool release)
    {
        const string source =
            "using System; public static class C { public static string M(string n,Action<Action> hook) { "
            + "Action callback=()=>{static void Local(){} Local();}; hook(callback); return n; } } public static class Driver { "
            + "public static string Run() { string input=new string('a',4); Action<Action> hook=_=>{ "
            + "ref char first=ref System.Runtime.InteropServices.MemoryMarshal.GetReference(input.AsSpan());first='X';}; return C.M(input,hook); } }";
        var compilation = TestCompilation.CreateExact("StaticLocalStringAliasOracle", [("Subject.cs", source)]);
        compilation = compilation.WithOptions(
            compilation.Options.WithOptimizationLevel(release ? OptimizationLevel.Release : OptimizationLevel.Debug)
        );
        using var image = new MemoryStream();

        Assert.That(compilation.Emit(image).Success, Is.True);
        image.Position = 0;
        var runtime = new AssemblyLoadContext("StaticLocalStringAliasOracle", isCollectible: true);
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
