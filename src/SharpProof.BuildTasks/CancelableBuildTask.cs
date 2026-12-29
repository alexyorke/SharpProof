using System.Collections.Immutable;
using Microsoft.Build.Framework;
using SharpProof.Host;

namespace SharpProof.BuildTasks;

public abstract class CancelableBuildTask : Microsoft.Build.Utilities.Task,
    ICancelableTask
{
    private Action? _cancelExecution;
    private bool _canceled;

    public sealed override bool Execute()
    {
        using var cancellation = new CancellationTokenSource();
        Action cancel = cancellation.Cancel;
        if (_canceled)
        {
            return false;
        }
        _cancelExecution = cancel;
        try
        {
            return ExecuteCore(cancellation.Token);
        }
        finally
        {
            if (ReferenceEquals(_cancelExecution, cancel))
            {
                _cancelExecution = null;
            }
        }
    }

    protected abstract bool ExecuteCore(CancellationToken cancellationToken);

    public void Cancel()
    {
        _canceled = true;
        _cancelExecution?.Invoke();
    }

    protected static ImmutableArray<string> Present(ImmutableArray<string?> paths)
    {
        if (paths.IsDefault)
        { throw new ArgumentNullException(nameof(paths)); }
        var present = ImmutableArray.CreateBuilder<string>();
        foreach (var path in paths)
        {
            if (!string.IsNullOrWhiteSpace(path))
            { present.Add(path!); }
        }
        return present.ToImmutable();
    }

    internal static string ResolveProjectRelativePath(
        string? projectDirectory,
        string path)
    {
        System.ArgumentNullException.ThrowIfNull(path);
        var root = Path.GetFullPath(
            string.IsNullOrWhiteSpace(projectDirectory)
                ? Environment.CurrentDirectory
                : projectDirectory);
        return ResolveProjectRelativePathFromRoot(root, path);
    }

    internal static string ResolveProjectRelativePathFromRoot(
        string projectRoot,
        string path)
    {
        System.ArgumentNullException.ThrowIfNull(path);
        System.ArgumentNullException.ThrowIfNull(projectRoot);
        return Path.GetFullPath(
            Path.IsPathRooted(path)
                ? path
                : Path.Combine(projectRoot, path));
    }
}
