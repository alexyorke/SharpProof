using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

// A getter that is not readonly, called on a struct a field or an array
// element holds, changes that place. The verifier runs it as an unknown call.
[TestFixture]
public sealed class StoredStructGetterTests
{
    private const string Types = """
        using SharpProof.Attributes;
        public struct Counter
        {
            public int Count;
            public int Next { get { Count++; return Count; } }
        }
        public struct Outer { public Counter Inner; }
        public sealed class Holder
        {
            public Counter Counter;
            public Outer Outer;
            public static Counter Shared;
        }
        """;

    // Each of these returns 1 when run.
    [TestCase("public static int M() { Contract.Ensures(Contract.Result<int>() == 0); var h = new Holder(); var x = h.Counter.Next; return h.Counter.Count; }")]
    [TestCase("public static int M() { Contract.Ensures(Contract.Result<int>() == 0); var h = new Holder(); var x = h.Outer.Inner.Next; return h.Outer.Inner.Count; }")]
    [TestCase("public static int M() { Contract.Ensures(Contract.Result<int>() == 0); Holder.Shared = default; var x = Holder.Shared.Next; return Holder.Shared.Count; }")]
    [TestCase("public static int M() { Contract.Ensures(Contract.Result<int>() == 0); var a = new Counter[1]; var x = a[0].Next; return a[0].Count; }")]
    public async Task WhatTheGetterStoredIsNotAssumedUnchanged(string member)
    {
        System.ArgumentNullException.ThrowIfNull(member);
        var result = await ResultAsync(member);
        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [Test]
    public async Task ALocalTheGetterCannotReachIsStillKnown()
    {
        var result = await ResultAsync(
            "public static int M() { Contract.Ensures(Contract.Result<int>() == 5); var h = new Holder(); var k = 5; var x = h.Counter.Next; return k; }");
        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    private static async Task<WorkerClaimResult> ResultAsync(string member)
    {
        System.ArgumentNullException.ThrowIfNull(member);
        using var project = new ShadowTestProject(Types + "\npublic static class C { " + member + " }\n");
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete),
            response.FailureReason + ": " + string.Join("; ", response.Errors.Select(static error => error.ToString())));
        var claim = response.Manifest.Claims.Single(static claim => claim.CallableId.Contains("C.M", StringComparison.Ordinal) &&
            claim.Kind == WorkerClaimKind.Postcondition);
        return response.ClaimResults.Single(result => result.ClaimId == claim.ClaimId);
    }
}
