using System.Collections;
using System.Collections.Immutable;
using System.Text;
using Microsoft.Build.Framework;
using NUnit.Framework;
using SharpProof.BuildTasks;

namespace SharpProof.Package.Test;

[TestFixture]
public sealed class OutOfProcessTaskBridgeTests
{
    private sealed class TestCustomEventArgs(string message) : CustomBuildEventArgs(message, null, null);

    [Test]
    public void EscapeAndUnescapeRoundTripControlCharacters()
    {
        Assert.That(OutOfProcessTaskBridge.Escape(null), Is.Empty);
        Assert.That(OutOfProcessTaskBridge.Escape(string.Empty), Is.Empty);

        const string sample = "a\\b\rc\nd\te";
        var escaped = OutOfProcessTaskBridge.Escape(sample);

        Assert.That(escaped, Is.EqualTo("a\\\\b\\rc\\nd\\te"));
        Assert.That(OutOfProcessTaskBridge.Unescape(escaped), Is.EqualTo(sample));
    }

    [Test]
    public void CapturingBuildEngineRecordsAllEventKindsAndExposesDefaults()
    {
        var engine = new OutOfProcessTaskBridge.CapturingBuildEngine();

        Assert.That(engine.ContinueOnError, Is.False);
        Assert.That(engine.LineNumberOfTaskNode, Is.Zero);
        Assert.That(engine.ColumnNumberOfTaskNode, Is.Zero);
        Assert.That(engine.ProjectFileOfTaskNode, Is.Empty);
        Assert.That(engine.BuildProjectFile("a.csproj", [], new Hashtable(), new Hashtable()), Is.False);

        engine.LogCustomEvent(new TestCustomEventArgs("custom"));
        engine.LogMessageEvent(new BuildMessageEventArgs("msg", null, null, MessageImportance.High));
        engine.LogWarningEvent(new BuildWarningEventArgs(null, "SP0001", "a.cs", 1, 2, 0, 0, "warn", null, null));
        engine.LogErrorEvent(new BuildErrorEventArgs(null, "SP0051", "a.cs", 3, 4, 0, 0, "err", null, null));

        Assert.That(engine.Events, Has.Count.EqualTo(4));
        Assert.That(engine.Events[0], Is.EqualTo("MSG:custom"));
        Assert.That(engine.Events[1], Is.EqualTo("MSG:msg"));
        Assert.That(engine.Events[2], Does.StartWith("WRN\tSP0001\ta.cs\t1\t2\twarn"));
        Assert.That(engine.Events[3], Does.StartWith("ERR\tSP0051\ta.cs\t3\t4\terr"));
    }

