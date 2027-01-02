using NUnit.Framework;
using SharpProof.CompilerCollector;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
[Parallelizable(ParallelScope.Children)]
public sealed class ImplicitIndexerTypeAdmissionTests
{
    // Jagged-array and dynamic indexer results admit through the general
    // opaque-call result rule. The opaque results themselves stay unknown,
    // and a side-effecting Length getter is still havoced, so claims about
    // contents or about the counter must not be Proven.
    [TestCase("int i = 0; var r = bj[^(i++)]; return i == 1;", "Proven")]
    [TestCase("int i = 0; bj[^(i++)] = null; return i == 1;", "Proven")]
    [TestCase("var r = bj[^1]; return r == null;", "Unknown")]
    [TestCase("int i = 0; object r = bd[^(i++)]; return i == 1;", "Proven")]
    [TestCase("return bd[^1] == null;", "Unknown")]
    [TestCase("int before = N; int v = bm[^1]; return N == before;", "Unknown")]
    public async Task JaggedAndDynamicImplicitIndexersFollowOpaqueResultRules(string body, string outcome)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(outcome);

        var claim = await VerifyAsync(Subject(body));

        Assert.That(claim.Outcome, Is.EqualTo(Enum.Parse<WorkerClaimOutcome>(outcome)), claim.Reason.ToString());
        if (outcome == "Proven")
        {
            Assert.That(claim.Reason, Is.Not.EqualTo(WorkerClaimReason.UnsupportedBody));
        }
    }

    private static string Subject(string body)
    {
        return """
            public static class Subject
            {
                public static int N;
                public class BagJ
                {
                    public int Length => 3;
                    public int[][] this[int i] { get => null; set { } }
                }
                public class BagD
                {
                    public int Length => 3;
                    public dynamic this[int i] { get => i; set { } }
                }
                public class BagM
                {
                    public int Length { get { N++; return 3; } }
                    public int this[int i] { get => i; set { } }
                }
                public static bool Target(BagJ bj, BagD bd, BagM bm)
                {
                    Contract.Ensures(Contract.Result<bool>());
                    BODY
                }
            }
            """.Replace("BODY", body, StringComparison.Ordinal);
    }

    private static async Task<WorkerClaimResult> VerifyAsync(string subject)
    {
        using var project = await ShadowTestProject.CreateAsync("using SharpProof.Attributes; " + subject);
        ArgumentNullException.ThrowIfNull(project);
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        Assert.That(response.Errors, Is.Empty);
        var claim = response.Manifest.Claims.Single(static claim => claim.Kind == WorkerClaimKind.Postcondition);
        return response.ClaimResults.Single(result => result.ClaimId == claim.ClaimId);
    }
}
