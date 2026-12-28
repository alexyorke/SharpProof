using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

// `s is { } t` and `a is int[] b` over a string or an array already of that type bind the same reference, so a claim
// about the variable is decided; an object tested for a string or an array has no such bridge and is not.
[TestFixture]
public sealed class OwnTypePatternVariableTests
{
    [TestCase(
        "int x",
        "Contract.Result<int>() == (x > 0 ? 2 : -1)",
        "string s = x > 0 ? \"ab\" : null; return s is { } t ? t.Length : -1;"
    )]
    [TestCase(
        "int x",
        "Contract.Result<int>() == (x > 0 ? 2 : -1)",
        "string s = x > 0 ? \"ab\" : null; return s is string t ? t.Length : -1;"
    )]
    [TestCase(
        "int x",
        "Contract.Result<int>() == (x > 0 ? x : -1)",
        "int[] a = x > 0 ? new int[x] : null; return a is { } b ? b.Length : -1;"
    )]
    [TestCase(
        "int x",
        "Contract.Result<int>() == (x > 0 ? x : -2)",
        "int[] a = x > 0 ? new int[x] : null; return a is int[] b ? b.Length : -2;"
    )]
    [TestCase("string s", "Contract.Result<int>() >= -1", "return s is { } t ? t.Length : -1;")]
    [TestCase("int[] a", "Contract.Result<int>() >= -1", "return a is { } b ? b.Length : -1;")]
    public async Task AClaimAboutTheVariableIsProven(string parameter, string ensured, string body)
    {
        var result = await EnsuresAsync(parameter, ensured, body);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase("int x", "Contract.Result<int>() == 2", "string s = x > 0 ? \"ab\" : null; return s is { } t ? t.Length : -1;")]
    [TestCase("int x", "Contract.Result<int>() == x", "int[] a = x > 0 ? new int[x] : null; return a is { } b ? b.Length : -1;")]
    public async Task AClaimThatIgnoresTheNullBranchIsRefuted(string parameter, string ensured, string body)
    {
        var result = await EnsuresAsync(parameter, ensured, body);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Refuted), result.Reason.ToString());
    }

    private static async Task<WorkerClaimResult> EnsuresAsync(string parameter, string ensured, string body)
    {
        ArgumentNullException.ThrowIfNull(parameter);
        ArgumentNullException.ThrowIfNull(ensured);
        ArgumentNullException.ThrowIfNull(body);
        using var project = await ShadowTestProject.CreateAsync(
            "using SharpProof.Attributes;\npublic sealed class C { public static int M("
                + parameter
                + ") { Contract.Ensures("
                + ensured
                + "); "
                + body
                + " } }\n"
        );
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
