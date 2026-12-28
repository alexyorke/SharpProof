using System.Collections;
using System.Globalization;
using System.Text;
using Microsoft.Build.Framework;
using Microsoft.Build.Utilities;

namespace SharpProof.BuildTasks;

// Executes the real .NET 8/10 MSBuild task out-of-process on behalf of the
// net472 Visual Studio 2022 (MSBuild 17.x) task shim, preserving all host
// security checks, publication leases, and structured diagnostic locations.
public static class OutOfProcessTaskBridge
{
    public static int Run(string taskName, string requestPath, string responsePath) =>
        RunAsync(taskName, requestPath, responsePath, CancellationToken.None).GetAwaiter().GetResult();

    public static async Task<int> RunAsync(string taskName, string requestPath, string responsePath, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(taskName);
        ArgumentNullException.ThrowIfNull(requestPath);
        ArgumentNullException.ThrowIfNull(responsePath);

        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        var items = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var line in await File.ReadAllLinesAsync(requestPath, Encoding.UTF8, cancellationToken).ConfigureAwait(false))
        {
            if (string.IsNullOrEmpty(line))
            {
                continue;
            }
            var separator = line.IndexOf('=', StringComparison.Ordinal);
            if (separator <= 0)
            {
                continue;
            }
            var key = line[..separator];
            var value = Unescape(line[(separator + 1)..]);
            if (key.StartsWith("ITEM:", StringComparison.Ordinal))
            {
                var itemKey = key[5..];
                if (!items.TryGetValue(itemKey, out var list))
                {
                    list = [];
                    items[itemKey] = list;
                }
                list.Add(value);
            }
            else
            {
                values[key] = value;
            }
        }

        string Get(string name)
        {
            return values.TryGetValue(name, out var value) ? value : string.Empty;
        }
        string? GetOptional(string name)
        {
            return values.TryGetValue(name, out var value) && value.Length > 0 ? value : null;
        }
        ITaskItem[] GetItems(string name)
        {
            return items.TryGetValue(name, out var list)
                ? list.Select(static spec => (ITaskItem)new TaskItem(spec)).ToArray()
                : [];
        }

        var engine = new CapturingBuildEngine();
        var outputs = new List<string>();
        bool succeeded;
        switch (taskName)
        {
            case nameof(RunVerifier):
                using (var task = new RunVerifier
                {
                    BuildEngine = engine,
                    Executable = Get(nameof(RunVerifier.Executable)),
                    Arguments = GetItems(nameof(RunVerifier.Arguments)),
                    WorkingDirectory = Get(nameof(RunVerifier.WorkingDirectory)),
                    ProjectWallTimeMilliseconds = int.TryParse(Get(nameof(RunVerifier.ProjectWallTimeMilliseconds)), NumberStyles.Integer, CultureInfo.InvariantCulture, out var wall) ? wall : SharpProof.Worker.Protocol.WorkerBudgets.DefaultProjectWallTimeMilliseconds,
                    TerminationGraceMilliseconds = int.TryParse(Get(nameof(RunVerifier.TerminationGraceMilliseconds)), NumberStyles.Integer, CultureInfo.InvariantCulture, out var grace) ? grace : SharpProof.Worker.Protocol.WorkerLauncherDefaults.TerminationGraceMilliseconds,
                    NativeCacheDirectory = Get(nameof(RunVerifier.NativeCacheDirectory))
                })
                {
                    using var registration = cancellationToken.Register(task.Cancel);
                    succeeded = await task.ExecuteAsync().ConfigureAwait(false);
                    outputs.Add("OUT:ExitCode=" + task.ExitCode.ToString(CultureInfo.InvariantCulture));
                    outputs.Add("OUT:HasStructuredError=" + (task.HasStructuredError ? "true" : "false"));
                }
                break;
            case nameof(InvalidatePublishedResult):
                var invalidate = new InvalidatePublishedResult
                {
                    BuildEngine = engine,
                    ResultPath = Get(nameof(InvalidatePublishedResult.ResultPath)),
                    ProjectDirectory = Get(nameof(InvalidatePublishedResult.ProjectDirectory)),
                    RequestPath = GetOptional(nameof(InvalidatePublishedResult.RequestPath)),
                    ManifestPath = GetOptional(nameof(InvalidatePublishedResult.ManifestPath)),
                    SarifPath = GetOptional(nameof(InvalidatePublishedResult.SarifPath)),
                    InvocationRequestPath = GetOptional(nameof(InvalidatePublishedResult.InvocationRequestPath)),
                    InvocationResultPath = GetOptional(nameof(InvalidatePublishedResult.InvocationResultPath)),
                    InvocationManifestPath = GetOptional(nameof(InvalidatePublishedResult.InvocationManifestPath)),
                    CompilerCaptureRequestPath = GetOptional(nameof(InvalidatePublishedResult.CompilerCaptureRequestPath)),
                    CompilerCaptureNonce = GetOptional(nameof(InvalidatePublishedResult.CompilerCaptureNonce)),
                    WorkerPath = Get(nameof(InvalidatePublishedResult.WorkerPath)),
                    LauncherPath = Get(nameof(InvalidatePublishedResult.LauncherPath)),
                    WorkerProtocolPath = Get(nameof(InvalidatePublishedResult.WorkerProtocolPath)),
                    CachePath = GetOptional(nameof(InvalidatePublishedResult.CachePath)),
                    CompilerOutputPaths = GetItems(nameof(InvalidatePublishedResult.CompilerOutputPaths)),
                    CompilerInputPaths = GetItems(nameof(InvalidatePublishedResult.CompilerInputPaths))
                };
                succeeded = await invalidate.ExecuteAsync(cancellationToken).ConfigureAwait(false);
                break;
            case nameof(ResetPublishedVerification):
                var reset = new ResetPublishedVerification
                {
                    BuildEngine = engine,
                    RequestPath = Get(nameof(ResetPublishedVerification.RequestPath)),
                    ResultPath = Get(nameof(ResetPublishedVerification.ResultPath)),
                    ManifestPath = Get(nameof(ResetPublishedVerification.ManifestPath)),
                    SarifPath = GetOptional(nameof(ResetPublishedVerification.SarifPath)),
                    ProjectDirectory = GetOptional(nameof(ResetPublishedVerification.ProjectDirectory)),
                    WorkerPath = GetOptional(nameof(ResetPublishedVerification.WorkerPath)),
                    CompilerManifestStagingPath = GetOptional(nameof(ResetPublishedVerification.CompilerManifestStagingPath)),
                    CompilerCaptureRequestPath = GetOptional(nameof(ResetPublishedVerification.CompilerCaptureRequestPath))
                };
                succeeded = await reset.ExecuteAsync(cancellationToken).ConfigureAwait(false);
                break;
            case nameof(StampContractsExport):
                var stamp = new StampContractsExport
                {
                    BuildEngine = engine,
                    UnstampedPath = Get(nameof(StampContractsExport.UnstampedPath)),
                    OutputPath = Get(nameof(StampContractsExport.OutputPath)),
                    ImplementationAssembly = Get(nameof(StampContractsExport.ImplementationAssembly)),
                    ReferenceAssembly = GetOptional(nameof(StampContractsExport.ReferenceAssembly)),
                    CaptureCompleted = string.Equals(Get(nameof(StampContractsExport.CaptureCompleted)), "true", StringComparison.OrdinalIgnoreCase),
                    ProjectDirectory = GetOptional(nameof(StampContractsExport.ProjectDirectory))
                };
                succeeded = await stamp.ExecuteAsync(cancellationToken).ConfigureAwait(false);
                break;
            case nameof(ValidatePublishedVerificationResult):
                var validate = new ValidatePublishedVerificationResult
                {
                    BuildEngine = engine,
                    RequestPath = Get(nameof(ValidatePublishedVerificationResult.RequestPath)),
                    ResultPath = Get(nameof(ValidatePublishedVerificationResult.ResultPath)),
                    ManifestPath = Get(nameof(ValidatePublishedVerificationResult.ManifestPath)),
                    SarifPath = GetOptional(nameof(ValidatePublishedVerificationResult.SarifPath)),
                    ProjectDirectory = GetOptional(nameof(ValidatePublishedVerificationResult.ProjectDirectory)),
                    InvocationResultPath = GetOptional(nameof(ValidatePublishedVerificationResult.InvocationResultPath))
                };
                succeeded = await validate.ExecuteAsync(cancellationToken).ConfigureAwait(false);
                break;
            default:
                throw new ArgumentException("Unknown SharpProof MSBuild task: " + taskName, nameof(taskName));
        }

