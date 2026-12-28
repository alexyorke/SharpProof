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

    // The getter changes the stored struct, so each of these returns false when run.
    [TestCase(
        "public static bool M(Holder h) { Contract.Requires(h != null); Contract.Ensures(Contract.Result<bool>()); var before = h.Counter.Count; var x = h.Counter.Next; return before == h.Counter.Count; }"
    )]
    [TestCase(
        "public static bool M(Holder h) { Contract.Requires(h != null); Contract.Ensures(Contract.Result<bool>()); var before = h.Outer.Inner.Count; var x = h.Outer.Inner.Next; return before == h.Outer.Inner.Count; }"
    )]
    [TestCase(
        "public static bool M() { Contract.Ensures(Contract.Result<bool>()); var before = Holder.Shared.Count; var x = Holder.Shared.Next; return before == Holder.Shared.Count; }"
    )]
    [TestCase(
        "public static bool M(Counter[] a) { Contract.Requires(a != null && a.Length > 0); Contract.Ensures(Contract.Result<bool>()); var before = a[0].Count; var x = a[0].Next; return before == a[0].Count; }"
    )]
    public async Task WhatTheGetterStoredIsNotAssumedUnchanged(string member)
    {
        System.ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase(
        "public static int M(Holder h) { Contract.Requires(h != null); Contract.Ensures(Contract.Result<int>() == 5); var k = 5; var x = h.Counter.Next; return k; }"
    )]
    [TestCase(
        "public static bool M(Holder h) { Contract.Requires(h != null); Contract.Ensures(Contract.Result<bool>()); var before = h.Counter.Count; return before == h.Counter.Count; }"
    )]
    public async Task WhatTheGetterCannotReachIsStillKnown(string member)
    {
        System.ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    private static async Task<WorkerClaimResult> ResultAsync(string member)
    {
        System.ArgumentNullException.ThrowIfNull(member);
        using var project = await ShadowTestProject.CreateAsync(Types + "\npublic static class C { " + member + " }\n");
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        Assert.That(
            response.RunStatus,
            Is.EqualTo(WorkerRunStatus.Complete),
            response.FailureReason + ": " + string.Join("; ", response.Errors.Select(static error => error.ToString()))
        );
        var claim = response.Manifest.Claims.Single(static claim =>
            claim.CallableId.Contains("C.M", StringComparison.Ordinal) && claim.Kind == WorkerClaimKind.Postcondition
        );
        return response.ClaimResults.Single(result => result.ClaimId == claim.ClaimId);
    }
}
