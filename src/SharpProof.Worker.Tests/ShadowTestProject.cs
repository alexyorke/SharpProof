using System.Collections.Immutable;
using System.Text;
using NUnit.Framework;
using SharpProof.CompilerArtifact;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

internal sealed class ShadowTestProject : IDisposable
{
    internal const string IdentitySource = """
        using SharpProof.Attributes;
        public static class Subject { public static int Target(int x, int unused) {
            Contract.Ensures(Contract.Result<int>() == Contract.Old(x));
            return x;
        } }
        """;

    private readonly TempDirectory _directory;
    internal CompilerManifestArtifact Artifact { get; }
    internal WorkerVerifyRequest Request { get; }
    internal WorkerInputSnapshot Snapshot { get; }

    private ShadowTestProject(
        TempDirectory directory,
        CompilerManifestArtifact artifact,
        WorkerVerifyRequest request,
        WorkerInputSnapshot snapshot
    )
    {
        _directory = directory;
        Artifact = artifact;
        Request = request;
        Snapshot = snapshot;
    }

    internal static Task<ShadowTestProject> CreateAsync(string source, bool cacheEnabled = false)
    {
        ArgumentNullException.ThrowIfNull(source);
        return CreateAsync(CompilerTotalCallableArtifactTests.CreateArtifact(source), cacheEnabled);
    }

    internal static async Task<ShadowTestProject> CreateAsync(CompilerManifestArtifact artifact, bool cacheEnabled = false)
    {
        ArgumentNullException.ThrowIfNull(artifact);
        var directory = new TempDirectory("sharpproof-shadow-");
        try
        {
            var token = TestContext.CurrentContext.CancellationToken;
            artifact = artifact with { Compilation = artifact.Compilation with { ProjectDirectory = directory.FullName } };
            var bytes = Encoding
                .UTF8.GetBytes(CompilerManifestArtifactJson.SerializeProducerValidated(artifact, cancellationToken: token))
                .ToImmutableArray();
            var path = Path.Combine(directory.FullName, "compiler-manifest.json");
            await File.WriteAllBytesAsync(path, bytes.AsMemory(), token);
            var request = new WorkerVerifyRequest
            {
                CompilerManifest = new WorkerFileReference { Path = path, Sha256 = WorkerProtocolJson.ComputeSha256(bytes) },
                Cache = new WorkerCacheOptions { Enabled = cacheEnabled, Directory = Path.Combine(directory.FullName, "cache") },
                Budgets = new WorkerBudgets(),
            };
            var snapshot = await WorkerInputSnapshot.LoadAsync(request, await WorkerCacheIdentity.GetCurrentAsync(), token);
            // Verification must reuse the immutable snapshot even after a cache hit.
            File.Delete(path);
            return new ShadowTestProject(directory, artifact, request, snapshot);
        }
        catch
        {
            directory.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        _directory.Dispose();
    }

    internal WorkerInputSnapshot Bind()
    {
        return ArtifactValidator.Bind(
            Request,
            new ValidatedArtifact(Snapshot.CompilerManifest, Snapshot.Callables, Snapshot.ArtifactDigest),
            Snapshot.Identity
        );
    }
}
