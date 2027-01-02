using System.Text;
using SharpProof.CompilerArtifact;
using SharpProof.Specs;
using SharpProof.Worker.Protocol;

namespace SharpProof.Tool;

internal sealed class EvidenceSet
{
    internal EvidenceSet(WorkerVerifyResponse response, WorkerVerifyRequest request, CompilerManifestArtifact artifact)
    {
        ArgumentNullException.ThrowIfNull(response);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(artifact);
        Response = response;
        Request = request;
        Artifact = artifact;
    }

    internal WorkerVerifyResponse Response { get; }
    internal WorkerVerifyRequest Request { get; }
    internal CompilerManifestArtifact Artifact { get; }
    internal static async Task<WorkerVerifyResponse> LoadExplainableAsync(string resultPath, string? requestPath, string? manifestPath, CancellationToken cancellationToken)
        => (await LoadExplainableWithIdentityAsync(resultPath, requestPath, manifestPath, cancellationToken).ConfigureAwait(false)).Response;

    internal static async Task<(WorkerVerifyResponse Response, string? AssemblyIdentity, string? TargetFramework)> LoadExplainableWithIdentityAsync(string resultPath, string? requestPath, string? manifestPath, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(resultPath);
        var directory = Path.GetDirectoryName(Path.GetFullPath(resultPath))!;
        if (requestPath == null && manifestPath == null &&
            !File.Exists(Path.Combine(directory, "request.json")) &&
            !File.Exists(Path.Combine(directory, "compiler-manifest.json")))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var response = WorkerProtocolJson.DeserializeResponse(await ReadBoundedAsync(resultPath, WorkerProtocolJson.MaximumJsonBytes, cancellationToken).ConfigureAwait(false))
                ?? throw new InvalidDataException("The result is empty.");
            RequireValid(WorkerProtocolJson.Validate(response));
            return (response, null, null);
        }
        var evidence = await LoadAsync(resultPath, requestPath, manifestPath, cancellationToken).ConfigureAwait(false);
        return (evidence.Response, evidence.Artifact.Compilation.AssemblyIdentity, evidence.Artifact.Compilation.TargetFramework);
    }

    internal static async Task<EvidenceSet> LoadAsync(string resultPath, string? requestPath, string? manifestPath, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (manifestPath != null && string.IsNullOrWhiteSpace(manifestPath))
        { throw new ArgumentException("The manifest path must not be blank.", nameof(manifestPath)); }
        if (requestPath != null && string.IsNullOrWhiteSpace(requestPath))
        { throw new ArgumentException("The request path must not be blank.", nameof(requestPath)); }
        ArgumentException.ThrowIfNullOrWhiteSpace(resultPath);
        var directory = Path.GetDirectoryName(Path.GetFullPath(resultPath))!;
        requestPath ??= Path.Combine(directory, "request.json");
        manifestPath ??= Path.Combine(directory, "compiler-manifest.json");
        var response = WorkerProtocolJson.DeserializeResponse(await ReadBoundedAsync(resultPath, WorkerProtocolJson.MaximumJsonBytes, cancellationToken).ConfigureAwait(false)) ?? throw new InvalidDataException("The result is empty.");
        var request = WorkerProtocolJson.DeserializeRequest(await ReadBoundedAsync(requestPath, WorkerProtocolJson.MaximumJsonBytes, cancellationToken).ConfigureAwait(false)) ?? throw new InvalidDataException("The request is empty.");
        RequireValid(WorkerProtocolJson.Validate(request));
        RequireValid(WorkerProtocolJson.Validate(response));
        var bytes = await CompilerManifestArtifactFile.ReadAllBytesAsync(manifestPath, CompilerManifestArtifactFile.MaximumBytes, cancellationToken).ConfigureAwait(false);
        var digest = ArtifactDigest.Compute(bytes);
        if (!string.Equals(digest, request.CompilerManifest.Sha256, StringComparison.Ordinal))
        {
            throw new InvalidDataException("The compiler manifest does not match the request digest.");
        }

        var artifact = CompilerManifestArtifactJson.Deserialize(ToolDefaults.StrictUtf8NoBom.GetString(bytes.AsSpan()), cancellationToken);
        if (artifact.MaximumExpressionDepth != request.Budgets.MaximumExpressionDepth &&
            !(response.RunStatus == WorkerRunStatus.Failed && response.FailureReason == WorkerRunFailureReason.CompilerManifestMismatch &&
                response.ClaimResults.All(static result =>
                {
                    ArgumentNullException.ThrowIfNull(result);
                    return result.Outcome == WorkerClaimOutcome.Unknown;
                })))
        {
            throw new InvalidDataException("The compiler manifest expression-depth limit does not match the request.");
        }
        var versions = response.Summary.Versions;
        var inputHash = CompilerArtifactInputHash.Compute(request, digest, "SharpProof.Worker", versions.WorkerVersion, versions.WorkerBinarySha256, ApiSpecTable.DefaultTableIdentity, versions.ApiSpecVersion, versions.ApiSpecContentSha256);
        RequireValid(WorkerProtocolJson.ValidateForRequest(response, WorkerProtocolJson.ComputeRequestHash(request), inputHash, artifact.Manifest, request, versions));
        ValidateDescriptions(response, artifact, cancellationToken);
        return new(response, request, artifact);
    }

    internal static async Task<string> ReadBoundedAsync(string path, int maximumBytes, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumBytes);
        cancellationToken.ThrowIfCancellationRequested();

        var info = new FileInfo(path);
        if (!info.Exists || info.LinkTarget != null || info.Length is <= 0 || info.Length > maximumBytes)
        {
            throw new InvalidDataException("Required evidence must be a nonempty regular file within the size limit: " + Path.GetFileName(path));
        }

        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.Asynchronous | FileOptions.SequentialScan);
        return await ReadBoundedAsync(stream, checked((int)info.Length), maximumBytes, cancellationToken).ConfigureAwait(false);
    }

    internal static async Task<string> ReadBoundedAsync(Stream stream, int expectedLength, int maximumBytes, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumBytes);
        cancellationToken.ThrowIfCancellationRequested();
        if (expectedLength <= 0 || expectedLength > maximumBytes)
        {
            throw new InvalidDataException("Required evidence must have a nonempty observed length within the size limit.");
        }
        if (stream.Length != expectedLength)
        {
            throw new InvalidDataException("Evidence changed while opening it.");
        }

        var bytes = new byte[expectedLength];
        var offset = 0;
        while (offset < bytes.Length)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var read = await stream.ReadAsync(bytes.AsMemory(offset, Math.Min(64 * 1024, bytes.Length - offset)), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                throw new InvalidDataException("Evidence changed while reading it.");
            }
            offset += read;
        }
        cancellationToken.ThrowIfCancellationRequested();
        if (await stream.ReadAsync(new byte[1], cancellationToken).ConfigureAwait(false) != 0)
        {
            throw new InvalidDataException("Evidence changed while reading it.");
        }

        cancellationToken.ThrowIfCancellationRequested();
        return ToolDefaults.StrictUtf8NoBom.GetString(bytes.AsSpan());
    }

    private static void ValidateDescriptions(WorkerVerifyResponse response, CompilerManifestArtifact artifact, CancellationToken cancellationToken)
    {
        var claims = artifact.Manifest.Claims.ToDictionary(static claim =>
        {
            ArgumentNullException.ThrowIfNull(claim);
            return claim.ClaimId;
        }, StringComparer.Ordinal);
        var callables = artifact.Callables.ToDictionary(static callable =>
        {
            ArgumentNullException.ThrowIfNull(callable);
            return callable.CallableId;
        }, StringComparer.Ordinal);
        foreach (var result in response.ClaimResults)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ArgumentNullException.ThrowIfNull(result);
            var callable = callables[claims[result.ClaimId].CallableId];
            if (result.Presentation is { } presentation &&
                (callable.Presentation is not { } captured || presentation.Name != captured.Name ||
                    !presentation.ParameterNames.SequenceEqual(captured.ParameterNames, StringComparer.Ordinal)))
            {
                throw new InvalidDataException("The result presentation does not match the compiler manifest.");
            }
            if (result.Diagnostic is { } diagnostic && diagnostic != callable.Diagnostic)
            {
                throw new InvalidDataException("The result diagnostic context does not match the compiler manifest.");
            }
        }
    }

    private static void RequireValid(WorkerProtocolValidationResult validation)
    {
        if (!validation.IsValid)
        {
            throw new InvalidDataException("Evidence validation failed: " + string.Join(", ", validation.Errors.Select(static error =>
            {
                global::SharpProof.Internal.InputValidation.Require(error, nameof(error));
                return error.Code;
            })));
        }
    }
}
