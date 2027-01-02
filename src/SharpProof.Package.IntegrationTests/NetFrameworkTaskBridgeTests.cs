using System.Collections;
using System.Reflection;
using System.Runtime.Loader;
using Microsoft.Build.Framework;
using Microsoft.Build.Utilities;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using NUnit.Framework;

namespace SharpProof.Package.Test;

[TestFixture]
public sealed class NetFrameworkTaskBridgeTests
{
    private static Assembly CompileNetFrameworkTaskBridge(out string bridgeDir)
    {
        var repoRoot = RepositoryRoot.Find(AppContext.BaseDirectory, "SharpProof.slnx", "Directory.Packages.props")
            ?? throw new InvalidOperationException("Could not locate repository root.");
        var bridgePath = Path.Combine(repoRoot, "src", "SharpProof.BuildTasks", "NetFramework", "NetFrameworkTaskBridge.cs");
        var envVarsPath = Path.Combine(repoRoot, "src", "SharpProof.Host", "HostEnvironmentVariables.cs");

        var trees = new[]
        {
            CSharpSyntaxTree.ParseText(File.ReadAllText(bridgePath), path: bridgePath),
            CSharpSyntaxTree.ParseText(File.ReadAllText(envVarsPath), path: envVarsPath),
            CSharpSyntaxTree.ParseText("""
                namespace SharpProof.BuildTasks;
                internal static class BuildTaskResources
                {
                    internal const string NetFramework_MissingPackageDir = "MissingPackageDir";
                    internal const string NetFramework_MissingWorker = "MissingWorker";
                    internal const string NetFramework_StartFailed = "StartFailed";
                    internal const string NetFramework_TaskFailed = "TaskFailed: {0} ({1}) {2} {3}";
                    internal static string GetString(string name) => name;
                }
                """, path: "BuildTaskResourcesStub.cs"),
        };

        var references = AppDomain.CurrentDomain.GetAssemblies()
            .Where(static a => !a.IsDynamic && !string.IsNullOrEmpty(a.Location))
            .Select(static a => a.Location)
            .Concat([
                typeof(object).Assembly.Location,
                typeof(ITaskItem).Assembly.Location,
                typeof(Microsoft.Build.Utilities.Task).Assembly.Location,
                typeof(System.Diagnostics.Process).Assembly.Location,
                typeof(System.ComponentModel.Win32Exception).Assembly.Location,
                typeof(Console).Assembly.Location,
            ])
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(File.Exists)
            .Select(static path => MetadataReference.CreateFromFile(path))
            .ToArray();

        var compilation = CSharpCompilation.Create(
            "NetFrameworkTaskBridgeTestHost_" + Guid.NewGuid().ToString("N"),
            trees,
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        bridgeDir = Path.Combine(Path.GetTempPath(), "sharpproof-netfx-bridge-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(bridgeDir, "netfx"));
        Directory.CreateDirectory(Path.Combine(bridgeDir, "net8"));
        File.WriteAllText(Path.Combine(bridgeDir, "net8", "SharpProof.Worker.dll"), string.Empty);

        var dllPath = Path.Combine(bridgeDir, "netfx", "SharpProof.BuildTasks.Test.dll");
        var emitResult = compilation.Emit(dllPath);
        Assert.That(emitResult.Success, Is.True, string.Join(Environment.NewLine, emitResult.Diagnostics));

        return AssemblyLoadContext.Default.LoadFromAssemblyPath(dllPath);
    }

    private sealed class TestTask : Microsoft.Build.Utilities.Task
    {
        public override bool Execute() => true;
    }

    private sealed class RecordingBuildEngine : IBuildEngine
    {
        public List<string> Errors { get; } = [];
        public bool ContinueOnError => false;
        public int LineNumberOfTaskNode => 0;
        public int ColumnNumberOfTaskNode => 0;
        public string ProjectFileOfTaskNode => string.Empty;

        public bool BuildProjectFile(string projectFileName, string[] targetNames, IDictionary globalProperties, IDictionary targetOutputs) => false;
        public void LogCustomEvent(CustomBuildEventArgs e) { }
        public void LogErrorEvent(BuildErrorEventArgs e) => Errors.Add(e.Message ?? string.Empty);
        public void LogMessageEvent(BuildMessageEventArgs e) { }
        public void LogWarningEvent(BuildWarningEventArgs e) { }
    }

    // Faithful implementation of Windows CommandLineToArgvW quoting/parsing rules.
    private static List<string> ParseCommandLineArgv(string commandLine)
    {
        var args = new List<string>();
        var i = 0;
        while (i < commandLine.Length)
        {
            while (i < commandLine.Length && commandLine[i] is ' ' or '\t')
            {
                i++;
            }
            if (i >= commandLine.Length)
            {
                break;
            }

            var arg = new System.Text.StringBuilder();
            var inQuotes = false;
            while (i < commandLine.Length)
            {
                var backslashes = 0;
                while (i < commandLine.Length && commandLine[i] == '\\')
                {
                    backslashes++;
                    i++;
                }

                if (i < commandLine.Length && commandLine[i] == '"')
                {
                    arg.Append('\\', backslashes / 2);
                    if (backslashes % 2 == 0)
                    {
                        inQuotes = !inQuotes;
                    }
                    else
                    {
                        arg.Append('"');
                    }
                    i++;
                    continue;
                }

                if (backslashes > 0)
                {
                    arg.Append('\\', backslashes);
                }

                if (i >= commandLine.Length || (!inQuotes && commandLine[i] is ' ' or '\t'))
                {
                    break;
                }

                arg.Append(commandLine[i]);
                i++;
            }

            args.Add(arg.ToString());
        }

        return args;
    }

    [TestCase("", "\"\"")]
    [TestCase(@"C:\work\req.txt", "\"C:\\work\\req.txt\"")]
    [TestCase(@"C:\my dir\req.txt", "\"C:\\my dir\\req.txt\"")]
    [TestCase(@"C:\dir\", "\"C:\\dir\\\\\"")]
    [TestCase(@"C:\dir\\", "\"C:\\dir\\\\\\\\\"")]
    [TestCase("a\"b", "\"a\\\"b\"")]
    [TestCase("a\\\"b", "\"a\\\\\\\"b\"")]
    [TestCase(@"\\server\share\dir\\\", "\"\\\\server\\share\\dir\\\\\\\\\\\\\"")]
    public void QuoteFollowsWindowsCommandLineArgvRules(string input, string expectedQuoted)
    {
        var assembly = CompileNetFrameworkTaskBridge(out var bridgeDir);
        try
        {
            var hostType = assembly.GetType("SharpProof.BuildTasks.NetFrameworkTaskHost", throwOnError: true)!;
            var quote = hostType.GetMethod("Quote", BindingFlags.NonPublic | BindingFlags.Static)!;

            var quoted = (string)quote.Invoke(null, [input])!;
            Assert.That(quoted, Is.EqualTo(expectedQuoted));

            var parsed = ParseCommandLineArgv($"--msbuild-task {quoted} \"after\"");
            Assert.That(parsed, Is.EqualTo(new[] { "--msbuild-task", input, "after" }));
        }
        finally
        {
            if (Directory.Exists(bridgeDir))
            {
                Directory.Delete(bridgeDir, recursive: true);
            }
        }
    }

    [Test]
    public void ExecuteOutOfProcessHonorsNonZeroExitCodeAndDuplicateSucceededLines()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Ignore("Uses a POSIX shell script as a fake bundled worker.");
        }

        var assembly = CompileNetFrameworkTaskBridge(out var bridgeDir);
        var hostType = assembly.GetType("SharpProof.BuildTasks.NetFrameworkTaskHost", throwOnError: true)!;
        var execute = hostType.GetMethod("ExecuteOutOfProcess", BindingFlags.NonPublic | BindingFlags.Static)!;

        var prevPrefer = Environment.GetEnvironmentVariable("SHARPPROOF_PREFER_BUNDLED_WORKER");
        var prevBundled = Environment.GetEnvironmentVariable("SHARPPROOF_BUNDLED_WORKER_PATH");
        try
        {
            Environment.SetEnvironmentVariable("SHARPPROOF_PREFER_BUNDLED_WORKER", "1");

            bool RunFakeWorker(string responseContent, int exitCode, out Dictionary<string, string> outputs, out RecordingBuildEngine engine)
            {
                var scriptPath = Path.Combine(bridgeDir, $"worker-{Guid.NewGuid():N}.sh");
                var script = $"""
                    #!/bin/sh
                    cat <<'EOF' > "$4"
                    {responseContent}
                    EOF
                    exit {exitCode}
                    """;
                File.WriteAllText(scriptPath, script.Replace("\r\n", "\n", StringComparison.Ordinal));
                if (!OperatingSystem.IsWindows())
                {
                    File.SetUnixFileMode(scriptPath,
                        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                        UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                        UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
                }

                Environment.SetEnvironmentVariable("SHARPPROOF_BUNDLED_WORKER_PATH", scriptPath);
                engine = new RecordingBuildEngine();
                var task = new TestTask { BuildEngine = engine };
                var props = new Dictionary<string, string?>(StringComparer.Ordinal) { ["Key"] = "Value" };
                object?[] args = [task, "RunVerifier", props, null, null, null];
                var ok = (bool)execute.Invoke(null, args)!;
                outputs = (Dictionary<string, string>)args[4]!;
                return ok;
            }

            // Positive control: ExitCode=0 and SUCCEEDED=true succeeds and returns outputs.
            var posOk = RunFakeWorker("SUCCEEDED=true\nOUT:ExitCode=0", 0, out var posOut, out var posEngine);
            Assert.That(posOk, Is.True);
            Assert.That(posOut["ExitCode"], Is.EqualTo("0"));
            Assert.That(posEngine.Errors, Is.Empty);

            // Negative control: ExitCode=0 and SUCCEEDED=false fails.
            var negFalseOk = RunFakeWorker("SUCCEEDED=false", 0, out _, out _);
            Assert.That(negFalseOk, Is.False);

            // Negative control: ExitCode=0 and logged error fails even with SUCCEEDED=true.
            var negErrOk = RunFakeWorker("SUCCEEDED=true\nERR\tSP0001\ta.cs\t1\t1\tboom", 0, out _, out var negErrEngine);
            Assert.That(negErrOk, Is.False);
            Assert.That(negErrEngine.Errors, Is.Not.Empty);

            // Bug regression 1: SUCCEEDED=true MUST NOT override a non-zero process exit code.
            var nonZeroOk = RunFakeWorker("SUCCEEDED=true\nOUT:ExitCode=0", 7, out _, out _);
            Assert.That(nonZeroOk, Is.False, "SUCCEEDED=true must not override a non-zero worker ExitCode.");

            // Bug regression 2: A later SUCCEEDED=true MUST NOT override an earlier SUCCEEDED=false.
            var dupOk = RunFakeWorker("SUCCEEDED=false\nSUCCEEDED=true", 0, out _, out _);
            Assert.That(dupOk, Is.False, "A later SUCCEEDED=true must not override an earlier SUCCEEDED=false.");
        }
        finally
        {
            Environment.SetEnvironmentVariable("SHARPPROOF_PREFER_BUNDLED_WORKER", prevPrefer);
            Environment.SetEnvironmentVariable("SHARPPROOF_BUNDLED_WORKER_PATH", prevBundled);
            if (Directory.Exists(bridgeDir))
            {
                Directory.Delete(bridgeDir, recursive: true);
            }
        }
    }
}
