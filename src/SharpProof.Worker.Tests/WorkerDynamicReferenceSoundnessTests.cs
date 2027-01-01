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
    [TestCase("new System.DateTime(d); return n;", true)]
    [TestCase("new System.Guid(d); return n;", true)]
    [TestCase("System.Guid.Parse(d); return n;", true)]
    [TestCase("int.TryParse(d, out x); return n;", true)]
    [TestCase("int.TryParse(d, out x); return x;", false)]
    [TestCase("try { int.TryParse(d, out x); } catch (System.Exception) { return x; } return n;", false)]
    public async Task DynamicCallsInvalidateOnlyTheExposedLocalOnBothExits(string body, bool proven)
    {
        ArgumentNullException.ThrowIfNull(body);
        await CheckExposedLocal("public static int Target(dynamic d, int n)", body, proven);
    }

    [TestCase("ref", "read(d, ref x); return n;", true)]
    [TestCase("ref", "read(d, ref x); return x;", false)]
    [TestCase("out", "read(d, out x); return n;", true)]
    [TestCase("out", "read(d, out x); return x;", false)]
    [TestCase("ref", "try { read(d, ref x); } catch (System.Exception) { return x; } return n;", false)]
    [TestCase("out", "try { read(d, out x); } catch (System.Exception) { return x; } return n;", false)]
    public async Task ADelegateBoundAtRuntimeExposesTheSameStorage(string kind, string body, bool proven)
    {
        ArgumentNullException.ThrowIfNull(kind);
        ArgumentNullException.ThrowIfNull(body);
        await CheckExposedLocal(
            "public delegate void Reader(object data, " + kind + " int cursor); public static int Target(Reader read, dynamic d, int n)",
            body, proven);
    }

    [Test]
    public async Task DynamicConstructionOfAValueCanThrow()
    {
        using var project = await ShadowTestProject.CreateAsync(
            "using SharpProof.Attributes; public static class Subject { " +
            "[DoesNotThrow] public static System.DateTime Target(dynamic ticks) => new System.DateTime(ticks); }"
        );
        Assert.That(project.Snapshot.Callables.Single().Total?.IsBodyAbstraction, Is.False);
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        Assert.That(response.Errors, Is.Empty);
        Assert.That(response.ClaimResults.Single().Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven));
    }

    [Test]
    public async Task DynamicDispatchCannotSkipADeclaredDelegatePrecondition()
    {
        using var project = await ShadowTestProject.CreateAsync("""
            using SharpProof.Attributes;
            public delegate void Reader([NonNull] object data, ref int cursor);
            public static class Subject {
                public static int Target(Reader read, dynamic d, int n) {
                    Contract.Ensures(Contract.Result<int>() == n);
                    int x = n;
                    read(d, ref x);
                    return n;
                }
            }
            """);
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        Assert.That(response.Errors, Is.Empty);
        Assert.That(response.ClaimResults.Single().Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven));
    }

    private static async Task CheckExposedLocal(string declaration, string body, bool proven)
    {
        using var project = await ShadowTestProject.CreateAsync(
            "using SharpProof.Attributes; public static class Subject { " + declaration + " { " +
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
