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
    public async Task AssumptionSeverityIncludesUsedEvidence()
    {
        RequireContainerWorker();
        using var project = await ConsumerProject.CreateAsync(
            """
            using SharpProof.Attributes;
            public static class Subject {
                public static long NonNegative(long value) {
                    Contract.Assume(value >= 0);
                    Contract.Ensures(Contract.Result<long>() >= 0);
                    return value;
                }
            }
            """);

        var allowed = await BuildOkAsync(project.BuildAsync(
            verify: true, [("SharpProofAssumptionPolicy", "allow")]));
        Assert.That(allowed.Output, Does.Contain("info SP0048"));
        var invocationManifest = await project.CopyCompilerManifestForInvocationAsync();

        var warning = await BuildOkAsync(project.RunVerificationTargetAsync(
[("_SharpProofCompilerManifestPath", invocationManifest), ("SharpProofAssumptionPolicy", "warn")]));
        Assert.That(warning.Output, Does.Contain("warning SP0048"));

        var error = await project.RunVerificationTargetAsync(
[("_SharpProofCompilerManifestPath", invocationManifest), ("SharpProofAssumptionPolicy", "error")]);
        Assert.That(error.ExitCode, Is.Not.Zero);
        Assert.That(error.Output, Does.Contain("error SP0048"));
        Assert.That(
            error.Output,
            Does.Not.Contain("SharpProof verifier failed with exit code"));
    }

    [Test]
    public async Task EffectsFeatureRetainsContractAssumptionsForEffectClaims()
    {
        RequireContainerWorker();
        using var project = await ConsumerProject.CreateAsync(
            """
            using SharpProof.Attributes;
            public static class Subject {
                [DoesNotThrow]
                public static int Divide(int divisor) {
                    Contract.Assume(divisor != 0);
                    return 10 / divisor;
                }
            }
            """);

        var build = await BuildOkAsync(project.BuildAsync(
            verify: true, [("SharpProofFeatures", "effects"), ("SharpProofAssumptionPolicy", "allow")]));
        Assert.That(build.Output, Does.Contain("info SP0048"));

        var request = WorkerProtocolJson.DeserializeRequest(
            await File.ReadAllTextAsync(project.RequestPath))!;
        var artifact = await CompilerManifestArtifact.ReadAsync(
            request.CompilerManifest.Path);
        var response = WorkerProtocolJson.DeserializeResponse(
            await File.ReadAllTextAsync(project.ResultPath))!;
        var claim = response.ClaimResults.Single();
        var callable = response.CallableResults.Single();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(artifact.Features, Is.EqualTo(WorkerFeatureSet.Effects));
            Assert.That(callable.Assumptions,
                Has.One.Matches<WorkerAssumptionEvidence>(assumption =>
                    assumption.Kind == WorkerAssumptionKind.UserAssume));
            Assert.That(claim.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven));
            Assert.That(claim.Assumptions,
                Has.One.Matches<WorkerAssumptionEvidence>(assumption =>
                    assumption.Kind == WorkerAssumptionKind.UserAssume));
        }
    }

    [Test]
    public async Task AssumptionSeverityIncludesDeclaredEvidence()
    {
        RequireContainerWorker();
        using var trusted = await ConsumerProject.CreateAsync(
            """
            using SharpProof.Attributes;
            public static class Subject {
                [SharpProofTrusted("reviewed boundary")]
                public static long Identity(long value) => value;
            }
            """);
        var declared = await trusted.BuildAsync(
            verify: true, [("SharpProofAssumptionPolicy", "error")]);
        Assert.That(declared.ExitCode, Is.Not.Zero);
        Assert.That(declared.Output, Does.Contain("error SP0048"));
        Assert.That(
            declared.Output,
            Does.Not.Contain("SharpProof verifier failed with exit code"));
        Assert.That(
            declared.Output,
            Does.Contain("total=1, user=0, trusted=1"));
    }

    [Test]
    public async Task IncrementalBuildIsDeterministicAndKeepsResultStable()
    {
        RequireContainerWorker();
        using var project = await ConsumerProject.CreateAsync(IdentitySource);
        var first = await BuildOkAsync(project.BuildAsync(verify: true, []));
        var firstJson = await File.ReadAllTextAsync(project.ResultPath);
        var firstWrite = File.GetLastWriteTimeUtc(project.ResultPath);

        var second = await BuildOkAsync(project.BuildAsync(verify: true, []));
        var secondJson = await File.ReadAllTextAsync(project.ResultPath);
        var secondWrite = File.GetLastWriteTimeUtc(project.ResultPath);
        var firstResponse = WorkerProtocolJson.DeserializeResponse(firstJson)!;
        var secondResponse =
            WorkerProtocolJson.DeserializeResponse(secondJson)!;

        Assert.That(
            SemanticPayload(secondResponse),
            Is.EqualTo(SemanticPayload(firstResponse)));
        Assert.That(secondWrite, Is.GreaterThan(firstWrite));
        Assert.That(second.Output, Does.Contain("SharpProof Proven"));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                firstResponse.Summary.CacheStatus,
                Is.EqualTo(WorkerCacheStatus.Written));
            Assert.That(
                secondResponse.Summary.CacheStatus,
                Is.EqualTo(WorkerCacheStatus.Hit));
            Assert.That(
                firstResponse.Summary.ElapsedMilliseconds,
                Is.GreaterThanOrEqualTo(0));
            Assert.That(
                secondResponse.Summary.ElapsedMilliseconds,
                Is.GreaterThanOrEqualTo(0));
        }

        const uint changedMethodRlimit =
            WorkerBudgets.DefaultMethodRlimit - 1;
        var changed = await BuildOkAsync(project.BuildAsync(
            verify: true, [            (
                "SharpProofVerifyMethodRlimit",
                changedMethodRlimit.ToString(
                    System.Globalization.CultureInfo.InvariantCulture))]));
        var changedRequest = WorkerProtocolJson.DeserializeRequest(
            await File.ReadAllTextAsync(project.RequestPath))!;
        var changedResponse = WorkerProtocolJson.DeserializeResponse(
            await File.ReadAllTextAsync(project.ResultPath))!;
        Assert.That(
            changedRequest.Budgets.MethodRlimit,
            Is.EqualTo(changedMethodRlimit));
        Assert.That(
            changedResponse.InputHash,
            Is.Not.EqualTo(firstResponse.InputHash));
        Assert.That(
            File.GetLastWriteTimeUtc(project.ResultPath),
            Is.GreaterThan(secondWrite));
    }

    [Test]
    public async Task CompilerOptionChangesReuseEquivalentSemanticArtifacts()
    {
        RequireContainerWorker();
        using var project = await ConsumerProject.CreateAsync(IdentitySource);
        _ = await BuildOkAsync(project.BuildAsync(verify: true, []));
        var firstRequest = WorkerProtocolJson.DeserializeRequest(
            await File.ReadAllTextAsync(project.RequestPath))!;
        var firstResponse = WorkerProtocolJson.DeserializeResponse(
            await File.ReadAllTextAsync(project.ResultPath))!;
        var firstArtifact = await AssertPublicationBindingAsync(
            firstRequest, firstResponse);
        var firstCompilation = CompilerManifestArtifactJson.Deserialize(
            System.Text.Encoding.UTF8.GetString(firstArtifact.Bytes.AsSpan()),
            cancellationToken: TestContext.CurrentContext.CancellationToken);
        var firstWrite = File.GetLastWriteTimeUtc(project.ResultPath);

        _ = await BuildOkAsync(project.BuildAsync(
            verify: true, [("LangVersion", "13.0"), ("Nullable", "annotations"), ("CheckForOverflowUnderflow", "true"), ("Optimize", "false"), ("AllowUnsafeBlocks", "true"), ("Deterministic", "false"), ("PlatformTarget", "x64")]));
        var changedRequest = WorkerProtocolJson.DeserializeRequest(
            await File.ReadAllTextAsync(project.RequestPath))!;
        var changedResponse = WorkerProtocolJson.DeserializeResponse(
            await File.ReadAllTextAsync(project.ResultPath))!;
        var changedArtifact = await AssertPublicationBindingAsync(
            changedRequest, changedResponse);
        var changedCompilation = CompilerManifestArtifactJson.Deserialize(
            System.Text.Encoding.UTF8.GetString(changedArtifact.Bytes.AsSpan()),
            cancellationToken: TestContext.CurrentContext.CancellationToken);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                JsonSerializer.Serialize(changedCompilation.Compilation.Options, WorkerProtocolJson.Options),
                Is.Not.EqualTo(JsonSerializer.Serialize(firstCompilation.Compilation.Options, WorkerProtocolJson.Options)),
                "The retained compiler options must reflect the changed compilation.");
            Assert.That(changedCompilation.Compilation.SyntaxTrees, Is.Not.Empty);
            Assert.That(changedCompilation.Compilation.References, Is.Not.Empty);
            Assert.That(changedRequest.CompilerManifest.Sha256, Is.Not.EqualTo(firstRequest.CompilerManifest.Sha256));
            Assert.That(changedResponse.InputHash, Is.Not.EqualTo(firstResponse.InputHash),
                "The complete worker response cache binds the full compiler snapshot bytes.");
            Assert.That(firstResponse.Summary.CacheStatus, Is.EqualTo(WorkerCacheStatus.Written));
            Assert.That(changedResponse.Summary.CacheStatus, Is.EqualTo(WorkerCacheStatus.Written));
            Assert.That(changedArtifact.ManifestHash, Is.EqualTo(firstArtifact.ManifestHash));
            Assert.That(
                JsonSerializer.Serialize(changedCompilation.Manifest, WorkerProtocolJson.Options),
                Is.EqualTo(JsonSerializer.Serialize(firstCompilation.Manifest, WorkerProtocolJson.Options)),
                "All callable and claim identities must remain stable.");
            Assert.That(
                JsonSerializer.Serialize(changedCompilation.Callables, WorkerProtocolJson.Options),
                Is.EqualTo(JsonSerializer.Serialize(firstCompilation.Callables, WorkerProtocolJson.Options)),
                "The selected callable IR must remain equivalent.");
            Assert.That(
                JsonSerializer.Serialize(changedCompilation.ReachableSource, WorkerProtocolJson.Options),
                Is.EqualTo(JsonSerializer.Serialize(firstCompilation.ReachableSource, WorkerProtocolJson.Options)),
                "Reachable source IR must remain equivalent.");
            Assert.That(SemanticPayload(changedResponse), Is.EqualTo(SemanticPayload(firstResponse)));
            Assert.That(firstResponse.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));
            Assert.That(changedResponse.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));
            Assert.That(firstResponse.ClaimResults.Single().Outcome, Is.EqualTo(WorkerClaimOutcome.Proven));
            Assert.That(changedResponse.ClaimResults.Single().Outcome, Is.EqualTo(WorkerClaimOutcome.Proven));
            Assert.That(
                File.GetLastWriteTimeUtc(project.ResultPath),
                Is.GreaterThan(firstWrite));
        }

        _ = await BuildOkAsync(project.RunVerificationTargetAsync(
            [("_SharpProofCompilerManifestPath", await project.CopyCompilerManifestForInvocationAsync())]));
        var replayRequest = WorkerProtocolJson.DeserializeRequest(
            await File.ReadAllTextAsync(project.RequestPath))!;
        var replayResponse = WorkerProtocolJson.DeserializeResponse(
            await File.ReadAllTextAsync(project.ResultPath))!;
        var replayArtifact = await AssertPublicationBindingAsync(replayRequest, replayResponse);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(replayArtifact.Bytes, Is.EqualTo(changedArtifact.Bytes));
            Assert.That(replayRequest.CompilerManifest.Sha256, Is.EqualTo(changedRequest.CompilerManifest.Sha256));
            Assert.That(replayResponse.InputHash, Is.EqualTo(changedResponse.InputHash));
            Assert.That(replayResponse.Summary.CacheStatus, Is.EqualTo(WorkerCacheStatus.Hit));
            Assert.That(replayResponse.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));
            Assert.That(replayResponse.ClaimResults.Single().Outcome, Is.EqualTo(WorkerClaimOutcome.Proven));
            Assert.That(SemanticPayload(replayResponse), Is.EqualTo(SemanticPayload(changedResponse)));
        }
    }

    [TestCase("8.0.400", false)]
    [TestCase("9.0.299", false)]
    [TestCase("9.0.300", true)]
    public async Task AnalyzerRequiresRoslyn414(string sdkVersion, bool supported)
    {
        using var project = await ConsumerProject.CreateAsync(IdentitySource);
        var build = await project.BuildAsync(verify: false, [("NETCoreSdkVersion", sdkVersion)]);
        if (supported)
        {
            Assert.That(build.ExitCode, Is.Zero, build.Output);
        }
        else
        {
            Assert.That(build.ExitCode, Is.Not.Zero, build.Output);
            Assert.That(build.Output, Does.Contain("SPB011").And.Contain("Roslyn 4.14"));
        }
    }

    [Test]
    public async Task VerificationFailsExplicitlyOnUnsupportedHosts()
    {
        using var project = await ConsumerProject.CreateAsync(IdentitySource);

        // Simulate a host outside the support matrix.
        var build = await project.BuildAsync(
            verify: true,
            [("_SharpProofVerifierHostSupported", "false")]);

        Assert.That(build.ExitCode, Is.Not.Zero, build.Output);
        Assert.That(
            build.Output,
            Does.Contain(
                "SPB020: SharpProof verification is not supported on this build host"));
    }

    [Test]
    public async Task PackagePropertiesMatchProtocolDefaults()
    {
        var repository = TestRepository.FindRoot();
        var portableProps = XDocument.Parse(await File.ReadAllTextAsync(Path.Combine(
            repository,
            "src/SharpProof.Package",
            "build",
            "SharpProof.props"), TestContext.CurrentContext.CancellationToken));
        var verifierProps = XDocument.Parse(await File.ReadAllTextAsync(Path.Combine(
            repository,
            "src/SharpProof.Verifier",
            "build",
            "SharpProof.Verifier.props"), TestContext.CurrentContext.CancellationToken));
        var verifierDefaults = XDocument.Parse(await File.ReadAllTextAsync(Path.Combine(
            repository,
            "src/SharpProof.Verifier",
            "build",
            "SharpProof.Verifier.defaults.props"), TestContext.CurrentContext.CancellationToken));
        var properties = verifierDefaults
            .Descendants()
            .Where(static element =>
                element.Parent?.Name.LocalName == "PropertyGroup")
            .GroupBy(
                static element => element.Name.LocalName,
                StringComparer.Ordinal)
            .ToImmutableDictionary(
                static group => group.Key,
                static group => group.Last().Value,
                StringComparer.Ordinal);
        var compilerVisible = CompilerVisibleProperties(portableProps)
            .Concat(CompilerVisibleProperties(verifierProps));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                compilerVisible,
                Is.SupersetOf(
                    s_publicPolicyProperties.Concat(
                        s_analyzerConfigurationProperties)));
            Assert.That(
                uint.Parse(
                    properties["SharpProofVerifyQueryRlimit"],
                    CultureInfo.InvariantCulture),
                Is.EqualTo(WorkerBudgets.DefaultQueryRlimit));
            Assert.That(
                uint.Parse(
                    properties["SharpProofVerifyMethodRlimit"],
                    CultureInfo.InvariantCulture),
                Is.EqualTo(WorkerBudgets.DefaultMethodRlimit));
            Assert.That(
                int.Parse(properties[
                        "SharpProofVerifyMethodWallTimeMilliseconds"],
                    CultureInfo.InvariantCulture),
                Is.EqualTo(
                    WorkerBudgets.DefaultMethodWallTimeMilliseconds));
            Assert.That(
                int.Parse(properties[
                        "SharpProofVerifyProjectWallTimeMilliseconds"],
                    CultureInfo.InvariantCulture),
                Is.EqualTo(
                    WorkerBudgets.DefaultProjectWallTimeMilliseconds));
            Assert.That(
                int.Parse(properties[
                        "SharpProofVerifyMaximumExpressionDepth"],
                    CultureInfo.InvariantCulture),
                Is.EqualTo(
                    WorkerBudgets.DefaultMaximumExpressionDepth));
            Assert.That(
                int.Parse(properties[
                        "SharpProofVerifyTerminationGraceMilliseconds"],
                    CultureInfo.InvariantCulture),
                Is.EqualTo(
                    WorkerLauncherDefaults.TerminationGraceMilliseconds));
            Assert.That(
                bool.Parse(properties["SharpProofVerifyCacheEnabled"]),
                Is.True);
            Assert.That(
                long.Parse(properties[
                        "SharpProofVerifyCacheMaximumBytes"],
                    CultureInfo.InvariantCulture),
                Is.EqualTo(WorkerCacheOptions.DefaultMaximumBytes));
            Assert.That(
                properties.ContainsKey("SharpProofVerifySarifFile"),
                Is.False,
                "SARIF projection must remain opt-in.");
        }
    }

    [Test]
    public async Task CompilerManifestPropertiesAreVisibleBeforeEditorConfigGeneration()
    {
        var repository = TestRepository.FindRoot();
        var packageProps = XDocument.Parse(await File.ReadAllTextAsync(Path.Combine(
            repository,
            "src/SharpProof.Verifier",
            "build",
            "SharpProof.Verifier.props"), TestContext.CurrentContext.CancellationToken));
        var portableTargets = XDocument.Parse(await File.ReadAllTextAsync(Path.Combine(
            repository,
            "src/SharpProof.Package",
            "build",
            "SharpProof.targets"), TestContext.CurrentContext.CancellationToken));
        var targets = XDocument.Parse(await File.ReadAllTextAsync(Path.Combine(
            repository,
            "src/SharpProof.Verifier",
            "build",
            "SharpProof.Verifier.targets"), TestContext.CurrentContext.CancellationToken));
        var initialize = targets
            .Descendants("Target")
            .Single(static target =>
                target.Attribute("Name")?.Value ==
                "_SharpProofInitializeVerify");
        var resolvePaths = targets
            .Descendants("Target")
            .Single(static target =>
                target.Attribute("Name")?.Value ==
                "_SharpProofResolveVerificationPaths");
        var verifyCore = targets
            .Descendants("Target")
            .Single(static target =>
                target.Attribute("Name")?.Value ==
                "_SharpProofVerifyCore");
        var reset = targets
            .Descendants("Target")
            .Single(static target =>
                target.Attribute("Name")?.Value ==
                "SharpProofResetPublishedVerification");
        var cleanup = targets
            .Descendants("Target")
            .Single(static target =>
                target.Attribute("Name")?.Value ==
                "_SharpProofCleanupInvocation");
        var invocation = verifyCore
            .Descendants("SharpProof.BuildTasks.RunVerifier")
            .Single();
        var resetTask = reset
            .Descendants("SharpProof.BuildTasks.ResetPublishedVerification")
            .Single();
        var cleanupCall = verifyCore
            .Elements("CallTarget")
            .Single(static call =>
                call.Attribute("Targets")?.Value ==
                "_SharpProofCleanupInvocation");
        var cleanupOnError = verifyCore
            .Elements("OnError")
            .Single(static onError =>
                onError.Attribute("ExecuteTargets")?.Value ==
                "_SharpProofCleanupInvocation");
        var cleanupElements = cleanup.Elements().ToImmutableArray();
        var cleanupRemove = cleanup.Elements("RemoveDir").Single();
        var cleanupSafetyErrors = cleanup.Elements("Error").ToImmutableArray();
        var verifyCoreElements = verifyCore.Elements().ToImmutableArray();
        var runnerTasks = targets.Descendants("UsingTask")
            .Where(static task => task.Attribute("TaskName")?.Value ==
                "SharpProof.BuildTasks.RunVerifier")
            .ToImmutableArray();
        var coreRunnerTask = runnerTasks.Single(static task => task.Attribute("Condition")?.Value ==
            "'$(MSBuildRuntimeType)' == 'Core'");
        var fullNet472RunnerTask = runnerTasks.Single(static task => task.Attribute("AssemblyFile")?.Value ==
            "$(_SharpProofNet472BuildTasksPath)");
        var fullRunnerTask = runnerTasks.Single(static task => task.Attribute("Runtime")?.Value ==
            "NET");
        var verifierExitError = verifyCore.Descendants("Error")
            .Single(static error => error.Attribute("Text")?.Value.StartsWith(
                "SharpProof verifier failed with exit code",
                StringComparison.Ordinal) == true);
        var arguments = string.Join(
            " ",
            verifyCore.Descendants("_SharpProofVerifierArgument")
                .Select(static argument => argument.Attribute("Include")?.Value));
        var targetXml = targets.ToString(SaveOptions.DisableFormatting);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                CompilerVisibleProperties(packageProps),
                Is.SupersetOf(s_compilerManifestProperties));
            Assert.That(
                portableTargets.Descendants("Target")
                    .Select(static target =>
                        target.Attribute("Name")?.Value),
                Has.None.EqualTo("_SharpProofVerifyCore"));
            Assert.That(
                initialize.Attribute("BeforeTargets")?.Value
                    .Split(';', StringSplitOptions.RemoveEmptyEntries),
                Does.Contain("GenerateMSBuildEditorConfigFile"));
            Assert.That(
                initialize.Attribute("BeforeTargets")?.Value
                    .Split(';', StringSplitOptions.RemoveEmptyEntries),
                Does.Contain(
                    "GenerateMSBuildEditorConfigFileShouldRun"));
            Assert.That(
                initialize.Descendants(
                    "_SharpProofCompilerManifestPath"),
                Is.Not.Empty);
            Assert.That(
                initialize.Descendants(
                    "_SharpProofCompilationTargetFramework"),
                Is.Not.Empty);
            Assert.That(
                resolvePaths.Descendants(
                    "SharpProofCompilerManifestFile"),
                Is.Not.Empty);
            Assert.That(
                arguments,
                Does.Contain("--compiler-manifest")
                    .And.Contain("$(_SharpProofCompilerManifestPath)")
                    .And.Contain("--publish-compiler-manifest")
                    .And.Contain(
                        "$(_SharpProofEffectiveCompilerManifestFile)"));
            Assert.That(
                invocation.Attribute("WorkingDirectory")?.Value,
                Is.EqualTo("$(MSBuildProjectDirectory)"));
            Assert.That(
                resetTask.Attribute("ProjectDirectory")?.Value,
                Is.EqualTo("$(MSBuildProjectDirectory)"));
            Assert.That(
                s_reconstructionArguments.Where(arguments.Contains),
                Is.Empty);
            Assert.That(
                invocation.Attribute("Executable")?.Value,
                Is.EqualTo("$(_SharpProofDotNetHost)"));
            Assert.That(
                invocation.Elements("Output").Any(static output =>
                    output.Attribute("TaskParameter")?.Value ==
                        "HasStructuredError" &&
                    output.Attribute("PropertyName")?.Value ==
                        "_SharpProofVerifierHasStructuredError"),
                Is.True);
            Assert.That(
                cleanup.Attribute("Condition")?.Value,
                Is.EqualTo("'$(_SharpProofInvocationId)' != ''"));
            Assert.That(
                cleanupRemove.Attribute("Directories")?.Value,
                Is.EqualTo("$(_SharpProofCleanupInvocationDirectoryFullPath)"));
            Assert.That(
                cleanupSafetyErrors.Count(static error =>
                    error.Attribute("Text")?.Value.Contains(
                        "exact safe identifier",
                        StringComparison.Ordinal) == true),
                Is.EqualTo(1));
            Assert.That(
                cleanupSafetyErrors.Count(static error =>
                    error.Attribute("Text")?.Value.Contains(
                        "resolve canonically",
                        StringComparison.Ordinal) == true),
                Is.EqualTo(1));
            Assert.That(
                cleanupSafetyErrors.Select(error =>
                    cleanupElements.IndexOf(error)),
                Is.All.LessThan(cleanupElements.IndexOf(cleanupRemove)),
                "Cleanup validation must run before RemoveDir.");
            Assert.That(
                cleanupCall.Attribute("Condition"),
                Is.Null,
                "Successful verification must not be the only cleanup path.");
            Assert.That(
                cleanupOnError.Attribute("ExecuteTargets")?.Value,
                Is.EqualTo("_SharpProofCleanupInvocation"));
            Assert.That(
                verifyCoreElements.IndexOf(cleanupCall),
                Is.GreaterThan(
                    verifyCoreElements.IndexOf(invocation)),
                "Cleanup must run after result validation and diagnostics.");
            Assert.That(verifyCore.Descendants("SharpProof.BuildTasks.ValidatePublishedVerificationResult"), Is.Empty,
                "RunVerifier validates publication while holding its member leases.");
            Assert.That(
                verifierExitError.Attribute("Condition")?.Value,
                Does.Contain(
                    "'$(_SharpProofVerifierHasStructuredError)' != 'true'"));
            Assert.That(verifyCore.Descendants("Exec"), Is.Empty);
            Assert.That(runnerTasks, Has.Length.EqualTo(3));
            Assert.That(coreRunnerTask.Attribute("AssemblyFile")?.Value, Is.EqualTo("$(_SharpProofBuildTasksPath)"));
            Assert.That(fullRunnerTask.Attribute("AssemblyFile")?.Value, Is.EqualTo("$(_SharpProofBuildTasksPath)"));
            Assert.That(fullNet472RunnerTask.Attribute("Runtime"), Is.Null);
            Assert.That(fullNet472RunnerTask.Attribute("TaskFactory"), Is.Null);
            Assert.That(fullNet472RunnerTask.Attribute("Condition")?.Value,
                Does.Contain("'$(MSBuildRuntimeType)' == 'Full'")
                    .And.Contain("'$(MSBuildRuntimeType)' == 'Mono'")
                    .And.Contain("VersionGreaterThanOrEquals('$(MSBuildVersion)', '17.14')")
                    .And.Contain("VersionLessThan('$(MSBuildVersion)', '18.0')"));
            Assert.That(coreRunnerTask.Attribute("Runtime"), Is.Null);
            Assert.That(coreRunnerTask.Attribute("TaskFactory"), Is.Null);
            Assert.That(fullRunnerTask.Attribute("TaskFactory")?.Value, Is.EqualTo("TaskHostFactory"));
            Assert.That(fullRunnerTask.Attribute("Condition")?.Value,
                Does.Contain("'$(MSBuildRuntimeType)' == 'Full'")
                    .And.Contain("'$(UsingMicrosoftNETSdk)' == 'true'")
                    .And.Contain("VersionGreaterThanOrEquals('$(MSBuildVersion)', '18.0')"));
            Assert.That(
                s_reconstructionListArtifacts.Where(targetXml.Contains),
                Is.Empty);
            Assert.That(
                targetXml,
                Does.Not.Contain("SharpProofNativeZ3Path"));
            Assert.That(
                verifyCore.Descendants("WriteLinesToFile"),
                Is.Empty);
            Assert.That(
                verifyCore.Descendants("Copy"),
                Is.Empty);
        }
    }

    [Test]
    public async Task LauncherDistinguishesValidFailedAndMalformedResponses()
    {
        var manifest = new WorkerClaimManifest();
        WorkerProtocolJson.SealManifest(manifest);
        var response = new WorkerVerifyResponse
        {
            InputHash = new('0', 64),
            Manifest = manifest,
            RunStatus = WorkerRunStatus.Failed,
            FailureReason = WorkerRunFailureReason.InfrastructureFailure,
            Summary = new WorkerVerificationSummary
            {
                CacheStatus = WorkerCacheStatus.Disabled,
                Versions = new WorkerVersionSummary
                {
                    WorkerVersion = "test",
                    ApiSpecVersion = "test"
                }
            },
            Errors = [
                new WorkerProtocolError {
                    Code = "worker.infrastructure",
                    Message = "Deliberate failure."
                }
            ]
        };
        using var temporary = new TempDirectory("SharpProof.Package.Test-");
        var path = Path.Combine(temporary.FullName, "response.json");
        var originalOutput = Console.Out;
        var originalError = Console.Error;
        using var output = new StringWriter(CultureInfo.InvariantCulture);
        using var error = new StringWriter(CultureInfo.InvariantCulture);
        try
        {
            Console.SetOut(output);
            Console.SetError(error);
            await File.WriteAllTextAsync(
                path,
                WorkerProtocolJson.SerializeResponse(response), TestContext.CurrentContext.CancellationToken);

            var (exitCode, validResponse, validatedResponse) = await Program.ValidateAndReportAsync(
                path,
                new WorkerVerifyRequest(),
                null,
                null,
                null);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(exitCode, Is.EqualTo(3));
                Assert.That(validResponse, Is.True);
                Assert.That(validatedResponse, Is.Not.Null);
                Assert.That(
                    error.ToString(),
                    Does.Contain("worker.infrastructure"));
                Assert.That(
                    error.ToString(),
                    Does.Contain("worker run Failed"));
            }

            error.GetStringBuilder().Clear();
            await File.WriteAllTextAsync(path, "{}", TestContext.CurrentContext.CancellationToken);
            (exitCode, validResponse, validatedResponse) = await Program.ValidateAndReportAsync(
                path,
                new WorkerVerifyRequest(),
                null,
                null,
                null);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(exitCode, Is.EqualTo(3));
                Assert.That(validResponse, Is.False);
                Assert.That(validatedResponse, Is.Null);
                Assert.That(
                    error.ToString(),
                    Does.Contain("unavailable or malformed"));
            }
        }
        finally
        {
            Console.SetOut(originalOutput);
            Console.SetError(originalError);
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }

    [Test]
    public async Task SpacesAndEscapedIdentifiersSurviveTheTargetBoundary()
    {
        RequireContainerWorker();
        using var project = await ConsumerProject.CreateAsync(
            """
            using SharpProof.Attributes;
            public static class Subject {
                public static long @class(long @value) {
                    Contract.Ensures(Contract.Result<long>() == @value);
                    return @value;
                }
            }
            """,
            useSpaces: true);
        var build = await BuildOkAsync(project.BuildAsync(verify: true, []));
        var request = WorkerProtocolJson.DeserializeRequest(
            await File.ReadAllTextAsync(project.RequestPath))!;
        var artifact = await CompilerManifestArtifact.ReadAsync(
            request.CompilerManifest.Path);
        Assert.That(
            artifact.ClaimPaths,
            Has.Some.Contains("consumer project"));
        var response = WorkerProtocolJson.DeserializeResponse(
            await File.ReadAllTextAsync(project.ResultPath))!;
        await AssertPublicationBindingAsync(request, response);
        Assert.That(
            response.ClaimResults.Single().Outcome,
            Is.EqualTo(WorkerClaimOutcome.Proven));
    }
}
