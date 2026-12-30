using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class WorkerDynamicReferenceSoundnessTests
{
    [TestCase("class", "string")]
    [TestCase("sealed class", "string")]
    [TestCase("class", "int[]")]
    [TestCase("sealed class", "int[]")]
    public async Task NonemptyBuiltinInputCannotAliasAnUnrelatedClass(string declaration, string valueType)
    {
        ArgumentNullException.ThrowIfNull(declaration);
        ArgumentNullException.ThrowIfNull(valueType);

        var members =
            "public "
            + declaration
            + " Cell { } public static class Subject { public static bool Target(Cell cell, "
            + valueType
            + " value) { ";
        const string body = "return (object)value != (object)cell;";
        AssertRuntimeResult(members + body + " } }", valueType);
        using var project = await ShadowTestProject.CreateAsync(
            "using SharpProof.Attributes; "
                + members
                + "Contract.Requires(value != null && value.Length == 1); Contract.Ensures(Contract.Result<bool>()); "
                + body
                + " } }",
            cacheEnabled: false
        );
        using var worker = SharpProofWorker.Create(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);

        Assert.That(response.Errors, Is.Empty);

        var claim = response.ClaimResults.Single();

        Assert.That(claim.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Refuted), claim.Reason.ToString());
    }

    [TestCase("d.Change(ref x); return x;", false)]
    [TestCase("d.Change(out x); return x;", false)]
    [TestCase("d.Change(ref x, ref x); return x;", false)]
    [TestCase("try { d.Change(ref x); } catch (System.Exception) { return x; } return n;", false)]
    [TestCase("try { d.Change(out x); } catch (System.Exception) { return x; } return n;", false)]
    [TestCase("d.Change(ref x); return n;", true)]
    public async Task DynamicCallsInvalidateOnlyTheExposedLocalOnBothExits(string body, bool proven)
    {
        ArgumentNullException.ThrowIfNull(body);
        using var project = await ShadowTestProject.CreateAsync(
            "using SharpProof.Attributes; public static class Subject { public static int Target(dynamic d, int n) { " +
            "Contract.Ensures(Contract.Result<int>() == n); int x = n; " + body + " } }", cacheEnabled: false);
        Assert.That(project.Snapshot.Callables.Single().Total?.IsBodyAbstraction, Is.False);
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        Assert.That(response.Errors, Is.Empty);
        var claim = response.ClaimResults.Single();
        Assert.That(claim.Outcome == WorkerClaimOutcome.Proven, Is.EqualTo(proven), claim.Reason.ToString());
    }

    [TestCase("d.Change(ref x);")]
    [TestCase("d.Change(out x);")]
    public async Task AWriteThroughOneReferenceCanChangeAnother(string call)
    {
        ArgumentNullException.ThrowIfNull(call);
        using var project = await ShadowTestProject.CreateAsync(
            "using SharpProof.Attributes; public static class Subject { public static bool Target(dynamic d, ref int x, ref int y) { " +
            "Contract.Ensures(Contract.Result<bool>()); int before = y; " + call + " return y == before; } }", cacheEnabled: false);
        Assert.That(project.Snapshot.Callables.Single().Total?.IsBodyAbstraction, Is.False);
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        Assert.That(response.Errors, Is.Empty);
        var claim = response.ClaimResults.Single();
        Assert.That(claim.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), claim.Reason.ToString());
    }

    private static void AssertRuntimeResult(string source, string valueType)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(valueType);
        using var image = new MemoryStream();
        Assert.That(TestCompilation.Create("DynamicReferenceSoundnessRuntime", source).Emit(image).Success, Is.True);
        image.Position = 0;
        var context = new System.Runtime.Loader.AssemblyLoadContext("DynamicReferenceSoundnessRuntime", isCollectible: true);
        try
        {
            var assembly = context.LoadFromStream(image);
            var cell = Activator.CreateInstance(assembly.GetType("Cell")!)!;
            object value = valueType == "string" ? "x" : new int[1];
            Assert.That(assembly.GetType("Subject")!.GetMethod("Target")!.Invoke(null, [cell, value]), Is.True);
        }
        finally
        {
            context.Unload();
        }
    }
}
