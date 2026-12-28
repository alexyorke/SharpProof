using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

// `new S(arguments)` of a framework struct evaluates its arguments left to
// right and runs the constructor as an unknown call. The struct it builds is
// unknown, and the constructor may have changed memory the caller can see.
[TestFixture]
public sealed class MetadataStructCreationTests
{
    private const string Types = "using SharpProof.Attributes;\npublic sealed class Box { public int N; }\n";

    [TestCase("public static int M(int n) { Contract.Ensures(Contract.Result<int>() == 7); var span = new System.TimeSpan(n); return 7; }")]
    [TestCase(
        "public static int M() { Contract.Ensures(Contract.Result<int>() == 1); int i = 0; var span = new System.TimeSpan(i++); return i; }"
    )]
    [TestCase(
        "public static int M() { Contract.Ensures(Contract.Result<int>() == 5); int i = 0; var d = new System.DateTime(i++, i++, i++); return i + 2; }"
    )]
    [TestCase(
        "public static int M(int n) { Contract.Ensures(Contract.Result<int>() == n); try { var span = new System.TimeSpan(n); } catch (System.Exception) { } return n; }"
    )]
    [TestCase(
        "public static int M(int n) { Contract.Ensures(Contract.Result<int>() == 3); System.Threading.Tasks.ValueTask<int> task = new(n); return 3; }"
    )]
    public async Task CreatingAFrameworkStructKeepsTheLocalsItDoesNotTouch(string member)
    {
        System.ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    // The arguments run before the constructor, and each one once.
    [TestCase(
        "public static int M() { Contract.Ensures(Contract.Result<int>() == 0); int i = 0; var span = new System.TimeSpan(i++); return i; }"
    )]
    [TestCase(
        "public static int M() { Contract.Ensures(Contract.Result<int>() == 2); int i = 0; var span = new System.TimeSpan(i++); return i; }"
    )]
    // The value the constructor builds is unknown.
    [TestCase("public static long M(long n) { Contract.Ensures(Contract.Result<long>() == n); return new System.TimeSpan(n).Ticks; }")]
    // The constructor may write to an object it is given, or to one it can reach.
    [TestCase(
        "public static int M(Box box) { Contract.Requires(box != null); Contract.Ensures(Contract.Result<int>() == 1); box.N = 1; var pair = new System.Collections.Generic.KeyValuePair<string, Box>(\"key\", box); return box.N; }"
    )]
    public async Task CreatingAFrameworkStructIsAnUnknownCall(string member)
    {
        System.ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    private static async Task<WorkerClaimResult> ResultAsync(string member)
    {
        System.ArgumentNullException.ThrowIfNull(member);
        using var project = await ShadowTestProject.CreateAsync(Types + "public static class C { " + member + " }\n");
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));
        var claim = response.Manifest.Claims.Single(static claim =>
            claim.CallableId.Contains("C.M", StringComparison.Ordinal)
            && claim.Kind is WorkerClaimKind.Postcondition or WorkerClaimKind.Effect
        );
        return response.ClaimResults.Single(result => result.ClaimId == claim.ClaimId);
    }
}
