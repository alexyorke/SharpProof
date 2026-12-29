using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class SourceConstructorReferenceTests
{
    [TestCase("try { new Change(ref x, true); } catch { return 10 / x; } return 0;")]
    [TestCase("try { new Change(ref x, false); } catch { return 0; } return 10 / x;")]
    [TestCase("try { new Change(out x); } catch { return 0; } return 10 / x;")]
    public async Task AConstructorCanInvalidateTheDivisorBeforeEitherExit(string body)
    {
        var source = $$"""
            using SharpProof.Attributes;
            public sealed class Change : System.Exception
            {
                public Change(ref int x, bool fail) : base("write")
                {
                    x = 0;
                    if (fail) throw new System.Exception();
                }
                public Change(out int x) : base("output") { x = 0; }
            }
            public static class C
            {
                [DoesNotThrow] public static int M() { int x = 1; {{body}} }
            }
            """;
        using var project = await ShadowTestProject.CreateAsync(source);
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));
        var claim = response.Manifest.Claims.Single(static item =>
            item.CallableId.Contains("C.M", StringComparison.Ordinal) && item.Kind == WorkerClaimKind.Effect);
        var result = response.ClaimResults.Single(item => item.ClaimId == claim.ClaimId);
        Assert.That(result.Reason, Is.Not.EqualTo(WorkerClaimReason.UnsupportedCallable));
        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }
}
