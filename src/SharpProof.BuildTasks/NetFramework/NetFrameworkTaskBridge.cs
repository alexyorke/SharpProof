using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using Microsoft.Build.Framework;

namespace SharpProof.BuildTasks;

internal static class NetFrameworkTaskHost
{
    internal static bool ExecuteOutOfProcess(
        Microsoft.Build.Utilities.Task task,
        string taskName,
        IDictionary<string, string?> properties,
        IDictionary<string, ITaskItem[]>? items,
        out Dictionary<string, string> outputs,
        Action<Process>? onProcessStarted = null)
    {
        task = task ?? throw new ArgumentNullException(nameof(task));
        taskName = taskName ?? throw new ArgumentNullException(nameof(taskName));
        properties = properties ?? throw new ArgumentNullException(nameof(properties));
        outputs = new Dictionary<string, string>(StringComparer.Ordinal);
        var assemblyDir = Path.GetDirectoryName(typeof(NetFrameworkTaskHost).Assembly.Location);
        if (string.IsNullOrEmpty(assemblyDir))
        {
            task.Log.LogError(BuildTaskResources.GetString(nameof(BuildTaskResources.NetFramework_MissingPackageDir)));
            return false;
        }

        var toolsRoot = Path.GetDirectoryName(assemblyDir);
        var workerPath = Path.Combine(toolsRoot ?? assemblyDir, "net8", "SharpProof.Worker.dll");
        if (!File.Exists(workerPath))
        {
            workerPath = Path.Combine(toolsRoot ?? assemblyDir, "net6", "SharpProof.Worker.dll");
        }
        if (!File.Exists(workerPath))
        {
            workerPath = Path.Combine(toolsRoot ?? assemblyDir, "net10", "SharpProof.Worker.dll");
        }
        if (!File.Exists(workerPath))
        {
            task.Log.LogError(BuildTaskResources.GetString(nameof(BuildTaskResources.NetFramework_MissingWorker)));
            return false;
        }

        var tempDir = Path.Combine(Path.GetTempPath(), "sharpproof-msbuild-bridge-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var requestPath = Path.Combine(tempDir, "request.txt");
        var responsePath = Path.Combine(tempDir, "response.txt");
        try
        {
            var lines = new List<string>();
            foreach (var pair in properties)
            {
                if (!string.IsNullOrEmpty(pair.Value))
                {
                    lines.Add(pair.Key + "=" + Escape(pair.Value!));
                }
            }
            if (items != null)
            {
                foreach (var pair in items)
                {
                    if (pair.Value == null)
                    {
                        continue;
                    }
                    foreach (var item in pair.Value)
                    {
                        if (item != null && !string.IsNullOrEmpty(item.ItemSpec))
                        {
                            lines.Add("ITEM:" + pair.Key + "=" + Escape(item.ItemSpec));
                        }
                    }
                }
            }
            File.WriteAllLines(requestPath, lines, new UTF8Encoding(false));

            var taskArgs = "--msbuild-task " + Quote(taskName) + " " + Quote(requestPath) + " " + Quote(responsePath);
            var bundledWorker = ResolveBundledWorkerPath(toolsRoot ?? assemblyDir);
            var preferBundled = string.Equals(Environment.GetEnvironmentVariable(SharpProof.Host.HostEnvironmentVariables.PreferBundledWorker), "1", StringComparison.Ordinal);

            var dotnetHost = Environment.GetEnvironmentVariable(SharpProof.Host.HostEnvironmentVariables.DotNetHostPath);
            if (string.IsNullOrWhiteSpace(dotnetHost) && Environment.Is64BitOperatingSystem && !Environment.Is64BitProcess)
            {
                var programFiles64 = Environment.GetEnvironmentVariable("ProgramW6432");
                if (!string.IsNullOrWhiteSpace(programFiles64))
                {
                    var candidate = Path.Combine(programFiles64, "dotnet", "dotnet.exe");
                    if (File.Exists(candidate))
                    {
                        dotnetHost = candidate;
                    }
                }
            }
            if (string.IsNullOrWhiteSpace(dotnetHost))
            {
                dotnetHost = "dotnet";
            }

            using var process = new Process();
            if (preferBundled && bundledWorker != null)
            {
                process.StartInfo = CreateStartInfo(bundledWorker, taskArgs);
            }
            else
            {
                process.StartInfo = CreateStartInfo(dotnetHost, Quote(workerPath) + " " + taskArgs);
            }

            var started = false;
            try
            {
                started = process.Start();
            }
            catch (System.ComponentModel.Win32Exception) when (!preferBundled && bundledWorker != null)
            {
                process.StartInfo = CreateStartInfo(bundledWorker, taskArgs);
                started = process.Start();
            }
            if (!started)
            {
                task.Log.LogError(BuildTaskResources.GetString(nameof(BuildTaskResources.NetFramework_StartFailed)), taskName);
                return false;
            }
            onProcessStarted?.Invoke(process);
            var output = process.StandardOutput.ReadToEndAsync();
            var errors = process.StandardError.ReadToEndAsync();
            process.WaitForExit();
            var streams = System.Threading.Tasks.Task.WhenAll(output, errors).GetAwaiter().GetResult();

            if (!File.Exists(responsePath))
            {
                task.Log.LogError(BuildTaskResources.GetString(nameof(BuildTaskResources.NetFramework_TaskFailed)),
                    taskName, process.ExitCode, streams[0].Trim(), streams[1].Trim());
                return false;
            }

            var succeeded = process.ExitCode == 0;
            foreach (var line in File.ReadAllLines(responsePath, Encoding.UTF8))
            {
                if (line.StartsWith("SUCCEEDED=", StringComparison.Ordinal))
                {
                    succeeded &= string.Equals(line.Substring(10), "true", StringComparison.OrdinalIgnoreCase);
                }
                else if (line.StartsWith("OUT:", StringComparison.Ordinal))
                {
                    var eq = line.IndexOf('=');
                    if (eq > 4)
                    {
                        outputs[line.Substring(4, eq - 4)] = line.Substring(eq + 1);
                    }
                }
                else if (line.StartsWith("MSG:", StringComparison.Ordinal))
                {
                    task.Log.LogMessage(MessageImportance.High, "{0}", Unescape(line.Substring(4)));
                }
                else if (line.StartsWith("ERR\t", StringComparison.Ordinal))
                {
                    var parts = line.Split('\t');
                    if (parts.Length >= 6)
                    {
                        _ = int.TryParse(parts[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out var lineNum);
                        _ = int.TryParse(parts[4], NumberStyles.Integer, CultureInfo.InvariantCulture, out var colNum);
                        task.Log.LogError(null, Unescape(parts[1]), null, Unescape(parts[2]), lineNum, colNum, 0, 0, "{0}", Unescape(parts[5]));
                    }
                }
                else if (line.StartsWith("WRN\t", StringComparison.Ordinal))
                {
                    var parts = line.Split('\t');
                    if (parts.Length >= 6)
                    {
                        _ = int.TryParse(parts[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out var lineNum);
                        _ = int.TryParse(parts[4], NumberStyles.Integer, CultureInfo.InvariantCulture, out var colNum);
                        task.Log.LogWarning(null, Unescape(parts[1]), null, Unescape(parts[2]), lineNum, colNum, 0, 0, "{0}", Unescape(parts[5]));
                    }
                }
            }
            return succeeded && !task.Log.HasLoggedErrors;
        }
        finally
        {
            try
            {
                if (Directory.Exists(tempDir))
                {
                    Directory.Delete(tempDir, recursive: true);
                }
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    private static ProcessStartInfo CreateStartInfo(string fileName, string arguments)
    {
        return new ProcessStartInfo
        {
            FileName = fileName,
            Arguments = arguments,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
    }

    private static string? ResolveBundledWorkerPath(string toolsRoot)
    {
        var overridePath = Environment.GetEnvironmentVariable(SharpProof.Host.HostEnvironmentVariables.BundledWorkerPath);
        if (!string.IsNullOrWhiteSpace(overridePath) && File.Exists(overridePath))
        {
            return overridePath;
        }
        var isWindows = Path.DirectorySeparatorChar == '\\';
        var exeName = isWindows ? "SharpProof.Worker.exe" : "SharpProof.Worker";
        var candidates = isWindows
            ? new[] { "win-x64", "win-arm64", "win-x86" }
            : new[] { "linux-x64", "linux-arm64", "linux-musl-x64", "linux-musl-arm64", "osx-arm64", "osx-x64", "freebsd-x64", "freebsd-arm64" };
        foreach (var rid in candidates)
        {
            var path = Path.Combine(toolsRoot, "standalone", rid, exeName);
            if (File.Exists(path))
            {
                return path;
            }
        }
        return null;
    }

    private static string Quote(string value)
    {
        var builder = new StringBuilder(value.Length + 2);
        builder.Append('"');
        var backslashes = 0;
        for (var i = 0; i < value.Length; i++)
        {
            var ch = value[i];
            if (ch == '\\')
            {
                backslashes++;
            }
            else if (ch == '"')
            {
                builder.Append('\\', (backslashes * 2) + 1);
                builder.Append('"');
                backslashes = 0;
            }
            else
            {
                if (backslashes > 0)
                {
                    builder.Append('\\', backslashes);
                    backslashes = 0;
                }
                builder.Append(ch);
            }
        }
        if (backslashes > 0)
        {
            builder.Append('\\', backslashes * 2);
        }
        builder.Append('"');
        return builder.ToString();
    }

    private static string Escape(string value)
    {
        return value.Replace("\\", "\\\\").Replace("\r", "\\r").Replace("\n", "\\n").Replace("\t", "\\t");
    }

    private static string Unescape(string value)
    {
        var builder = new StringBuilder(value.Length);
        for (var i = 0; i < value.Length; i++)
        {
            if (value[i] == '\\' && i + 1 < value.Length)
            {
                i++;
                builder.Append(value[i] switch
                {
                    'r' => '\r',
                    'n' => '\n',
                    't' => '\t',
                    _ => value[i]
                });
            }
            else
            {
                builder.Append(value[i]);
            }
        }
        return builder.ToString();
    }
}

public sealed class RunVerifier : Microsoft.Build.Utilities.Task, ICancelableTask
{
    private Process? _active;

    [Required]
    public string Executable { get; set; } = string.Empty;

    [Required]
    public ITaskItem[] Arguments { get; set; } = [];

    [Required]
    public string WorkingDirectory { get; set; } = string.Empty;

    public int ProjectWallTimeMilliseconds { get; set; } = 0;

    public int TerminationGraceMilliseconds { get; set; } = 1_000;

    public string NativeCacheDirectory { get; set; } = string.Empty;

    [Output]
    public int ExitCode { get; set; }

    [Output]
    public bool HasStructuredError { get; set; }

    public override bool Execute()
    {
        var props = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            [nameof(Executable)] = Executable,
            [nameof(WorkingDirectory)] = WorkingDirectory,
            [nameof(ProjectWallTimeMilliseconds)] = ProjectWallTimeMilliseconds.ToString(CultureInfo.InvariantCulture),
            [nameof(TerminationGraceMilliseconds)] = TerminationGraceMilliseconds.ToString(CultureInfo.InvariantCulture),
            [nameof(NativeCacheDirectory)] = NativeCacheDirectory
        };
        var items = new Dictionary<string, ITaskItem[]>(StringComparer.Ordinal)
        {
            [nameof(Arguments)] = Arguments
        };
        var ok = NetFrameworkTaskHost.ExecuteOutOfProcess(this, nameof(RunVerifier), props, items, out var outputs, p =>
        {
            _active = p;
        });
        _active = null;
        if (outputs.TryGetValue(nameof(ExitCode), out var code) && int.TryParse(code, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
        {
            ExitCode = parsed;
        }
        HasStructuredError = outputs.TryGetValue(nameof(HasStructuredError), out var structured) &&
            string.Equals(structured, "true", StringComparison.OrdinalIgnoreCase);
        return ok;
    }

    public void Cancel()
    {
        try
        {
            _active?.Kill();
        }
        catch (InvalidOperationException)
        {
        }
    }
}

public sealed class InvalidatePublishedResult : Microsoft.Build.Utilities.Task, ICancelableTask
{
    [Required] public string ResultPath { get; set; } = string.Empty;
    [Required] public string ProjectDirectory { get; set; } = string.Empty;
    public string? RequestPath { get; set; }
    public string? ManifestPath { get; set; }
    public string? SarifPath { get; set; }
    public string? InvocationRequestPath { get; set; }
    public string? InvocationResultPath { get; set; }
    public string? InvocationManifestPath { get; set; }
    public string? CompilerCaptureRequestPath { get; set; }
    public string? CompilerCaptureNonce { get; set; }
    [Required] public string WorkerPath { get; set; } = string.Empty;
    [Required] public string LauncherPath { get; set; } = string.Empty;
    [Required] public string WorkerProtocolPath { get; set; } = string.Empty;
    public string? CachePath { get; set; }
    public ITaskItem[] CompilerOutputPaths { get; set; } = [];
    public ITaskItem[] CompilerInputPaths { get; set; } = [];

    public override bool Execute()
    {
        var props = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            [nameof(ResultPath)] = ResultPath,
            [nameof(ProjectDirectory)] = ProjectDirectory,
            [nameof(RequestPath)] = RequestPath,
            [nameof(ManifestPath)] = ManifestPath,
            [nameof(SarifPath)] = SarifPath,
            [nameof(InvocationRequestPath)] = InvocationRequestPath,
            [nameof(InvocationResultPath)] = InvocationResultPath,
            [nameof(InvocationManifestPath)] = InvocationManifestPath,
            [nameof(CompilerCaptureRequestPath)] = CompilerCaptureRequestPath,
            [nameof(CompilerCaptureNonce)] = CompilerCaptureNonce,
            [nameof(WorkerPath)] = WorkerPath,
            [nameof(LauncherPath)] = LauncherPath,
            [nameof(WorkerProtocolPath)] = WorkerProtocolPath,
            [nameof(CachePath)] = CachePath
        };
        var items = new Dictionary<string, ITaskItem[]>(StringComparer.Ordinal)
        {
            [nameof(CompilerOutputPaths)] = CompilerOutputPaths,
            [nameof(CompilerInputPaths)] = CompilerInputPaths
        };
        return NetFrameworkTaskHost.ExecuteOutOfProcess(this, nameof(InvalidatePublishedResult), props, items, out _);
    }

    public void Cancel() { }
}

public sealed class ResetPublishedVerification : Microsoft.Build.Utilities.Task, ICancelableTask
{
    [Required] public string RequestPath { get; set; } = string.Empty;
    [Required] public string ResultPath { get; set; } = string.Empty;
    [Required] public string ManifestPath { get; set; } = string.Empty;
    public string? SarifPath { get; set; }
    public string? ProjectDirectory { get; set; }
    public string? WorkerPath { get; set; }
    public string? CompilerManifestStagingPath { get; set; }
    public string? CompilerCaptureRequestPath { get; set; }

    public override bool Execute()
    {
        var props = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            [nameof(RequestPath)] = RequestPath,
            [nameof(ResultPath)] = ResultPath,
            [nameof(ManifestPath)] = ManifestPath,
            [nameof(SarifPath)] = SarifPath,
            [nameof(ProjectDirectory)] = ProjectDirectory,
            [nameof(WorkerPath)] = WorkerPath,
            [nameof(CompilerManifestStagingPath)] = CompilerManifestStagingPath,
            [nameof(CompilerCaptureRequestPath)] = CompilerCaptureRequestPath
        };
        return NetFrameworkTaskHost.ExecuteOutOfProcess(this, nameof(ResetPublishedVerification), props, null, out _);
    }

    public void Cancel() { }
}

public sealed class StampContractsExport : Microsoft.Build.Utilities.Task, ICancelableTask
{
    [Required] public string UnstampedPath { get; set; } = string.Empty;
    [Required] public string OutputPath { get; set; } = string.Empty;
    [Required] public string ImplementationAssembly { get; set; } = string.Empty;
    public string? ReferenceAssembly { get; set; }
    public bool CaptureCompleted { get; set; }
    public string? ProjectDirectory { get; set; }

    public override bool Execute()
    {
        var props = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            [nameof(UnstampedPath)] = UnstampedPath,
            [nameof(OutputPath)] = OutputPath,
            [nameof(ImplementationAssembly)] = ImplementationAssembly,
            [nameof(ReferenceAssembly)] = ReferenceAssembly,
            [nameof(CaptureCompleted)] = CaptureCompleted ? "true" : "false",
            [nameof(ProjectDirectory)] = ProjectDirectory
        };
        return NetFrameworkTaskHost.ExecuteOutOfProcess(this, nameof(StampContractsExport), props, null, out _);
    }

    public void Cancel() { }
}

public sealed class ValidatePublishedVerificationResult : Microsoft.Build.Utilities.Task
{
    [Required] public string RequestPath { get; set; } = string.Empty;
    [Required] public string ResultPath { get; set; } = string.Empty;
    [Required] public string ManifestPath { get; set; } = string.Empty;
    public string? SarifPath { get; set; }
    public string? ProjectDirectory { get; set; }
    public string? InvocationResultPath { get; set; }

    public override bool Execute()
    {
        var props = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            [nameof(RequestPath)] = RequestPath,
            [nameof(ResultPath)] = ResultPath,
            [nameof(ManifestPath)] = ManifestPath,
            [nameof(SarifPath)] = SarifPath,
            [nameof(ProjectDirectory)] = ProjectDirectory,
            [nameof(InvocationResultPath)] = InvocationResultPath
        };
        return NetFrameworkTaskHost.ExecuteOutOfProcess(this, nameof(ValidatePublishedVerificationResult), props, null, out _);
    }
}