    [Test]
    public async Task RunDispatchesAllTasksAndLauncherHandlesMsBuildTaskCommand()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var root = Path.Combine(Path.GetTempPath(), "sharpproof-bridge-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var req = Path.Combine(root, "req.txt");
            var res = Path.Combine(root, "res.txt");

            // Unknown task throws
            await File.WriteAllTextAsync(req, "\ninvalidline\nKey=Val\n", new UTF8Encoding(false), ct);
            await Assert.ThatAsync(
                async () => await OutOfProcessTaskBridge.RunAsync("UnknownTask", req, res, ct),
                Throws.TypeOf<ArgumentException>()
            );

            // StampContractsExport (CaptureCompleted=false -> succeeds and deletes stale output)
            var staleOut = Path.Combine(root, "contracts-export.json");
            await File.WriteAllTextAsync(staleOut, "{}", ct);
            await File.WriteAllLinesAsync(
                req,
                [
                    "",
                    "malformed",
                    "UnstampedPath=" + OutOfProcessTaskBridge.Escape(Path.Combine(root, "unstamped.json")),
                    "OutputPath=" + OutOfProcessTaskBridge.Escape(staleOut),
                    "ImplementationAssembly=" + OutOfProcessTaskBridge.Escape(Path.Combine(root, "a.dll")),
                    "CaptureCompleted=false",
                    "ProjectDirectory=" + OutOfProcessTaskBridge.Escape(root),
                ],
                new UTF8Encoding(false),
                ct
            );
            Assert.That(await OutOfProcessTaskBridge.RunAsync(nameof(StampContractsExport), req, res, ct), Is.Zero);
            Assert.That(File.Exists(staleOut), Is.False);
            Assert.That(await File.ReadAllTextAsync(res, ct), Does.Contain("SUCCEEDED=true"));

            // Launcher --msbuild-task dispatch
            var launcherRes = Path.Combine(root, "launcher-res.txt");
            var launcherCode = await SharpProof.Worker.Launcher.Program.RunMain(
                ImmutableArray.Create("--msbuild-task", nameof(StampContractsExport), req, launcherRes),
                verify: null,
                validatePreflight: null,
                ct
            );
            Assert.That(launcherCode, Is.Zero);
            Assert.That(await File.ReadAllTextAsync(launcherRes, ct), Does.Contain("SUCCEEDED=true"));

            // ValidatePublishedVerificationResult (missing files -> logs error and returns 1)
            await File.WriteAllLinesAsync(
                req,
                [
                    "RequestPath=request.json",
                    "ResultPath=result.json",
                    "ManifestPath=manifest.json",
                    "ProjectDirectory=" + OutOfProcessTaskBridge.Escape(root),
                ],
                new UTF8Encoding(false),
                ct
            );
            Assert.That(await OutOfProcessTaskBridge.RunAsync(nameof(ValidatePublishedVerificationResult), req, res, ct), Is.EqualTo(1));
            Assert.That(await File.ReadAllTextAsync(res, ct), Does.Contain("SUCCEEDED=false").And.Contain("ERR\t"));

            // ResetPublishedVerification
            await File.WriteAllLinesAsync(
                req,
                [
                    "RequestPath=request.json",
                    "ResultPath=result.json",
                    "ManifestPath=manifest.json",
                    "ProjectDirectory=" + OutOfProcessTaskBridge.Escape(root),
                ],
                new UTF8Encoding(false),
                ct
            );
            Assert.That(await OutOfProcessTaskBridge.RunAsync(nameof(ResetPublishedVerification), req, res, ct), Is.Zero);

            // InvalidatePublishedResult (exercises ITEM: list parsing with 2 items)
            await File.WriteAllLinesAsync(
                req,
                [
                    "ResultPath=result.json",
                    "ProjectDirectory=" + OutOfProcessTaskBridge.Escape(root),
                    "WorkerPath=" + OutOfProcessTaskBridge.Escape(Path.Combine(root, "worker.dll")),
                    "LauncherPath=" + OutOfProcessTaskBridge.Escape(Path.Combine(root, "worker.dll")),
                    "WorkerProtocolPath=" + OutOfProcessTaskBridge.Escape(Path.Combine(root, "protocol.dll")),
                    "ITEM:CompilerOutputPaths=a.dll",
                    "ITEM:CompilerOutputPaths=b.dll",
                    "ITEM:CompilerInputPaths=a.cs",
                ],
                new UTF8Encoding(false),
                ct
            );
            _ = await OutOfProcessTaskBridge.RunAsync(nameof(InvalidatePublishedResult), req, res, ct);
            Assert.That(File.Exists(res), Is.True);

            // RunVerifier (custom wall/grace + default fallback)
            await File.WriteAllLinesAsync(
                req,
                [
                    "Executable=dotnet",
                    "WorkingDirectory=" + OutOfProcessTaskBridge.Escape(root),
                    "ProjectWallTimeMilliseconds=1000",
                    "TerminationGraceMilliseconds=500",
                    "ITEM:Arguments=--version",
                ],
                new UTF8Encoding(false),
                ct
            );
            _ = await OutOfProcessTaskBridge.RunAsync(nameof(RunVerifier), req, res, ct);
            Assert.That(await File.ReadAllTextAsync(res, ct), Does.Contain("OUT:ExitCode=").And.Contain("OUT:HasStructuredError="));

            await File.WriteAllLinesAsync(
                req,
                ["Executable=", "WorkingDirectory=" + OutOfProcessTaskBridge.Escape(root)],
                new UTF8Encoding(false),
                ct
            );
            _ = await OutOfProcessTaskBridge.RunAsync(nameof(RunVerifier), req, res, ct);
            Assert.That(await File.ReadAllTextAsync(res, ct), Does.Contain("OUT:ExitCode="));
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }
}
