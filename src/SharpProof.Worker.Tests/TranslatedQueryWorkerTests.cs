using System;
using System.Linq;
using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class TranslatedQueryWorkerTests
{
    [TestCase("value", true)]
    [TestCase("value + 1", false)]
    public async Task ALocalQueryBuilderPreservesAnIndependentInput(string returned, bool proven)
    {
        var source = $$"""
            using System;
            using System.Linq;
            using SharpProof.Attributes;
            public static class C
            {
                public static int M(IQueryable<int> rows, int n)
                {
                    Contract.Ensures(Contract.Result<int>() == n);
                    static int Register(IQueryable<int> source, int value)
                    {
                        var filtered = from row in source where row > 0 select row;
                        GC.KeepAlive(filtered);
                        return {{returned}};
                    }
                    return Register(rows, n);
                }
            }
            """;
        using var project = await ShadowTestProject.CreateAsync(source);
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));
        var result = response.ClaimResults.Single();
        Assert.That(result.Outcome == WorkerClaimOutcome.Proven, Is.EqualTo(proven), result.Reason.ToString());
    }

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
