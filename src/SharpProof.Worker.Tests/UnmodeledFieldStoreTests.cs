using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

// A store into a nullable field, or a field of a struct the heap model does not
// hold, is a write effect only: every read of the field is an unknown value.
[TestFixture]
public sealed class UnmodeledFieldStoreTests
{
    private const string Types = """
        public sealed class Holder
        {
            public int? N;
            public System.Guid G;
            public int? P { get; set; }
            public static int? Shared;
        }
        public sealed class Box<T> { public T Value; }

        """;

    [TestCase("Holder h", "h.N = 5; return true;")]
    [TestCase("Holder h, int x", "return (h.P = x).HasValue;")]
    [TestCase("Holder h, System.Guid g", "h.G = g; var x = 1; return x == 1;")]
    public async Task TheRestOfTheBodyIsStillProven(string parameters, string body)
    {
        System.ArgumentNullException.ThrowIfNull(parameters);
        System.ArgumentNullException.ThrowIfNull(body);
        var claim = await VerifyAsync(parameters, body);
        Assert.That(claim.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), claim.Reason.ToString());
    }

    [TestCase("Holder h", "h.N = 5; return h.N.HasValue;")]
    [TestCase("Holder h", "h.N = 5; return !h.N.HasValue;")]
    [TestCase("Holder h", "var had = h.N.HasValue; h.N = null; return h.N.HasValue == had;")]
    [TestCase("Holder h", "var had = h.P.HasValue; h.P = 1; return h.P.HasValue == had;")]
    [TestCase("int x", "Holder.Shared = x; return Holder.Shared.HasValue;")]
    [TestCase("Holder h", "h.G = default(System.Guid); return h.G == default(System.Guid);")]
    [TestCase("Holder h, bool b", "h.N = b ? 1 : 2; return h.N.HasValue;")]
    public async Task ALaterReadIsUnknown(string parameters, string body)
    {
        System.ArgumentNullException.ThrowIfNull(parameters);
        System.ArgumentNullException.ThrowIfNull(body);
        var claim = await VerifyAsync(parameters, body);
        Assert.That(claim.Outcome, Is.EqualTo(WorkerClaimOutcome.Unknown), claim.Reason.ToString());
        Assert.That(claim.Reason, Is.Not.EqualTo(WorkerClaimReason.UnsupportedBody));
    }

    // A branching RHS captures its target before the branch. The receiver is
    // evaluated first, and the store goes to that object.
    [Test]
    public async Task AConditionalCanAssignAFieldOfThis()
    {
        var claim = await VerifySourceAsync("public sealed class Subject { public int? N; " +
            "public bool Target(bool b) { Contract.Ensures(Contract.Result<bool>()); N = b ? 1 : 2; return true; } }");
        Assert.That(claim.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), claim.Reason.ToString());
    }

    [Test]
    public async Task AConditionalCanAssignAFieldOfAParameter()
    {
        var claim = await VerifyAsync("Holder h, bool b", "h.N = b ? 1 : 2; return true;");
        Assert.That(claim.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), claim.Reason.ToString());
    }

    // When T is int, the two fields can be one storage, so a store into a field
    // declared as T is not admitted.
    [Test]
    public async Task AStoreThroughATypeParameterCannotProveAStaleValue()
    {
        using var project = new ShadowTestProject("using SharpProof.Attributes; " + Types +
            "public static class Subject { public static bool Target<T>(Box<T> a, Box<int> b, T v) " +
            "{ Contract.Ensures(Contract.Result<bool>()); b.Value = 1; a.Value = v; return b.Value == 1; } }");
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        Assert.That(response.Errors, Is.Empty);
        Assert.That(response.ClaimResults.Single().Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven));
    }

    // The store is still an effect, and its receiver and value still fault.
    [TestCase("[EnforcePure]", "Holder h", "h.N = 5;")]
    [TestCase("[EnforcePure]", "int x", "Holder.Shared = x;")]
    [TestCase("[EnforcePure]", "Holder h", "h.G = System.Guid.Empty;")]
    [TestCase("[DoesNotThrow]", "Holder h", "h.N = 5;")]
    [TestCase("[DoesNotThrow]", "int x", "new Holder().N = 1 / x;")]
    public async Task ItsEffectsRemain(string attribute, string parameters, string body)
    {
        System.ArgumentNullException.ThrowIfNull(attribute);
        System.ArgumentNullException.ThrowIfNull(parameters);
        System.ArgumentNullException.ThrowIfNull(body);
        using var project = new ShadowTestProject("using SharpProof.Attributes; " + Types +
            "public static class Subject { " + attribute + " public static void Target(" + parameters + ") { " + body + " } }");
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        Assert.That(response.Errors, Is.Empty);
        Assert.That(response.ClaimResults.Single().Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven));
    }

    private static Task<WorkerClaimResult> VerifyAsync(string parameters, string body)
    {
        return VerifySourceAsync("public static class Subject { public static bool Target(" + parameters +
            ") { Contract.Ensures(Contract.Result<bool>()); " + body + " } }");
    }

    private static async Task<WorkerClaimResult> VerifySourceAsync(string source)
    {
        using var project = new ShadowTestProject("using SharpProof.Attributes; " + Types + source);
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        Assert.That(response.Errors, Is.Empty);
        var claim = response.Manifest.Claims.Single(static claim => claim.Kind == WorkerClaimKind.Postcondition);
        return response.ClaimResults.Single(result => result.ClaimId == claim.ClaimId);
    }
}
