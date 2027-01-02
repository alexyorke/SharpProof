using System.Diagnostics;
using System.Text;
using Microsoft.Build.Framework;
using SharpProof.Host;
using SharpProof.Worker.Protocol;

namespace SharpProof.BuildTasks;

public sealed class RunVerifier : Microsoft.Build.Utilities.Task,
    ICancelableTask, IDisposable
{
    internal const int LauncherProcessReserveMilliseconds = PublicationLease.TimeoutMilliseconds;
    internal const int MaximumCapturedOutputCharacters = 1_048_576;
    internal const int OutputDrainMilliseconds = 2000;
    private const int StructuredRefutedFailureExitCode = 5;
    private const int StructuredSemanticFailureExitCode = 6;
    private const int InvalidInputExitCode = 2;
    private const int PublicationFailureExitCode = 3;
    private readonly CancellationTokenSource _cancellation = new();
    private Action? _cancelProcess;

    [Required]
    public string Executable { get; set; } = string.Empty;

    [Required]
    public ITaskItem[] Arguments { get; set; } = [];

    [Required]
    public string WorkingDirectory { get; set; } = string.Empty;

    public int ProjectWallTimeMilliseconds { get; set; } = WorkerBudgets.DefaultProjectWallTimeMilliseconds;

    public int TerminationGraceMilliseconds { get; set; } = WorkerLauncherDefaults.TerminationGraceMilliseconds;

    internal int ProcessReserveMilliseconds { get; set; } = LauncherProcessReserveMilliseconds;

    public string NativeCacheDirectory { get; set; } = string.Empty;

    internal Func<Process, int, Task<bool>> WaitForExitAfterTerminationAsync { get; set; } =
        static async (process, milliseconds) =>
        {
            using var termination = new CancellationTokenSource(milliseconds);
            return await WaitForExitAsync(process, milliseconds, termination.Token).ConfigureAwait(false);
        };

    [Output]
    public int ExitCode { get; set; }

    [Output]
    public bool HasStructuredError { get; set; }

    public void Dispose()
    {
        _cancellation.Dispose();
    }

    public override bool Execute() => ExecuteAsync().GetAwaiter().GetResult();

    internal async Task<bool> ExecuteAsync()
    {
        HasStructuredError = false;
        ExitCode = 0;
        using var process = new Process();
        try
        {
            await ContainerContract.ValidateRequiredAsync(_cancellation.Token).ConfigureAwait(false);
            var timeout = ComputeProcessTimeout(
                ProjectWallTimeMilliseconds,
                TerminationGraceMilliseconds,
                ProcessReserveMilliseconds);
            var operation = Stopwatch.StartNew();
            var executable = ResolveDotNetHost(Executable);
            process.StartInfo = new ProcessStartInfo
            {
                FileName = executable,
                WorkingDirectory = Path.GetFullPath(WorkingDirectory),
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            TrustedChildEnvironment.Apply(process.StartInfo, executable);
            if (!string.IsNullOrWhiteSpace(NativeCacheDirectory))
            {
                try
                {
                    process.StartInfo.Environment[HostEnvironmentVariables.NativeCacheDir] =
                        NativeStagingDirectory.ValidateRootPath(NativeCacheDirectory);
                }
                catch (ArgumentException exception)
                {
                    ExitCode = InvalidInputExitCode;
                    Log.LogMessage(MessageImportance.High, "SharpProof native cache directory is invalid: {0}: {1}",
                        exception.GetType().Name, exception.Message);
                    return true;
                }
            }
            var childArguments = Arguments.Select(argument => argument.ItemSpec).ToArray();
            VerificationPublication? publication;
            try
            {
                publication = VerificationPublication.Prepare(childArguments, process.StartInfo.WorkingDirectory);
            }
            catch (ArgumentException exception)
            {
                ExitCode = InvalidInputExitCode;
                Log.LogMessage(MessageImportance.High, BuildTaskResources.GetString(nameof(BuildTaskResources.RunVerifier_InvalidInput)),
                    exception.GetType().Name, exception.Message);
                return true;
            }
            foreach (var argument in childArguments)
            {
                process.StartInfo.ArgumentList.Add(argument);
            }

            System.Threading.Tasks.Task<string> standardOutput;
            System.Threading.Tasks.Task<string> standardError;
            using var readers = CancellationTokenSource.CreateLinkedTokenSource(_cancellation.Token);
            if (_cancellation.IsCancellationRequested)
            {
                ExitCode = -1;
                return true;
            }
            _ = process.Start();
            _cancelProcess = () => Kill(process);
            standardOutput = ReadBoundedAsync(process.StandardOutput, readers.Token);
            standardError = ReadBoundedAsync(process.StandardError, readers.Token);

            var exited = await WaitForExitAsync(process, timeout, _cancellation.Token).ConfigureAwait(false);
            if (!exited)
            {
                Kill(process);
            }
            if (!await WaitForExitAfterTerminationAsync(process, TerminationGraceMilliseconds).ConfigureAwait(false))
            {
                Log.LogMessage(
                    MessageImportance.High,
                    BuildTaskResources.GetString(nameof(BuildTaskResources.RunVerifier_ProcessAbandoned)));
            }
            var drain = Task.WhenAll(standardOutput, standardError);
            var drainTimeout = TimeSpan.FromMilliseconds(OutputDrainMilliseconds);
            try
            {
                await drain.WaitAsync(drainTimeout).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                Log.LogMessage(
                    MessageImportance.High,
                    BuildTaskResources.GetString(nameof(BuildTaskResources.RunVerifier_OutputDiscarded)));
                readers.Cancel();
                try { await drain.WaitAsync(drainTimeout).ConfigureAwait(false); }
                catch (TimeoutException) {  }
            }
            var output = standardOutput.IsCompletedSuccessfully ? await standardOutput.ConfigureAwait(false) : string.Empty;
            var error = standardError.IsCompletedSuccessfully ? await standardError.ConfigureAwait(false) : string.Empty;
            if (!string.IsNullOrWhiteSpace(output))
            {
                Log.LogMessage(MessageImportance.High, "{0}", publication == null ? output :
                    output.Replace("SharpProof evidence:", "SharpProof staged evidence:", StringComparison.Ordinal));
            }
            if (!string.IsNullOrWhiteSpace(error))
            {
                LogStandardError(error);
            }

            ExitCode = _cancellation.IsCancellationRequested
                ? -1
                : exited
                    ? process.ExitCode
                    : LinuxProcessControlConstants.TimeoutExitCode;
            if (publication != null && ExitCode is 0 or StructuredRefutedFailureExitCode or StructuredSemanticFailureExitCode)
            {
                using var publicationDeadline = CancellationTokenSource.CreateLinkedTokenSource(_cancellation.Token);
                if (timeout != Timeout.Infinite)
                {
                    var remaining = timeout - operation.ElapsedMilliseconds;
                    if (remaining <= 0)
                    { throw new TimeoutException("Verification publication exceeded the process deadline."); }
                    publicationDeadline.CancelAfter(TimeSpan.FromMilliseconds(remaining));
                }
                try
                {
                    await publication.PublishAsync(publicationDeadline.Token).ConfigureAwait(false);
                    Log.LogMessage(MessageImportance.High, "{0}", publication.PublishedEvidenceMessage());
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
                {
                    ExitCode = PublicationFailureExitCode;
                    Log.LogMessage(MessageImportance.High, BuildTaskResources.GetString(nameof(BuildTaskResources.RunVerifier_PublicationFailed)));
                }
            }
        }
        catch (OperationCanceledException)
        {
            Kill(process);
            ExitCode = _cancellation.IsCancellationRequested ? -1 : LinuxProcessControlConstants.TimeoutExitCode;
        }
        catch (TimeoutException)
        {
            Kill(process);
            ExitCode = LinuxProcessControlConstants.TimeoutExitCode;
        }
        catch (Exception exception)
        {
            Kill(process);
            ExitCode = -1;
            Log.LogMessage(
                MessageImportance.High,
                BuildTaskResources.GetString(nameof(BuildTaskResources.RunVerifier_LaunchFailed)),
                exception.GetType().Name,
                exception.Message);
        }
        finally
        {
            _cancelProcess = null;
        }

        HasStructuredError &=
            ExitCode is StructuredRefutedFailureExitCode or
                StructuredSemanticFailureExitCode;
        return true;
    }

    public void Cancel()
    {
        _cancellation.Cancel();
        _cancelProcess?.Invoke();
    }

    internal static int ComputeProcessTimeout(
        int projectWallTimeMilliseconds,
        int terminationGraceMilliseconds) =>
        ComputeProcessTimeout(
            projectWallTimeMilliseconds,
            terminationGraceMilliseconds,
            LauncherProcessReserveMilliseconds);

    internal static int ComputeProcessTimeout(
        int projectWallTimeMilliseconds,
        int terminationGraceMilliseconds,
        int launcherProcessReserveMilliseconds)
    {
#if NET8_0_OR_GREATER
        ArgumentOutOfRangeException.ThrowIfNegative(projectWallTimeMilliseconds);
        ArgumentOutOfRangeException.ThrowIfLessThan(terminationGraceMilliseconds, 1);
        ArgumentOutOfRangeException.ThrowIfNegative(launcherProcessReserveMilliseconds);
#else
        if (projectWallTimeMilliseconds < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(projectWallTimeMilliseconds));
        }
        if (terminationGraceMilliseconds < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(terminationGraceMilliseconds));
        }
        if (launcherProcessReserveMilliseconds < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(launcherProcessReserveMilliseconds));
        }
#endif
        if (projectWallTimeMilliseconds == 0)
        {
            return Timeout.Infinite;
        }
        return checked(
            projectWallTimeMilliseconds +
            terminationGraceMilliseconds +
            launcherProcessReserveMilliseconds);
    }

    internal void LogStandardError(string standardError)
    {
        System.ArgumentNullException.ThrowIfNull(standardError);
        using var reader = new StringReader(standardError);
        while (reader.ReadLine() is { } line)
        {
            if (VerifierDiagnosticTransport.TryDeserialize(line, out var diagnostic))
            {
                LogStructuredDiagnostic(diagnostic);
            }
            else if (!string.IsNullOrWhiteSpace(line))
            {
                Log.LogMessage(MessageImportance.High, "{0}", line);
            }
        }
    }

    internal static string ResolveDotNetHost(string executable)
    {
        ArgumentNullException.ThrowIfNull(executable);
        return ResolveDotNetHost(executable, Environment.ProcessPath,
            typeof(object).Assembly.Location, System.Reflection.Assembly.GetEntryAssembly()?.Location);
    }

    internal static string ResolveDotNetHost(
        string executable, string? currentProcessPath, string runtimeAssemblyPath, string? entryAssemblyPath)
    {
        ArgumentNullException.ThrowIfNull(executable);
        ArgumentNullException.ThrowIfNull(runtimeAssemblyPath);
        if (string.IsNullOrWhiteSpace(executable))
        {
            throw new InvalidOperationException(
                "SharpProof verifier host must name the direct dotnet muxer.");
        }

        var currentHost = currentProcessPath ??
            throw new InvalidOperationException(
                "SharpProof verifier could not identify its current dotnet muxer.");
        var trusted = DotNetMuxer.IsFileName(Path.GetFileName(currentHost), OperatingSystem.IsWindows())
            ? ValidateDotNetInstallation(currentHost)
            : ResolveMSBuildRuntimeMuxer(currentHost, runtimeAssemblyPath, entryAssemblyPath);
        if (string.Equals(executable, "dotnet", StringComparison.Ordinal))
        {
            return trusted;
        }
        var configured = ValidateDotNetInstallation(executable);
        if (!string.Equals(configured, trusted,
                DotNetMuxer.PathComparison(OperatingSystem.IsWindows())))
        {
            throw new InvalidOperationException(
                "SharpProof verifier host must match the trusted current dotnet muxer.");
        }
        return configured;
    }

    private static string ResolveMSBuildRuntimeMuxer(
        string currentProcessPath, string runtimeAssemblyPath, string? entryAssemblyPath)
    {
        var isWindows = OperatingSystem.IsWindows();
        var comparison = DotNetMuxer.PathComparison(isWindows);
        if (!Path.IsPathFullyQualified(currentProcessPath) ||
            !string.Equals(Path.GetFileName(currentProcessPath), isWindows ? "MSBuild.exe" : "MSBuild", comparison) ||
            !Path.IsPathFullyQualified(runtimeAssemblyPath) ||
            string.IsNullOrWhiteSpace(entryAssemblyPath) || !Path.IsPathFullyQualified(entryAssemblyPath))
        {
            throw new InvalidOperationException("SharpProof verifier host must name the direct dotnet muxer or its SDK MSBuild task host.");
        }

        var coreLibrary = CanonicalInstallationFile(runtimeAssemblyPath);
        var framework = new FileInfo(coreLibrary).Directory?.Parent;
        var shared = framework?.Parent;
        var installation = shared?.Parent;
        if (!string.Equals(Path.GetFileName(coreLibrary), "System.Private.CoreLib.dll", comparison) ||
            framework?.Name != "Microsoft.NETCore.App" || shared?.Name != "shared" || installation is null)
        {
            throw new InvalidOperationException("SharpProof verifier task host must use an installed shared .NET runtime.");
        }

        var appHost = CanonicalInstallationFile(currentProcessPath);
        var entryAssembly = CanonicalInstallationFile(entryAssemblyPath);
        var sdkDirectory = new FileInfo(appHost).Directory;
        var sdkCollection = sdkDirectory?.Parent;
        if (!string.Equals(Path.GetFileName(appHost), isWindows ? "MSBuild.exe" : "MSBuild", comparison) ||
            sdkCollection?.Name != "sdk" ||
            !string.Equals(sdkCollection.Parent?.FullName, installation.FullName, comparison) ||
            !string.Equals(entryAssembly, Path.Combine(sdkDirectory!.FullName, "MSBuild.dll"), comparison))
        {
            throw new InvalidOperationException("SharpProof verifier task host must belong to its shared runtime's SDK installation.");
        }

        var muxer = ValidateDotNetInstallation(CanonicalInstallationFile(
            Path.Combine(installation.FullName, isWindows ? "dotnet.exe" : "dotnet")));
        if (!string.Equals(Path.GetDirectoryName(muxer), installation.FullName, comparison))
        {
            throw new InvalidOperationException("SharpProof verifier task host muxer must belong to its shared runtime installation.");
        }
        return muxer;
    }

    private static string CanonicalInstallationFile(string path)
    {
        var file = new FileInfo(PublicationLease.CanonicalMember(path, isWindows: false));
        if (!file.Exists)
        {
            throw new InvalidOperationException("SharpProof verifier runtime installation members must exist.");
        }
        return file.ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? file.FullName;
    }

    private static async Task<bool> WaitForExitAsync(Process process, int timeoutMilliseconds, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (timeoutMilliseconds != Timeout.Infinite)
        {
            deadline.CancelAfter(timeoutMilliseconds);
        }
        try
        {
            await process.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            return false;
        }
    }

    private static void Kill(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception exception) when (
            exception is InvalidOperationException or
                System.ComponentModel.Win32Exception or NotSupportedException)
        {
        }
    }

    private static async System.Threading.Tasks.Task<string> ReadBoundedAsync(
        TextReader reader, CancellationToken cancellationToken)
    {
        var captured = new StringBuilder();
        var buffer = new char[4096];
        int count;
        try
        {
            while ((count = await reader.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false)) > 0)
            {
                var room = MaximumCapturedOutputCharacters - captured.Length;
                if (room > 0)
                {
                    captured.Append(buffer, 0, Math.Min(room, count));
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        return captured.ToString();
    }

    private void LogStructuredDiagnostic(VerifierDiagnostic diagnostic)
    {
        if (diagnostic.Severity == "error")
        {
            HasStructuredError = true;
            Log.LogError(
                string.Empty, diagnostic.Code, string.Empty, HelpLink(diagnostic.Code), diagnostic.File,
                diagnostic.Line, diagnostic.Column, 0, 0, diagnostic.Message);
            return;
        }

        Log.LogWarning(
            string.Empty, diagnostic.Code, string.Empty, HelpLink(diagnostic.Code), diagnostic.File,
            diagnostic.Line, diagnostic.Column, 0, 0, diagnostic.Message);
    }

    internal static string HelpLink(string code)
    {
        System.ArgumentNullException.ThrowIfNull(code);
        return code.Length == 6 && code.StartsWith("SP", StringComparison.Ordinal) &&
            code[2] is >= '0' and <= '9' && code[3] is >= '0' and <= '9' &&
            code[4] is >= '0' and <= '9' && code[5] is >= '0' and <= '9'
            ? string.Concat(
                "https://github.com/alexyorke/SharpProof/blob/master/docs/diagnostic-examples.md#sp", code.AsSpan(2))
            : string.Empty;
    }

    private static string ValidateDotNetInstallation(string candidate)
    {
        if (!Path.IsPathRooted(candidate) ||
            !DotNetMuxer.IsFileName(Path.GetFileName(candidate), OperatingSystem.IsWindows()))
        {
            throw new InvalidOperationException(
                "SharpProof verifier host must name the direct dotnet muxer.");
        }
        var resolved = Path.GetFullPath(
            new FileInfo(candidate).ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? candidate);
        var directoryPath = Path.GetDirectoryName(resolved);
        if (!File.Exists(resolved) ||
            string.IsNullOrEmpty(directoryPath) ||
            !Directory.Exists(Path.Combine(directoryPath, "host", "fxr")))
        {
            throw new InvalidOperationException(
                "SharpProof verifier host must be a complete dotnet installation.");
        }
        return resolved;
    }
}
