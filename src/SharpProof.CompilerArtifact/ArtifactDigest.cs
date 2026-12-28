using System.Collections.Immutable;
using SharpProof.Worker.Protocol;

namespace SharpProof.CompilerArtifact;

internal static class ArtifactDigest
{
    internal static string Compute(ImmutableArray<byte> canonicalArtifactBytes)
    {
        RepositoryParameterGuard.ThrowIfMissing(canonicalArtifactBytes.IsDefault, nameof(canonicalArtifactBytes));
        return WorkerProtocolJson.ComputeSha256(canonicalArtifactBytes);
    }
}
