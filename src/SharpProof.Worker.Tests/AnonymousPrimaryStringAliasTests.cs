using System.Runtime.Loader;
using Microsoft.CodeAnalysis;
using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class AnonymousPrimaryStringAliasTests
{
    [TestCase(false)]
    [TestCase(true)]
    public async Task UnknownCallCannotPreserveReceiverAliasedStringContents(bool primary)
    {
        var declaration = primary
            ? "public sealed class C(string value) { "
            : "public sealed class C { private readonly string value; public C(string value) { this.value=value; } ";
        var source =
            "using SharpProof.Attributes; "
            + declaration
            + "public string M(string n, System.Action<System.Action> hook) { "
            + "Contract.Requires(n==\"aaaa\"); Contract.Ensures(Contract.Result<string>()==\"aaaa\"); "
            + "System.Action callback=()=>System.GC.KeepAlive(value); hook(callback); return n; } }";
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
    public void UnknownCallCanChangeAReceiverAliasedString(bool primary, bool release)
    {
        var declaration = primary
            ? "public sealed class C(string value) { "
            : "public sealed class C { private readonly string value; public C(string value) { this.value=value; } ";
        var source =
            "using System; "
            + declaration
            + "public string M(string n, Action<Action> hook) { "
            + "Action callback=()=>GC.KeepAlive(value); hook(callback); return n; } } public static class Driver { "
            + "public static string Run() { string input=new string('a',4); return new C(input).M(input,Mutate); } "
            + "static void Mutate(Action callback) { var target=callback.Target!; var field=System.Array.Find(target.GetType().GetFields("
            + "System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.Public|System.Reflection.BindingFlags.NonPublic),f=>f.FieldType==typeof(string))!; "
            + "var value=(string)field.GetValue(target)!; ref char first=ref System.Runtime.InteropServices.MemoryMarshal.GetReference(value.AsSpan()); first='X'; } }";
        var compilation = TestCompilation.CreateExact("PrimaryStringAliasOracle", [("Subject.cs", source)]);
        compilation = compilation.WithOptions(
            compilation.Options.WithOptimizationLevel(release ? OptimizationLevel.Release : OptimizationLevel.Debug)
        );
        using var image = new MemoryStream();

        Assert.That(compilation.Emit(image).Success, Is.True);
        image.Position = 0;
        var runtime = new AssemblyLoadContext("PrimaryStringAliasOracle", isCollectible: true);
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
