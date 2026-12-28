using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

// A store into an auto-property of a modeled struct records its value; one into
// a type parameter records the write and forgets every field.
[TestFixture]
public sealed class AutoPropertyValueStoreTests
{
    private const string Types = """
        public struct Point { public int X; }
        public sealed class Cell<T> { public T Value { get; set; } }
        public sealed class Holder
        {
            public Point P { get; set; }
            public int N { get; set; }
        }
        public sealed class Fixed<T>
        {
            public T Value { get; }
            public int N { get; }
            public Fixed(T value) { N = 1; Value = value; }
        }
        public sealed class Initial<T>
        {
            public T Value { get; init; }
            public Initial(T value) { Value = value; }
        }

        """;

    [TestCase(
        "public static bool Target<T>(Cell<T> c, T v) { Contract.Ensures(Contract.Result<bool>()); c.Value = v; var x = 1; return x == 1; }"
    )]
    [TestCase("public static bool Target(Holder h, Point p) { Contract.Ensures(Contract.Result<bool>()); h.P = p; return h.P.X == p.X; }")]
    public async Task TheRestOfTheBodyIsStillProven(string method)
    {
        var claim = await VerifyAsync(method);

        Assert.That(claim.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), claim.Reason.ToString());
    }

    // When T is int, the two properties can be one storage.
    [TestCase(
        "public static bool Target<T>(Cell<T> a, Cell<int> b, T v) { Contract.Ensures(Contract.Result<bool>()); b.Value = 1; a.Value = v; return b.Value == 1; }"
    )]
    [TestCase(
        "public static bool Target<T>(Holder h, Cell<T> c, T v) { Contract.Ensures(Contract.Result<bool>()); h.N = 1; c.Value = v; return h.N == 1; }"
    )]
    [TestCase(
        "public static bool Target(Holder h, Point p) { Contract.Ensures(Contract.Result<bool>()); var x = h.P.X; h.P = p; return h.P.X == x; }"
    )]
    [TestCase("public static bool Target<T>(T v) { Contract.Ensures(Contract.Result<bool>()); var f = new Fixed<T>(v); return f.N == 1; }")]
    [TestCase(
        "public static bool Target<T>(Cell<int> b, T v) { Contract.Ensures(Contract.Result<bool>()); b.Value = 1; var i = new Initial<T>(v); return b.Value == 1; }"
    )]
    public async Task AStaleValueIsNotProven(string method)
    {
        var claim = await VerifyAsync(method);

        Assert.That(claim.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), claim.Reason.ToString());
    }

    [TestCase("[EnforcePure] public static void Target<T>(Cell<T> c, T v) { c.Value = v; }")]
    [TestCase("[EnforcePure] public static void Target(Holder h, Point p) { h.P = p; }")]
    [TestCase("[DoesNotThrow] public static void Target<T>(Cell<T> c, T v) { c.Value = v; }")]
    public async Task ItsEffectsRemain(string method)
    {
        using var project = await ShadowTestProject.CreateAsync(
            "using SharpProof.Attributes; " + Types + "public static class Subject { " + method + " }"
        );
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);

        Assert.That(response.Errors, Is.Empty);
        Assert.That(response.ClaimResults.Single().Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven));
    }

    private static async Task<WorkerClaimResult> VerifyAsync(string method)
    {
        using var project = await ShadowTestProject.CreateAsync(
            "using SharpProof.Attributes; " + Types + "public static class Subject { " + method + " }"
        );
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        Assert.That(response.Errors, Is.Empty);
        var claim = response.Manifest.Claims.Single(static claim => claim.Kind == WorkerClaimKind.Postcondition);
        return response.ClaimResults.Single(result => result.ClaimId == claim.ClaimId);
    }
}
