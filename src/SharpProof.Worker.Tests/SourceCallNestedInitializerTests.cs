using NUnit.Framework;
using SharpProof.CompilerCollector;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
[Parallelizable(ParallelScope.Children)]
public sealed class SourceCallNestedInitializerTests
{
    // Nested types initialize independently of their containing type: the
    // explicit Enclosing constructor never runs for Enclosing.Nested calls,
    // while Nested's own implicit initializer (Touch) may run at the call
    // or at its first storage read and is therefore never assumed away.
    [TestCase("int before = N; int r = Enclosing.Nested.Plain(x); return r == x;", "Proven")]
    [TestCase("int before = N; Enclosing.Nested.Plain(x); return N == before;", "Unknown")]
    [TestCase("int before = N; int r = Enclosing.Nested.ReadsToken(x); return N == before;", "Unknown")]
    public async Task NestedTypesInExplicitOuterFollowTypeLocalInitializerRules(string body, string outcome)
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
                public class Enclosing
                {
                    static Enclosing() { N++; }
                    public static class Nested
                    {
                        private static readonly int s_token = Touch();
                        private static int Touch() { N++; return 1; }
                        public static int Plain(int x) => x;
                        public static int ReadsToken(int x) => x + s_token;
                    }
                }
                public static bool Target(int x)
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
