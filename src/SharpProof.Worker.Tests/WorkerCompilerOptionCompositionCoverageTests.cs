using System.Collections.Immutable;
using System.Text;
using NUnit.Framework;
using SharpProof.CompilerArtifact;
using SharpProof.CompilerCollector;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

internal sealed partial class WorkerTests
{
    [Test]
    public async Task NormallyProducedArtifactWithDifferentCompilerOptionRejectsWithoutChangingProofBudgets()
    {
        using var project = await TestProject.CreateAsync(TautologySource);
        var request = await project.CreateRequestAsync(cacheEnabled: false);
        var originalReference = request.CompilerManifest;
        var originalDepth = request.Budgets.MaximumExpressionDepth;

        Assert.That(originalDepth, Is.EqualTo(64));

        using var worker = SharpProofWorker.Create(request.Budgets);
        var admitted = await worker.VerifyAsync(request, cancellationToken: TestContext.CurrentContext.CancellationToken);
        AssertClaimVerdict(admitted, WorkerClaimOutcome.Proven);

        Assert.That(WorkerProtocolJson.Validate(admitted).IsValid, Is.True);

        var compilation = await project.CreateCompilationAsync();
        var discovery = new ClaimManifestBuilder(compilation, WorkerFeatureSet.All).Build();
        var differentOptions = CompilerManifestArtifactProducer.Create(
            compilation,
            project.DirectoryPath,
            "net8.0",
            WorkerFeatureSet.All,
            discovery,
            65,
            TestContext.CurrentContext.CancellationToken
        );

        using (Assert.EnterMultipleScope())
        {
            Assert.That(differentOptions.MaximumExpressionDepth, Is.InRange(1, 256));
            Assert.That(differentOptions.MaximumExpressionDepth, Is.EqualTo(65));
            Assert.That(differentOptions.MaximumExpressionDepth, Is.Not.EqualTo(originalDepth));
        }

        var bytes = Encoding
            .UTF8.GetBytes(
                CompilerManifestArtifactJson.SerializeProducerValidated(
                    differentOptions,
                    cancellationToken: TestContext.CurrentContext.CancellationToken
                )
            )
            .ToImmutableArray();
        var path = Path.Combine(project.DirectoryPath, "different-compiler-options.json");
        await File.WriteAllBytesAsync(path, bytes.AsMemory(), TestContext.CurrentContext.CancellationToken);
        {
            request = request with
            {
                CompilerManifest = new WorkerFileReference { Path = path, Sha256 = WorkerProtocolJson.ComputeSha256(bytes) },
            };
        }
        var rejected = await worker.VerifyAsync(request, cancellationToken: TestContext.CurrentContext.CancellationToken);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(request.Budgets.MaximumExpressionDepth, Is.EqualTo(originalDepth));
            Assert.That(rejected.RunStatus, Is.EqualTo(WorkerRunStatus.Failed));
            Assert.That(rejected.FailureReason, Is.EqualTo(WorkerRunFailureReason.CompilerManifestMismatch));
            Assert.That(rejected.Errors.Single().Code, Is.EqualTo("compiler_manifest.options"));
            Assert.That(rejected.Manifest.Claims, Has.Length.EqualTo(1));
            Assert.That(WorkerProtocolJson.Validate(rejected).IsValid, Is.True);
        }
        {
            request = request with { CompilerManifest = originalReference };
        }
        var restored = await worker.VerifyAsync(request, cancellationToken: TestContext.CurrentContext.CancellationToken);
        AssertClaimVerdict(restored, WorkerClaimOutcome.Proven);

        Assert.That(WorkerProtocolJson.Validate(restored).IsValid, Is.True);
        Assert.That(request.Budgets.MaximumExpressionDepth, Is.EqualTo(originalDepth));
    }
}
