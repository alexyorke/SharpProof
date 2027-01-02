using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

/// <summary>
/// Default-comparer list copy constructions from a List-typed source copy
/// contents slot by slot in the creation lowering, so modeled-source
/// contents and count relations prove just like GetRange results.
/// Dictionary/HashSet copies stay opaque: their modeled contents are keyed
/// by entry and cannot be copied slot by slot, and admitting them with
/// default-empty initial state would refute true contents claims.
/// </summary>
[TestFixture]
public sealed class FreshCollectionCopyConstructionTests
{
    private const string Types = "using System;\nusing SharpProof.Attributes;\n";

    [TestCase(
        "public static int M() { Contract.Ensures(Contract.Result<int>() == 3); var s = new System.Collections.Generic.List<int>(); s.Add(3); var c = new System.Collections.Generic.List<int>(s); return c[0]; }"
    )]
    [TestCase(
        "public static int M() { Contract.Ensures(Contract.Result<int>() == 2); var s = new System.Collections.Generic.List<int>(); s.Add(3); var c = new System.Collections.Generic.List<int>(s); c.Add(1); return c.Count; }"
    )]
    [TestCase(
        "public static int M() { Contract.Ensures(Contract.Result<int>() == 1); var s = new System.Collections.Generic.List<int>(); s.Add(3); var c = new System.Collections.Generic.List<int>(s); c[0] = 7; return s[0] == 3 && c[0] == 7 ? 1 : 0; }"
    )]
    public async Task ModeledSourceListCopiesAreProven(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase(
        "public static int M(System.Collections.Generic.Dictionary<int, int> src) { Contract.Requires(src != null); Contract.Ensures(Contract.Result<int>() == 1); var c = new System.Collections.Generic.Dictionary<int, int>(src); c[0] = 1; return c[0]; }"
    )]
    [TestCase(
        "public static int M() { Contract.Ensures(Contract.Result<int>() == 1); var s = new System.Collections.Generic.Dictionary<int, int>(); s[0] = 3; var c = new System.Collections.Generic.Dictionary<int, int>(s); return c.ContainsKey(0) ? 1 : 0; }"
    )]
    [TestCase(
        "public static int M(System.Collections.Generic.Dictionary<int, int> src, System.Collections.Generic.IEqualityComparer<int> cmp) { Contract.Requires(src != null && cmp != null); Contract.Ensures(Contract.Result<int>() == 1); var c = new System.Collections.Generic.Dictionary<int, int>(src, cmp); c[0] = 1; return c[0]; }"
    )]
    [TestCase(
        "public static int M(System.Collections.Generic.HashSet<int> src) { Contract.Requires(src != null); Contract.Ensures(Contract.Result<int>() == 1); var c = new System.Collections.Generic.HashSet<int>(src); c.Add(1); return c.Contains(1) ? 1 : 0; }"
    )]
    [TestCase(
        "public static int M(System.Collections.Generic.IEnumerable<int> src) { Contract.Requires(src != null); Contract.Ensures(Contract.Result<int>() == 7); var c = new System.Collections.Generic.List<int>(src); c.Add(7); return c[0]; }"
    )]
    [TestCase(
        "public static int M(System.Collections.Generic.List<int> src) { Contract.Ensures(Contract.Result<int>() == 7); var c = new System.Collections.Generic.List<int>(src); c.Add(7); return c[0]; }"
    )]
    public async Task UnmodeledAndKeyedCopiesStayUnproven(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    private static async Task<WorkerClaimResult> ResultAsync(string member)
    {
        ArgumentNullException.ThrowIfNull(member);
        using var project = await ShadowTestProject.CreateAsync(Types + "public static class C { " + member + " }\n");
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete), string.Join("; ", response.Errors));
        var claim = response.Manifest.Claims.Single(static claim =>
            claim.CallableId.Contains("C.M", StringComparison.Ordinal)
            && claim.Kind is WorkerClaimKind.Postcondition or WorkerClaimKind.Effect
        );
        return response.ClaimResults.Single(result => result.ClaimId == claim.ClaimId);
    }
}
