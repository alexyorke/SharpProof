using System.Collections.Immutable;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.CodeAnalysis;
using NUnit.Framework;
using SharpProof.CompilerArtifact;
using SharpProof.CompilerCollector;
using SharpProof.Gates.Corpus;
using SharpProof.Host;
using SharpProof.Worker;
using SharpProof.Worker.Protocol;

namespace SharpProof.Gates.Test;

[TestFixture]
public sealed class NativeManifestDiagnosticHashTests
{
    [Test]
    public async Task ActualCanceledWorkerDiagnosticRetainsItsOwnedCompilerManifestHash()
    {
        const string source =
            "using SharpProof.Attributes; public static class DiagnosticHashSubject { [EnforcePure] public static int Identity(int value) => value; }";
        var compilation = AnalyzerGateHost.CreateCompilation(
            source,
            "Pr275NativeManifestDiagnosticHash",
            includeExternalEffectsFixture: false
        );

        CompilationAssert.NoErrors(compilation);

        using var emitted = new MemoryStream();

        Assert.That(compilation.Emit(emitted).Success, Is.True);

        using var temporary = new TempDirectory("SharpProof-pr275-native-manifest-hash-");
        var discovery = new ClaimManifestBuilder(compilation, WorkerFeatureSet.All).Build();

        Assert.That(discovery.Targets, Has.Count.EqualTo(1));

        var artifact = CompilerManifestArtifactProducer.Create(
            compilation,
            temporary.FullName,
            "net9.0",
            WorkerFeatureSet.All,
            discovery,
            WorkerBudgets.DefaultMaximumExpressionDepth,
            TestContext.CurrentContext.CancellationToken
        );
        var bytes = Encoding
            .UTF8.GetBytes(
                CompilerManifestArtifactJson.SerializeProducerValidated(
                    artifact,
                    cancellationToken: TestContext.CurrentContext.CancellationToken
                )
            )
            .ToImmutableArray();
        var hash = ComputeSha256(bytes.AsSpan());
        var path = Path.Combine(temporary.FullName, "compiler-manifest.json");
        await File.WriteAllBytesAsync(path, bytes.AsMemory(), TestContext.CurrentContext.CancellationToken);
        var request = new WorkerVerifyRequest
        {
            CompilerManifest = new WorkerFileReference { Path = path, Sha256 = hash },
            Cache = new WorkerCacheOptions { Enabled = false, Directory = Path.Combine(temporary.FullName, "cache") },
            Budgets = new WorkerBudgets(),
        };

        Assert.That(WorkerProtocolJson.Validate(request).IsValid, Is.True);
        await ContainerNativeLibrary.InstallZ3ResolverRequiredAsync(typeof(Microsoft.Z3.Context).Assembly, TestContext.CurrentContext.CancellationToken);
        using var worker = SharpProofWorker.Create(request.Budgets);
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();
        var response = await worker.VerifyAsync(request, cancellation.Token);

        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Canceled));
        Assert.That(response.Errors.Select(static error => error.Code), Does.Contain("worker.canceled"));
        Assert.That(WorkerProtocolJson.Validate(response).IsValid, Is.True);
        var failure = Assert.Throws<InvalidOperationException>(
            () => NativeCorpusVerifier.EnsureComplete(response, request.Budgets, hash)
        );
        using (Assert.EnterMultipleScope())
        {
            Assert.That(failure!.Data["SharpProof.Corpus.CompilerManifestSha256"], Is.EqualTo(hash));
            Assert.That(
                failure.Data["SharpProof.Corpus.WorkerFailure"],
                Is.EqualTo(NativeCorpusVerifier.CaptureWorkerDiagnostics(response, request.Budgets))
            );
            Assert.That(request.Budgets.MethodWallTimeMilliseconds, Is.EqualTo(WorkerBudgets.DefaultMethodWallTimeMilliseconds));
            Assert.That(request.Budgets.ProjectWallTimeMilliseconds, Is.EqualTo(WorkerBudgets.DefaultProjectWallTimeMilliseconds));
            Assert.That(ComputeSha256(await File.ReadAllBytesAsync(path, TestContext.CurrentContext.CancellationToken)), Is.EqualTo(hash));
        }
    }

    private static string ComputeSha256(ReadOnlySpan<byte> bytes)
    {
        return string.Concat(SHA256.HashData(bytes).Select(static value => value.ToString("x2", CultureInfo.InvariantCulture)));
    }
}
