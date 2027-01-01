using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
internal sealed class StringFromEndIndexBoundaryTests
{
    [Test]
    public async Task NullReceiverFromEndIndexMustNotProveDoesNotThrow()
    {
        const string source = """
            using SharpProof.Attributes;
            public static class Subject {
                [DoesNotThrow]
                public static char Target(string value) => value[^1];
            }
            """;

        Assert.Throws<NullReferenceException>(
            new Action(() =>
            {
                const string value = null!;
                _ = value[^1];
            })
        );
        Assert.Throws<IndexOutOfRangeException>(
            new Action(() =>
            {
                _ = Runtime("");
            })
        );

        using var project = await ShadowTestProject.CreateAsync(source, cacheEnabled: false);
        using var worker = SharpProofWorker.Create(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);

        Assert.That(response.Errors, Is.Empty);

        var claim = response.ClaimResults.Single();

        Assert.That(claim.Outcome, Is.EqualTo(WorkerClaimOutcome.Refuted), claim.Reason.ToString());
    }

    [TestCase("value != null && value.Length > 0", WorkerClaimOutcome.Proven)]
    [TestCase("value != null && value.Length == 0", WorkerClaimOutcome.Refuted)]
    public async Task FromEndIndexRespectsStringLengthGuard(string precondition, WorkerClaimOutcome expected)
    {
        ArgumentNullException.ThrowIfNull(precondition);

        using var project = await ShadowTestProject.CreateAsync(
            "using SharpProof.Attributes; public static class Subject { [DoesNotThrow] "
                + "public static char Target(string value) { Contract.Requires("
                + precondition
                + "); return value[^1]; } }",
            cacheEnabled: false
        );
        using var worker = SharpProofWorker.Create(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);

        Assert.That(response.Errors, Is.Empty);

        var claim = response.ClaimResults.Single();

        Assert.That(claim.Outcome, Is.EqualTo(expected), claim.Reason.ToString());
    }

    private static char Runtime(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return value[^1];
    }

    [TestCase("offset > 0 && offset <= value.Length", WorkerClaimOutcome.Proven)]
    [TestCase("offset == 0", WorkerClaimOutcome.Refuted)]
    [TestCase("offset == -1", WorkerClaimOutcome.Refuted)]
    [TestCase("offset == int.MinValue", WorkerClaimOutcome.Refuted)]
    [TestCase("offset == value.Length + 1", WorkerClaimOutcome.Refuted)]
    public async Task FromEndCharacterReadInHelperRespectsBounds(string condition, WorkerClaimOutcome expected)
    {
        using var project = await ShadowTestProject.CreateAsync(
            $$"""
            using SharpProof.Attributes;
            public static class Subject {
                [DoesNotThrow] public static char Target(string value, int offset) {
                    Contract.Requires(value != null && {{condition}});
                    return Read(value, offset);
                }
                private static char Read(string value, int offset) => value[^offset];
            }
            """, cacheEnabled: false);
        using var worker = SharpProofWorker.Create(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        Assert.That(response.Errors, Is.Empty);
        var claim = response.ClaimResults.Single();
        Assert.That(claim.Outcome, Is.EqualTo(expected), claim.Reason.ToString());
    }
}
