using System.Collections.Immutable;
using Microsoft.Build.Framework;
using SharpProof.Host;

namespace SharpProof.BuildTasks;

public sealed class ResetPublishedVerification : CancelableBuildTask
{
    [Required]
    public string RequestPath { get; set; } = string.Empty;

    [Required]
    public string ResultPath { get; set; } = string.Empty;

    [Required]
    public string ManifestPath { get; set; } = string.Empty;

    public string? SarifPath { get; set; }

    public string? ProjectDirectory { get; set; }

    public string? WorkerPath { get; set; }

    public string? CompilerManifestStagingPath { get; set; }

    public string? CompilerCaptureRequestPath { get; set; }

    protected override bool ExecuteCore(CancellationToken cancellationToken) =>
        ExecuteAsync(cancellationToken).GetAwaiter().GetResult();

    internal async Task<bool> ExecuteAsync(CancellationToken cancellationToken)
    {
        try
        {
            var paths = Present([RequestPath, ResultPath, ManifestPath, SarifPath])
                .Select(path => ResolveProjectRelativePath(ProjectDirectory, path)).ToImmutableArray();
            var capturePaths = Present([CompilerManifestStagingPath, CompilerCaptureRequestPath,
                string.IsNullOrWhiteSpace(CompilerCaptureRequestPath) ? null : CompilerCaptureRequestPath + ".completed"])
                .Select(path => ResolveProjectRelativePath(ProjectDirectory, path));
            var allPaths = paths.Concat(capturePaths).ToImmutableArray();
            PublicationPaths.ValidateWorkerRuntime(allPaths, string.IsNullOrWhiteSpace(WorkerPath)
                ? null : ResolveProjectRelativePath(ProjectDirectory, WorkerPath));
            await using var lease = await PublicationLease.AcquireAsync(paths, cancellationToken).ConfigureAwait(false);
            foreach (var path in allPaths)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (Exception exception) when (exception is
            ArgumentException or IOException or UnauthorizedAccessException)
        {
            Log.LogErrorFromException(exception, showStackTrace: false);
            return false;
        }
    }

}
