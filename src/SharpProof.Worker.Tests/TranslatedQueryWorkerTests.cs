using System;
using System.Linq;
using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class TranslatedQueryWorkerTests
{
    [TestCase("from f in functions ?? throw new ArgumentNullException(nameof(functions)) select f()")]
    [TestCase("Enumerable.Select(functions ?? throw new ArgumentNullException(nameof(functions)), f => f())")]
    public async Task InlinedQueryOverWidenedArrayCompletesWithoutReplayFailure(string body)
    {
        ArgumentNullException.ThrowIfNull(body);

        var source = $$"""
            using System;
            using System.Collections.Generic;
            using System.Linq;
            using SharpProof.Attributes;

            public static class C
            {
                [EnforcePure]
                public static IEnumerable<T> M<T>(params Func<T>[] functions)
                {
                    if (functions == null) throw new ArgumentNullException(nameof(functions));
                    return Evaluate(functions);
                }

                public static IEnumerable<T> Evaluate<T>(this IEnumerable<Func<T>> functions) =>
                    {{body}};
            }
            """;
        using var project = await ShadowTestProject.CreateAsync(source);
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        var details = string.Join(
            "; ",
            response.ClaimResults.Select(static result => $"{result.ClaimId}:{result.Outcome}:{result.Reason}")
        );

        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete), $"{response.FailureReason} | {details}");
        Assert.That(response.ClaimResults.Single().Reason, Is.Not.EqualTo(WorkerClaimReason.CounterexampleReplayFailed));
    }
}
