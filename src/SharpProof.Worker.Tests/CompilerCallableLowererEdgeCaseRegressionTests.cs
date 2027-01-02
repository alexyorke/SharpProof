using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using NUnit.Framework;
using SharpProof.Attributes;
using SharpProof.CompilerArtifact;
using SharpProof.CompilerCollector;
using SharpProof.Ir;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class CompilerCallableLowererEdgeCaseRegressionTests
{
    [Test]
    public void ExpressionBodiedRequiresOnlyVoidMethodIsAdmitted()
    {
        var preparation = Prepare(
            """
            using SharpProof.Attributes;
            internal static class Subject {
                internal static void Verify(int value) =>
                    Contract.Requires(value > 0);
            }
            """,
            "Verify"
        );

        using (Assert.EnterMultipleScope())
        {
            Assert.That(preparation.IsSuccess, Is.True, preparation.FailureReason.ToString());
            Assert.That(preparation.FailureReason, Is.EqualTo(WorkerClaimReason.None));
        }
    }

    [Test]
    public void ConfiguredAwaitForkJoinPreservesUnsupportedCallableFailureReason()
    {
        var (compilation, discovery) = CreateCompilation(
            """
            using System.Threading.Tasks;
            using SharpProof.Attributes;
            internal static class Subject {
                [ResourceUpperBound(ResourceMetric.ArrayAllocations, 0)]
                internal static async Task Verify(int value)
                {
                    await Task.WhenAll(Task.Run(() => Child(value)), Task.Run(() => Child(3))).ConfigureAwait(false);
                }

                private static void Child(int value)
                {
                }
            }
            """
        );
        var original = discovery.Targets.Values.Single(candidate => candidate.Method.MetadataName == "Verify");
        var unsupported = original with { IsVerifierSupported = false };
        var preparation = new CompilerCallableLowerer(compilation).Prepare(
            unsupported,
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );

        using (Assert.EnterMultipleScope())
        {
            Assert.That(preparation.ForkJoinProjection, Is.Not.Null, preparation.ResourceUnknownReason ?? preparation.FailureReason.ToString());
            Assert.That(preparation.ForkJoinProjection!.ConfiguredAwait, Is.True);
            Assert.That(preparation.FailureReason, Is.EqualTo(WorkerClaimReason.UnsupportedCallable));
            Assert.That(preparation.IsSuccess, Is.False);
        }
    }

    [Test]
    public void SupportedConfiguredAwaitForkJoinRemainsAdmitted()
    {
        var preparation = Prepare(
            """
            using System.Threading.Tasks;
            using SharpProof.Attributes;
            internal static class Subject {
                [ResourceUpperBound(ResourceMetric.ArrayAllocations, 0)]
                internal static async Task Verify(int value)
                {
                    await Task.WhenAll(Task.Run(() => Child(value)), Task.Run(() => Child(3))).ConfigureAwait(false);
                }

                private static void Child(int value)
                {
                }
            }
            """,
            "Verify"
        );

        using (Assert.EnterMultipleScope())
        {
            Assert.That(preparation.ForkJoinProjection, Is.Not.Null, preparation.ResourceUnknownReason ?? preparation.FailureReason.ToString());
            Assert.That(preparation.ForkJoinProjection!.ConfiguredAwait, Is.True);
            Assert.That(preparation.FailureReason, Is.EqualTo(WorkerClaimReason.None));
            Assert.That(preparation.IsSuccess, Is.True);
        }
    }

    private static CompilerCallablePreparation Prepare(string source, string methodName)
    {
        ArgumentNullException.ThrowIfNull(methodName);
        ArgumentNullException.ThrowIfNull(source);
        var (compilation, discovery) = CreateCompilation(source);
        var target = discovery.Targets.Values.Single(candidate => candidate.Method.MetadataName == methodName);
        return new CompilerCallableLowerer(compilation).Prepare(target, cancellationToken: TestContext.CurrentContext.CancellationToken);
    }

    private static (CSharpCompilation Compilation, ClaimManifestBuildResult Discovery) CreateCompilation(string source)
    {
        ArgumentNullException.ThrowIfNull(source);
        var compilation = TestCompilation.CreateExact(
            "CompilerCallableLowererEdgeCaseRegressionTests",
            [(Path.Combine(TestContext.CurrentContext.WorkDirectory, "CompilerCallableLowererEdgeCaseSubject.cs"), source)]
        );

        var discovery = new ClaimManifestBuilder(compilation).Build();
        return (compilation, discovery);
    }
}
