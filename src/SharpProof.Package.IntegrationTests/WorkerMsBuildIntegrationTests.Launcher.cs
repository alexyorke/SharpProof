using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.Versioning;
using System.Security;
using System.Text.Json;
using System.Xml.Linq;
using NUnit.Framework;
using SharpProof.CompilerArtifact;
using SharpProof.Host;
using SharpProof.Worker;
using SharpProof.Worker.Launcher;
using SharpProof.Worker.Protocol;

namespace SharpProof.Package.Test;

public sealed partial class WorkerMsBuildIntegrationTests
{
    [Test]
    public async Task DotNetMsBuildSerializesCooperativePublications()
    {
        RequireContainerWorker();
        using var project = ConsumerProject.CreateConfigured(
            IdentitySource, [("TargetFramework", "netstandard2.0")]);
        var publication = Directory.CreateDirectory(
            Path.Combine(project.Root, "publication"));
        var request = Path.Combine(publication.FullName, "request.json");
        var result = Path.Combine(publication.FullName, "result.json");
        var manifest = Path.Combine(publication.FullName, "manifest.json");
        var sarif = Path.Combine(publication.FullName, "result.sarif");

        Task<BuildResult> BuildAsync(string name, string features)
        {
            System.ArgumentNullException.ThrowIfNull(features);
            System.ArgumentNullException.ThrowIfNull(name);
            return project.BuildNoRestoreAsync(
                verify: true, [                ("BaseIntermediateOutputPath",
                    Path.Combine(project.Root, "obj-" + name) +
                    Path.DirectorySeparatorChar),                 ("BaseOutputPath",
                    Path.Combine(project.Root, "bin-" + name) +
                    Path.DirectorySeparatorChar),                 ("DefaultItemExcludesInProjectFolder",
                    "obj-*/**"),                 ("SharedCompilationId",
                    SharedCompilerServer.Register(s_sharedCompilationServerId + "-" + name)),                 ("SharpProofFeatures", features),                 ("SharpProofVerifyRequestFile", request),                 ("SharpProofVerifyResultFile", result),                 ("SharpProofCompilerManifestFile", manifest),                 ("SharpProofVerifySarifFile", sarif)]);
        }

        var firstIntermediate = Path.Combine(project.Root, "obj-first") +
            Path.DirectorySeparatorChar;
        var secondIntermediate = Path.Combine(project.Root, "obj-second") +
            Path.DirectorySeparatorChar;
        var restores = (await Task.WhenAll(
            project.RestoreAsync([("BaseIntermediateOutputPath", firstIntermediate)]),
            project.RestoreAsync([("BaseIntermediateOutputPath", secondIntermediate)]))).ToImmutableArray();
        Assert.That(restores, Has.All.Matches<BuildResult>(
            static restore => restore.ExitCode == 0));

        var builds = (await Task.WhenAll(
            BuildAsync("first", "effects"),
            BuildAsync("second", "contracts"))).ToImmutableArray();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(builds[0].ExitCode, Is.Zero, builds[0].Output);
            Assert.That(builds[1].ExitCode, Is.Zero, builds[1].Output);
            Assert.That(File.Exists(request), Is.True);
            Assert.That(File.Exists(result), Is.True);
            Assert.That(File.Exists(manifest), Is.True);
            Assert.That(File.Exists(sarif), Is.True);
        }
        var publishedRequest = WorkerProtocolJson.DeserializeRequest(
            await File.ReadAllTextAsync(request))!;
        var publishedResponse = WorkerProtocolJson.DeserializeResponse(
            await File.ReadAllTextAsync(result))!;
        await AssertPublicationBindingAsync(
            publishedRequest,
            publishedResponse);
    }

    [Test]
    public async Task LauncherRepairsMalformedWorkerResultInProcess()
    {
        RequireContainerWorker();
        using var project = ConsumerProject.Create(IdentitySource);
        var baseline = await BuildOkAsync(project.BuildAsync(verify: true, []));
        var requestPath = project.VerifyOutputPath(
            "net8.0", "in-process-malformed-request.json");
        var resultPath = project.VerifyOutputPath(
            "net8.0", "in-process-malformed-result.json");

        var exitCode = await Program.RunMain(
            [
                "verify",
                "--worker", WorkerOutputPath(),
                "--request", requestPath,
                "--result", resultPath,
                "--compiler-manifest", project.CompilerManifestPath,
                "--verify-policy", "advisory",
                "--assumption-policy", "allow"
            ],
            static (_, _) => Task.FromResult(new WorkerVerifyResponse()), validatePreflight: null, cancellationToken: TestContext.CurrentContext.CancellationToken);

        var response = WorkerProtocolJson.DeserializeResponse(
            await File.ReadAllTextAsync(resultPath))!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(exitCode, Is.Not.Zero);
            Assert.That(
                response.FailureReason,
                Is.EqualTo(WorkerRunFailureReason.MalformedResult));
            Assert.That(
                response.Errors.Select(static error => error.Code),
                Does.Contain("worker.malformed_result"));
        }
    }

    [Test]
    public async Task LauncherFailsClosedOnAnUnclassifiedException()
    {
        RequireContainerWorker();
        using var project = ConsumerProject.Create(IdentitySource);
        var baseline = await BuildOkAsync(project.BuildAsync(verify: true, []));
        var requestPath = project.VerifyOutputPath(
            "net8.0", "in-process-unclassified-request.json");
        var resultPath = project.VerifyOutputPath(
            "net8.0", "in-process-unclassified-result.json");

        // An exception outside the containment and request categories used to
        // escape Main, so the process died without a fail-closed result.
        var exitCode = await Program.RunMain(
            [
                "verify",
                "--worker", WorkerOutputPath(),
                "--request", requestPath,
                "--result", resultPath,
                "--compiler-manifest", project.CompilerManifestPath,
                "--verify-policy", "advisory",
                "--assumption-policy", "allow"
            ],
            static (_, _) => throw new FormatException("invalid state"), validatePreflight: null, cancellationToken: TestContext.CurrentContext.CancellationToken);

        Assert.That(File.Exists(resultPath), Is.True);
        var response = WorkerProtocolJson.DeserializeResponse(
            await File.ReadAllTextAsync(resultPath))!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(exitCode, Is.Not.Zero);
            Assert.That(
                response.RunStatus,
                Is.EqualTo(WorkerRunStatus.Failed));
            Assert.That(
                response.FailureReason,
                Is.EqualTo(WorkerRunFailureReason.InfrastructureFailure));
            Assert.That(
                response.Errors.Select(static error => error.Code),
                Does.Contain("launcher.infrastructure"));
        }
    }

    [Test]
    public async Task LauncherPropagatesWorkerCancellation()
    {
        RequireContainerWorker();
        using var project = ConsumerProject.Create(IdentitySource);
        var baseline = await BuildOkAsync(project.BuildAsync(verify: true, []));
        var requestPath = project.VerifyOutputPath(
            "net8.0", "in-process-canceled-request.json");
        var resultPath = project.VerifyOutputPath(
            "net8.0", "in-process-canceled-result.json");

        Assert.ThrowsAsync<OperationCanceledException>(
            (Func<Task>)(async () => await Program.RunMain(
                [
                    "verify",
                    "--worker", WorkerOutputPath(),
                    "--request", requestPath,
                    "--result", resultPath,
                    "--compiler-manifest", project.CompilerManifestPath,
                    "--verify-policy", "advisory",
                    "--assumption-policy", "allow"
                ],
                static (_, _) => throw new OperationCanceledException(
                    "canceled"), validatePreflight: null, cancellationToken: TestContext.CurrentContext.CancellationToken)));

        Assert.That(File.Exists(resultPath), Is.False);
    }

    [Test]
    [SupportedOSPlatform("linux")]
    public async Task InvocationRunRootIsCleanedOnPrelaunchAndLaunchFailure()
    {
        RequireContainerWorker();
        using var project = ConsumerProject.Create(IdentitySource);
        var nativeZ3Path = ContainerContract.ResolveZ3LibraryRequired();
        var baseline = await BuildOkAsync(project.BuildAsync(
            verify: false, [("_SharpProofPackageNativeZ3Path", nativeZ3Path)]));

        var prelaunchId = Guid.NewGuid().ToString("N");
        var prelaunchRoot = project.CreateInvocationRunRoot(prelaunchId);
        var prelaunch = await project.RunVerificationTargetWithInvocationIdAsync(
            prelaunchId, [("_SharpProofPackageNativeZ3Path", nativeZ3Path), ("SharpProofVerifyPolicy", "invalid")]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(prelaunch.ExitCode, Is.Not.Zero, prelaunch.Output);
            Assert.That(
                prelaunch.Output,
                Does.Contain("SharpProofVerifyPolicy must be advisory"));
            Assert.That(Directory.Exists(prelaunchRoot), Is.False,
                prelaunch.Output);
        }

        var launchFailureId = Guid.NewGuid().ToString("N");
        var launchFailureRoot = project.CreateInvocationRunRoot(launchFailureId);
        await File.WriteAllTextAsync(
            Path.Combine(launchFailureRoot, "compiler-manifest.json"),
            "{}");
        var launchFailure =
            await project.RunVerificationTargetWithInvocationIdAsync(
                launchFailureId, [                ("_SharpProofPackageNativeZ3Path", nativeZ3Path),                 ("_SharpProofCompilerManifestPath", Path.Combine(
                    launchFailureRoot,
                    "compiler-manifest.json")),                 ("_SharpProofDotNetHost",
                    Path.Combine(launchFailureRoot, "not-dotnet"))]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(launchFailure.ExitCode, Is.Not.Zero,
                launchFailure.Output);
            Assert.That(
                launchFailure.Output,
                Does.Contain("SharpProof verifier launch failed"));
            Assert.That(Directory.Exists(launchFailureRoot), Is.False,
                launchFailure.Output);
        }
    }

    [Test]
    [SupportedOSPlatform("linux")]
    public async Task NoncanonicalInvocationIdCannotEscapeRunsRoot()
    {
        RequireContainerWorker();
        using var project = ConsumerProject.Create(IdentitySource);
        var nativeZ3Path = ContainerContract.ResolveZ3LibraryRequired();
        var baseline = await BuildOkAsync(project.BuildAsync(
            verify: false, [("_SharpProofPackageNativeZ3Path", nativeZ3Path)]));

        var sentinelDirectory = Path.Combine(
            project.Root,
            "invocation-escape-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(sentinelDirectory);
        var sentinel = Path.Combine(sentinelDirectory, "harmless-sentinel.txt");
        await File.WriteAllTextAsync(sentinel, "preserve");
        var traversalId = Path.GetRelativePath(
                project.InvocationRunsDirectory,
                sentinelDirectory)
            .Replace(Path.DirectorySeparatorChar, '/');

        var result = await project.RunVerificationTargetWithInvocationIdAsync(
            traversalId, [("_SharpProofPackageNativeZ3Path", nativeZ3Path), ("_SharpProofInvocationIdIsSafe", "True"), ("_SharpProofInvocationDirectoryIsContained", "True"), ("_SharpProofCleanupInvocationIdIsSafe", "True"), ("_SharpProofCleanupInvocationDirectoryIsContained", "True"), ("SharpProofVerifyPolicy", "invalid")]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.ExitCode, Is.Not.Zero, result.Output);
            Assert.That(
                result.Output,
                Does.Contain("invocation ID must be an exact safe identifier"));
            Assert.That(Directory.Exists(sentinelDirectory), Is.True,
                result.Output);
            Assert.That(File.Exists(sentinel), Is.True, result.Output);
        }

        var safeId = Guid.NewGuid().ToString("N");
        var noncontained = await project.RunCleanupTargetAsync(
            safeId,
            sentinelDirectory);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(noncontained.ExitCode, Is.Not.Zero, noncontained.Output);
            Assert.That(
                noncontained.Output,
                Does.Contain(
                    "invocation cleanup directory must resolve canonically"));
            Assert.That(Directory.Exists(sentinelDirectory), Is.True,
                noncontained.Output);
            Assert.That(File.Exists(sentinel), Is.True, noncontained.Output);
        }
    }

    [Test]
    [SupportedOSPlatform("linux")]
    public async Task InvocationCleanupFailurePreservesDiagnosticAndRecovers()
    {
        RequireContainerWorker();
        using var project = ConsumerProject.Create(IdentitySource);
        var nativeZ3Path = ContainerContract.ResolveZ3LibraryRequired();
        var baseline = await BuildOkAsync(project.BuildAsync(
            verify: false, [("_SharpProofPackageNativeZ3Path", nativeZ3Path)]));

        var invocationId = Guid.NewGuid().ToString("N");
        var invocationRoot = project.CreateInvocationRunRoot(invocationId);
        var runsMode = File.GetUnixFileMode(project.InvocationRunsDirectory);
        File.SetUnixFileMode(
            project.InvocationRunsDirectory,
            UnixFileMode.UserRead | UnixFileMode.UserExecute);
        BuildResult failure;
        try
        {
            failure = await project.RunVerificationTargetWithInvocationIdAsync(
                invocationId, [("_SharpProofPackageNativeZ3Path", nativeZ3Path), ("SharpProofVerifyPolicy", "invalid")]);
        }
        finally
        {
            File.SetUnixFileMode(project.InvocationRunsDirectory, runsMode);
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(failure.ExitCode, Is.Not.Zero, failure.Output);
            Assert.That(
                failure.Output,
                Does.Contain("SharpProofVerifyPolicy must be advisory"));
            Assert.That(Directory.Exists(invocationRoot), Is.True,
                failure.Output);
        }

        var recovery = await project.RunCleanupTargetAsync(invocationId);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(recovery.ExitCode, Is.Zero, recovery.Output);
            Assert.That(Directory.Exists(invocationRoot), Is.False,
                recovery.Output);
        }
    }

    [Test]
    [SupportedOSPlatform("linux")]
    public async Task InvocationRunRootsAreCleanedAfterRepeatedSuccessfulBuilds()
    {
        RequireContainerWorker();
        using var project = ConsumerProject.Create(IdentitySource);
        var nativeZ3Path = ContainerContract.ResolveZ3LibraryRequired();

        var first = await project.BuildAsync(
            verify: true, [("_SharpProofPackageNativeZ3Path", nativeZ3Path)]);
        var second = await project.BuildAsync(
            verify: true, [("_SharpProofPackageNativeZ3Path", nativeZ3Path)]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(first.ExitCode, Is.Zero, first.Output);
            Assert.That(second.ExitCode, Is.Zero, second.Output);
            Assert.That(project.InvocationRunRoots, Is.Empty);
        }
    }

    [Test]
    [SupportedOSPlatform("linux")]
    public async Task CompilerFailuresDoNotAccumulateInvocationRunRoots()
    {
        RequireContainerWorker();
        using var project = ConsumerProject.Create(
            "public static class Subject { public static int Broken() { int unused; return 0; } }");

        var first = await project.BuildAsync(
            verify: true, [("WarningsAsErrors", "CS0168")]);
        var second = await project.BuildAsync(
            verify: true, [("WarningsAsErrors", "CS0168")]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(first.ExitCode, Is.Not.Zero, first.Output);
            Assert.That(second.ExitCode, Is.Not.Zero, second.Output);
            Assert.That(first.Output, Does.Contain("CS0168"));
            Assert.That(second.Output, Does.Contain("CS0168"));
            Assert.That(project.InvocationRunRoots, Is.Empty);
        }
    }

    [Test]
    [SupportedOSPlatform("linux")]
    public async Task PublicationFailureLeavesStableResultAbsent()
    {
        RequireContainerWorker();
        using var project = ConsumerProject.Create(IdentitySource);
        var sarifPath = project.VerifyOutputPath(
            "net8.0", "publication-failure.sarif");
        var failedManifestPath = project.CompilerManifestPath + ".failed";
        var baseline = await BuildOkAsync(project.BuildAsync(
            verify: true, [("SharpProofCompilerManifestFile", failedManifestPath), ("SharpProofVerifySarifFile", sarifPath)]));
        var request = await File.ReadAllTextAsync(project.RequestPath);
        var failedInvocationManifest =
            project.CompilerManifestPath + ".failed-invocation";
        File.Copy(failedManifestPath, failedInvocationManifest);
        File.Delete(project.ResultPath);
        File.Delete(sarifPath);
        var publicationDirectory = Path.GetDirectoryName(
            project.RequestPath)!;
        var invocationId = Guid.NewGuid().ToString("N");
        var invocationDirectory = project.InvocationRunRoot(invocationId);
        Directory.CreateDirectory(invocationDirectory);
        File.SetUnixFileMode(
            publicationDirectory,
            UnixFileMode.UserRead | UnixFileMode.UserExecute);
        BuildResult failed;
        try
        {
            failed = await project.RunVerificationTargetWithInvocationIdAsync(
                invocationId, [("_SharpProofCompilerManifestPath", failedInvocationManifest), ("SharpProofCompilerManifestFile", failedManifestPath), ("SharpProofVerifyPolicy", "advisory"), ("SharpProofVerifySarifFile", sarifPath), ("SharpProofVerifyCacheEnabled", "false")]);
        }
        finally
        {
            File.SetUnixFileMode(
                publicationDirectory,
                UnixFileMode.UserRead |
                UnixFileMode.UserWrite |
                UnixFileMode.UserExecute);
        }

        Assert.That(failed.ExitCode, Is.Not.Zero);
        Assert.That(failed.Output, Does.Contain("could not be published"));
        Assert.That(failed.Output, Does.Contain("SharpProof verifier failed with exit code 3."));
        Assert.That(
            await File.ReadAllTextAsync(project.RequestPath),
            Is.EqualTo(request));
        Assert.That(File.Exists(project.ResultPath), Is.False);
        Assert.That(File.Exists(sarifPath), Is.False);
        Assert.That(File.Exists(failedManifestPath),
            Is.True);
    }

    [TestCase("success")]
    [TestCase("invalid-input")]
    [TestCase("publication-failure")]
    [TestCase("canceled")]
    public async Task ParentVerifierTransactionPreservesBindingAndClassifiesPublicationFailures(string scenario)
    {
        System.ArgumentNullException.ThrowIfNull(scenario);
        RequireContainerWorker();
        using var project = ConsumerProject.Create(IdentitySource);
        _ = await BuildOkAsync(project.BuildAsync(verify: true, []));
        var stableMembers = ImmutableArray.Create(project.RequestPath, project.ResultPath, project.CompilerManifestPath);
        var originalBuilder = ImmutableDictionary.CreateBuilder<string, ImmutableArray<byte>>(StringComparer.Ordinal);
        foreach (var path in stableMembers)
        {
            System.ArgumentNullException.ThrowIfNull(path);
            var bytes = (await File.ReadAllBytesAsync(path)).ToImmutableArray();
            if (originalBuilder.ContainsKey(path))
            {
                throw new ArgumentException("An item with the same key has already been added. Key: " + path);
            }
            originalBuilder.Add(path, bytes);
        }
        var original = originalBuilder.ToImmutable();
        var invocationManifest = project.CopyCompilerManifestForInvocation();
        var privateRequest = project.VerifyOutputPath("net8.0", "parent-request.json");
        var privateResult = project.VerifyOutputPath("net8.0", "parent-result.json");
        var stableManifest = project.CompilerManifestPath;
        if (scenario == "publication-failure")
        {
            stableManifest = project.VerifyOutputPath("net8.0", "blocked-parent-manifest.json");
            Directory.CreateDirectory(stableManifest);
        }
        if (scenario == "success")
        {
            File.Delete(project.ResultPath);
        }
        var successMessages = 0;
        var engine = new BuildTaskTests.RecordingBuildEngine
        {
            MessageObserver = message =>
            {
                System.ArgumentNullException.ThrowIfNull(message);
                if (message.Message?.StartsWith("SharpProof evidence:", StringComparison.Ordinal) == true)
                {
                    // The message must follow promotion and binding validation;
                    // the success fixture deliberately starts without a stable result.
                    Assert.That(scenario, Is.EqualTo("success"));
                    SharpProof.BuildTasks.ValidatePublishedVerificationResult.ValidateFiles(
                        project.RequestPath, project.ResultPath, stableManifest, null, privateResult);
                    Assert.That(message.Message, Is.EqualTo("SharpProof evidence: request=" + project.RequestPath +
                        "; result=" + project.ResultPath + "; compiler manifest=" + stableManifest));
                    successMessages++;
                }
            }
        };
        using var task = new SharpProof.BuildTasks.RunVerifier
        {
            BuildEngine = engine,
            Executable = "dotnet",
            WorkingDirectory = Path.GetDirectoryName(project.ProjectPath)!,
            Arguments = ImmutableArray.Create(WorkerOutputPath(), "verify", "--worker", WorkerOutputPath(),
                "--request", privateRequest, "--result", privateResult,
                "--compiler-manifest", invocationManifest, "--verify-policy", "advisory", "--assumption-policy", "allow",
                "--cache-enabled", "false", "--publish-request", project.RequestPath,
                "--publish-result", scenario == "invalid-input" ? project.RequestPath : project.ResultPath,
                "--publish-compiler-manifest", stableManifest)
                .Select(argument => new Microsoft.Build.Utilities.TaskItem(argument)).ToArray()
        };
        bool completed;
        if (scenario == "canceled")
        {
            using var held = await PublicationLease.AcquireAsync(stableMembers, TestContext.CurrentContext.CancellationToken);
            var executing = Task.Run(task.Execute);
            try
            {
                await engine.WorkerReported.Task.WaitAsync(TimeSpan.FromSeconds(10));
                Assert.That(await Task.WhenAny(executing, Task.Delay(100)), Is.Not.SameAs(executing));
                task.Cancel();
                completed = await executing.WaitAsync(TimeSpan.FromSeconds(10));
            }
            finally
            {
                task.Cancel();
                await executing.WaitAsync(TimeSpan.FromSeconds(10));
            }
        }
        else
        {
            completed = task.Execute();
        }
        Assert.That(completed, Is.True);
        Assert.That(task.ExitCode, Is.EqualTo(scenario switch
        {
            "success" => 0,
            "invalid-input" => 2,
            "publication-failure" => 3,
            _ => -1
        }), string.Join('\n', engine.Messages.Select(message => message.Message)));
        Assert.That(successMessages, Is.EqualTo(scenario == "success" ? 1 : 0));
        if (scenario is "success" or "publication-failure")
        {
            Assert.That(engine.Messages.Select(message => message.Message), Has.Some.Contains("SharpProof staged evidence:"));
        }
        if (scenario == "success")
        {
            var request = WorkerProtocolJson.DeserializeRequest(await File.ReadAllTextAsync(project.RequestPath))!;
            var response = WorkerProtocolJson.DeserializeResponse(await File.ReadAllTextAsync(project.ResultPath))!;
            _ = await AssertPublicationBindingAsync(request, response);
            var privateResponse = WorkerProtocolJson.DeserializeResponse(await File.ReadAllTextAsync(privateResult))!;
            Assert.That(response.InputHash, Is.EqualTo(privateResponse.InputHash));
            Assert.That(response.RequestHash, Is.Not.EqualTo(privateResponse.RequestHash));
        }
        else
        {
            foreach (var member in stableMembers)
            {
                Assert.That(await File.ReadAllBytesAsync(member), Is.EqualTo(original[member]));
            }
            if (scenario == "invalid-input")
            {
                Assert.That(File.Exists(privateRequest), Is.False);
                Assert.That(File.Exists(privateResult), Is.False);
                Assert.That(engine.Messages.Select(message => message.Message),
                    Has.Some.Contains("SharpProof launcher input is invalid: ArgumentException"));
            }
            else if (scenario == "publication-failure")
            {
                Assert.That(File.Exists(privateResult), Is.True);
                Assert.That(engine.Messages.Select(message => message.Message),
                    Has.Some.Contains("SharpProof worker result could not be published."));
            }
        }
        Assert.That(await File.ReadAllBytesAsync(invocationManifest), Is.EqualTo(original[project.CompilerManifestPath]));
    }

    [Test]
    public async Task AliasedPublicationPathsAreRejectedWithoutChangingStableOutputs()
    {
        RequireContainerWorker();
        using var project = ConsumerProject.Create(IdentitySource);
        var baseline = await BuildOkAsync(project.BuildAsync(verify: true, []));
        var request = await File.ReadAllTextAsync(project.RequestPath);
        var result = await File.ReadAllTextAsync(project.ResultPath);

        var failed = await project.RunVerificationTargetAsync(
[("_SharpProofCompilerManifestPath", project.CompilerManifestPath), ("SharpProofVerifyResultFile", project.RequestPath)]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(failed.ExitCode, Is.Not.Zero);
            Assert.That(
                failed.Output,
                Does.Contain("SharpProof output paths must not alias input paths."));
            Assert.That(
                await File.ReadAllTextAsync(project.RequestPath),
                Is.EqualTo(request));
            Assert.That(
                await File.ReadAllTextAsync(project.ResultPath),
                Is.EqualTo(result));
        }

        failed = await project.RunVerificationTargetAsync(
[("_SharpProofCompilerManifestPath", project.CompilerManifestPath), ("SharpProofVerifySarifFile", project.RequestPath)]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(failed.ExitCode, Is.Not.Zero);
            Assert.That(
                failed.Output,
                Does.Contain("SharpProof output paths must not alias input paths."));
            Assert.That(
                await File.ReadAllTextAsync(project.RequestPath),
                Is.EqualTo(request));
            Assert.That(
                await File.ReadAllTextAsync(project.ResultPath),
                Is.EqualTo(result));
        }

        failed = await project.RunVerificationTargetAsync(
[("_SharpProofCompilerManifestPath", project.CompilerManifestPath), ("SharpProofVerifySarifFile", project.ResultPath)]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(failed.ExitCode, Is.Not.Zero);
            Assert.That(
                failed.Output,
                Does.Contain("SharpProof output paths must be distinct."));
            Assert.That(
                await File.ReadAllTextAsync(project.RequestPath),
                Is.EqualTo(request));
            Assert.That(
                await File.ReadAllTextAsync(project.ResultPath),
                Is.EqualTo(result));
        }
    }

    [Test]
    public async Task WorkerRuntimeCompanionAliasIsRejectedBeforeInvalidationDeletesIt()
    {
        RequireContainerWorker();
        using var project = ConsumerProject.Create(IdentitySource);
        var collisionWorker = project.CollisionWorkerPath;
        var collisionCompanion = await StageCollisionWorkerAsync(project);
        var workerBytes = (await File.ReadAllBytesAsync(collisionWorker)).ToImmutableArray();
        var companionBytes = (await File.ReadAllBytesAsync(collisionCompanion)).ToImmutableArray();
        var privateManifest = project.CopyCompilerManifestForInvocation();
        var failed = await project.RunVerificationTargetAsync(
[("_SharpProofCompilerManifestPath", privateManifest), ("SharpProofWorkerPath", collisionWorker), ("_SharpProofTestWorkerPath", collisionWorker), ("SharpProofVerifyResultFile", collisionCompanion), ("_SharpProofSkipTestInvalidation", "true")]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(failed.ExitCode, Is.Not.Zero);
            Assert.That(
                failed.Output.Contains(
                    "SharpProof launcher input is invalid: ArgumentException",
                    StringComparison.Ordinal),
                Is.True,
                failed.Output);
            Assert.That(File.Exists(collisionWorker), Is.True);
            Assert.That(File.Exists(collisionCompanion), Is.True);
            Assert.That(failed.Output, Does.Contain("SharpProof verifier failed with exit code 2."));
            Assert.That(await File.ReadAllBytesAsync(collisionWorker), Is.EqualTo(workerBytes));
            Assert.That(await File.ReadAllBytesAsync(collisionCompanion), Is.EqualTo(companionBytes));
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task SymlinkedWorkerCompanionIsRejectedBeforeInvalidationDeletesIt(bool workerLeafAlias)
    {
        RequireContainerWorker();
        using var project = ConsumerProject.Create(IdentitySource);
        var collisionWorker = project.CollisionWorkerPath;
        var collisionCompanion = await StageCollisionWorkerAsync(project);
        var expectedWorkerBytes = (await File.ReadAllBytesAsync(collisionWorker)).ToImmutableArray();
        var expectedBytes = (await File.ReadAllBytesAsync(collisionCompanion)).ToImmutableArray();
        var symbolicAlias = Path.Combine(
            Path.GetDirectoryName(project.ResultPath)!,
            "symlinked-result.json");
        File.CreateSymbolicLink(symbolicAlias, collisionCompanion);
        var declaredWorker = collisionWorker;
        if (workerLeafAlias)
        {
            var aliasDirectory = Path.GetDirectoryName(collisionWorker)! + "-alias";
            Directory.CreateDirectory(aliasDirectory);
            declaredWorker = Path.Combine(aliasDirectory, "worker-alias.dll");
            File.CreateSymbolicLink(declaredWorker, collisionWorker);
        }
        var failed = await project.RunVerificationTargetAsync(
[("_SharpProofCompilerManifestPath", project.CopyCompilerManifestForInvocation()), ("SharpProofWorkerPath", declaredWorker), ("_SharpProofTestWorkerPath", declaredWorker), ("SharpProofVerifyResultFile", symbolicAlias), ("_SharpProofSkipTestInvalidation", "true")]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(failed.ExitCode, Is.Not.Zero);
            Assert.That(failed.Output, Does.Contain("SharpProof launcher input is invalid: ArgumentException"));
            Assert.That(failed.Output, Does.Contain("SharpProof verifier failed with exit code 2."));
            Assert.That(File.Exists(collisionCompanion), Is.True);
            Assert.That(await File.ReadAllBytesAsync(collisionWorker), Is.EqualTo(expectedWorkerBytes));
            Assert.That(
                await File.ReadAllBytesAsync(collisionCompanion),
                Is.EqualTo(expectedBytes));
        }
    }

    private static async Task<string> StageCollisionWorkerAsync(
        ConsumerProject project)
    {
        System.ArgumentNullException.ThrowIfNull(project);
        var baseline = await BuildOkAsync(project.BuildAsync(verify: true, []));

        var sourceWorker = WorkerOutputPath();
        var collisionWorker = project.CollisionWorkerPath;
        Directory.CreateDirectory(Path.GetDirectoryName(collisionWorker)!);
        File.Copy(sourceWorker, collisionWorker, overwrite: true);
        foreach (var extension in ImmutableArray.Create(".deps.json", ".runtimeconfig.json"))
        {
            File.Copy(
                Path.ChangeExtension(sourceWorker, extension),
                Path.ChangeExtension(collisionWorker, extension),
                overwrite: true);
        }

        return Path.ChangeExtension(collisionWorker, ".deps.json");
    }

    [Test]
    public async Task WorkerCacheDirectoryAliasIsRejectedBeforeInvalidationDeletesIt()
    {
        RequireContainerWorker();
        using var project = ConsumerProject.Create(IdentitySource);
        var baseline = await BuildOkAsync(project.BuildAsync(verify: true, []));

        var stableRequest = (await File.ReadAllBytesAsync(project.RequestPath)).ToImmutableArray();
        var stableResult = (await File.ReadAllBytesAsync(project.ResultPath)).ToImmutableArray();
        var stableManifest = (await File.ReadAllBytesAsync(
            project.CompilerManifestPath)).ToImmutableArray();
        foreach (var cachePath in ImmutableArray.Create(project.ResultPath, project.RequestPath, project.CompilerManifestPath, WorkerOutputPath()))
        {
            var failed = await project.RunVerificationTargetAsync(
[("_SharpProofCompilerManifestPath", project.CompilerManifestPath), ("SharpProofVerifyCacheDirectory", cachePath)]);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(failed.ExitCode, Is.Not.Zero, cachePath);
                Assert.That(
                    failed.Output,
                    Does.Contain(
                        "SharpProof output, input, cache, and worker paths must be distinct."),
                    cachePath);
                Assert.That(File.Exists(project.RequestPath), Is.True, cachePath);
                Assert.That(File.Exists(project.ResultPath), Is.True, cachePath);
                Assert.That(
                    File.Exists(project.CompilerManifestPath),
                    Is.True,
                    cachePath);
                Assert.That(
                    await File.ReadAllBytesAsync(project.RequestPath),
                    Is.EqualTo(stableRequest),
                    cachePath);
                Assert.That(
                    await File.ReadAllBytesAsync(project.ResultPath),
                    Is.EqualTo(stableResult),
                    cachePath);
                Assert.That(
                    await File.ReadAllBytesAsync(project.CompilerManifestPath),
                    Is.EqualTo(stableManifest),
                    cachePath);
            }
        }
    }
}
