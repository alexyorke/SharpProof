using System.Collections.Immutable;
using SharpProof.Host;

namespace SharpProof.Worker;

internal sealed partial record WorkerInputSnapshot
{
    internal const string ManifestUnavailable = "The compiler manifest is unavailable.";
    internal const string ManifestInvalid = "The compiler manifest is invalid.";
    internal static async Task<WorkerInputSnapshot> LoadAsync(WorkerVerifyRequest request,
        WorkerCacheIdentity cacheIdentity, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(cacheIdentity);
        cancellationToken.ThrowIfCancellationRequested();
        var manifestPath = Path.GetFullPath(request.CompilerManifest.Path);
        ImmutableArray<byte> manifestBytes;
        try
        {
            manifestBytes = await CompilerManifestArtifactFile.ReadAllBytesAsync(
                manifestPath, maximumBytes: CompilerManifestArtifactFile.MaximumBytes,
                cancellationToken: cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
        }
        catch (Exception exception) when (exception is
            IOException or InvalidDataException or UnauthorizedAccessException)
        {
            throw new IOException(
                exception is InvalidDataException
                    ? ManifestInvalid
                    : ManifestUnavailable,
                exception);
        }
        ValidatedArtifact artifact;
        try
        {
            artifact = ArtifactValidator.Decode(manifestBytes,
                request.CompilerManifest.Sha256, cancellationToken);
        }
        catch (Exception exception) when (exception is
            JsonException or InvalidDataException or DecoderFallbackException)
        {
            throw new IOException(ManifestInvalid, exception);
        }
        cancellationToken.ThrowIfCancellationRequested();
        return ArtifactValidator.Bind(request, artifact, cacheIdentity);
    }
}

internal sealed class WorkerCacheIdentity(
    string toolIdentity, string toolVersion, string workerBinarySha256,
    string apiSpecIdentity, string apiSpecVersion, string apiSpecContentSha256)
{
    internal const string CurrentToolIdentity = "SharpProof.Worker";
    private static WorkerCacheIdentity? s_current;

    internal static async Task<WorkerCacheIdentity> GetCurrentAsync(CancellationToken cancellationToken)
    {
        if (s_current != null)
        {
            return s_current;
        }
        using var identityTimeout = cancellationToken.IsCancellationRequested
            ? new CancellationTokenSource(TimeSpan.FromSeconds(10))
            : CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        return s_current ??= await CreateCurrentAsync(identityTimeout.Token).ConfigureAwait(false);
    }

    private static async Task<WorkerCacheIdentity> CreateCurrentAsync(CancellationToken cancellationToken)
    {
        var z3Sha256 = await ContainerContract.GetZ3LibrarySha256RequiredAsync(cancellationToken).ConfigureAwait(false);
        var digest = await WorkerBinaryIdentity.ComputeSha256Async(
            typeof(SharpProofWorker).Assembly.Location,
            cancellationToken,
            z3Sha256).ConfigureAwait(false);
        return new WorkerCacheIdentity(CurrentToolIdentity, ReadToolVersion(), digest,
            ApiSpecTable.DefaultTableIdentity, ApiSpecTable.DefaultTableVersion, ApiSpecTable.Default.ContentSha256);
    }

    internal WorkerVersionSummary Versions() => new()
    {
        WorkerVersion = ToolVersion,
        ApiSpecVersion = ApiSpecVersion,
        WorkerBinarySha256 = WorkerBinarySha256,
        ApiSpecContentSha256 = ApiSpecContentSha256
    };

    internal string ToolIdentity { get; } = Required(toolIdentity, nameof(toolIdentity));
    internal string ToolVersion { get; } = Required(toolVersion, nameof(toolVersion));
    internal string WorkerBinarySha256 { get; } = RequiredSha256(workerBinarySha256, nameof(workerBinarySha256));
    internal string ApiSpecIdentity { get; } = Required(apiSpecIdentity, nameof(apiSpecIdentity));
    internal string ApiSpecVersion { get; } = Required(apiSpecVersion, nameof(apiSpecVersion));
    internal string ApiSpecContentSha256 { get; } = RequiredSha256(apiSpecContentSha256, nameof(apiSpecContentSha256));
    private static string ReadToolVersion()
    {
        return typeof(SharpProofWorker).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ??
            throw new InvalidOperationException("The worker tool version is unavailable.");
    }

    private static string Required(string value, string parameterName)
    {
        return !string.IsNullOrWhiteSpace(value) ? value :
            throw new ArgumentException("Cache identity values cannot be blank.", parameterName);
    }

    private static string RequiredSha256(string value, string parameterName)
    {
        return WorkerProtocolJson.IsSha256(value) ? value :
            throw new ArgumentException("Cache identity digests must be SHA-256 values.", parameterName);
    }
}