        var lines = new List<string> { "SUCCEEDED=" + (succeeded ? "true" : "false") };
        lines.AddRange(outputs);
        lines.AddRange(engine.Events);
        await File.WriteAllLinesAsync(responsePath, lines, new UTF8Encoding(false), cancellationToken).ConfigureAwait(false);
        return succeeded ? 0 : 1;
    }

    internal static string Escape(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }
        return value.Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("\r", "\\r", StringComparison.Ordinal)
            .Replace("\n", "\\n", StringComparison.Ordinal)
            .Replace("\t", "\\t", StringComparison.Ordinal);
    }

    internal static string Unescape(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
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

    internal sealed class CapturingBuildEngine : IBuildEngine
    {
        internal List<string> Events { get; } = [];
        public bool ContinueOnError => false;
        public int LineNumberOfTaskNode => 0;
        public int ColumnNumberOfTaskNode => 0;
        public string ProjectFileOfTaskNode => string.Empty;

        public bool BuildProjectFile(string projectFileName, string[] targetNames, IDictionary globalProperties, IDictionary targetOutputs)
        {
            ArgumentNullException.ThrowIfNull(projectFileName);
            ArgumentNullException.ThrowIfNull(targetNames);
            ArgumentNullException.ThrowIfNull(globalProperties);
            ArgumentNullException.ThrowIfNull(targetOutputs);
            return false;
        }

        public void LogCustomEvent(CustomBuildEventArgs e)
        {
            ArgumentNullException.ThrowIfNull(e);
            if (e.Message != null)
            {
                Events.Add("MSG:" + Escape(e.Message));
            }
        }

        public void LogErrorEvent(BuildErrorEventArgs e)
        {
            ArgumentNullException.ThrowIfNull(e);
            Events.Add(string.Join("\t", "ERR", Escape(e.Code), Escape(e.File), e.LineNumber.ToString(CultureInfo.InvariantCulture),
                e.ColumnNumber.ToString(CultureInfo.InvariantCulture), Escape(e.Message)));
        }

        public void LogMessageEvent(BuildMessageEventArgs e)
        {
            ArgumentNullException.ThrowIfNull(e);
            if (e.Message != null)
            {
                Events.Add("MSG:" + Escape(e.Message));
            }
        }

        public void LogWarningEvent(BuildWarningEventArgs e)
        {
            ArgumentNullException.ThrowIfNull(e);
            Events.Add(string.Join("\t", "WRN", Escape(e.Code), Escape(e.File), e.LineNumber.ToString(CultureInfo.InvariantCulture),
                e.ColumnNumber.ToString(CultureInfo.InvariantCulture), Escape(e.Message)));
        }
    }
}
