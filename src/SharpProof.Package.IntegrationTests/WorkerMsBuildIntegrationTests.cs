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

[TestFixture]
[Parallelizable(ParallelScope.Children)]
public sealed partial class WorkerMsBuildIntegrationTests
{
    [OneTimeSetUp]
    public Task WarmUpSharedCompilerPayloadAsync()
    {
        return ConsumerProject.WarmUpAsync();
    }

    [OneTimeTearDown]
    public void DisposeSharedCompilerPayload()
    {
        if (s_sharedVerifiedIdentityProject.IsValueCreated && s_sharedVerifiedIdentityProject.Value.IsCompletedSuccessfully)
        {
            s_sharedVerifiedIdentityProject.Value.Result.Project.Dispose();
        }
        if (s_sharedStrictNet8Batch.IsValueCreated && s_sharedStrictNet8Batch.Value.IsCompletedSuccessfully)
        {
            s_sharedStrictNet8Batch.Value.Result.Project.Dispose();
        }
        if (s_sharedAdvisoryDiagnosticBatch.IsValueCreated && s_sharedAdvisoryDiagnosticBatch.Value.IsCompletedSuccessfully)
        {
            s_sharedAdvisoryDiagnosticBatch.Value.Result.Project.Dispose();
        }
        ConsumerProject.DisposeSharedCompilerPayload();
    }

    private sealed record SharedVerifiedProject(
        ConsumerProject Project,
        BuildResult Build,
        string SarifPath,
        ImmutableArray<byte> RequestBytes,
        ImmutableArray<byte> ResultBytes,
        ImmutableArray<byte> ManifestBytes
    );

    private sealed record SharedBatchBuild(
        ConsumerProject Project,
        BuildResult Build,
        WorkerVerifyRequest Request,
        WorkerVerifyResponse Response
    );

    private static readonly Lazy<Task<SharedVerifiedProject>> s_sharedVerifiedIdentityProject = new(CreateSharedVerifiedIdentityProjectAsync);
    private static readonly Lazy<Task<SharedBatchBuild>> s_sharedStrictNet8Batch = new(CreateSharedStrictNet8BatchAsync);
    private static readonly Lazy<Task<SharedBatchBuild>> s_sharedAdvisoryDiagnosticBatch = new(CreateSharedAdvisoryDiagnosticBatchAsync);

    private static Task<SharedVerifiedProject> GetSharedVerifiedIdentityProjectAsync()
    {
        return s_sharedVerifiedIdentityProject.Value;
    }

    private static Task<SharedBatchBuild> GetSharedStrictNet8BatchAsync()
    {
        return s_sharedStrictNet8Batch.Value;
    }

    private static Task<SharedBatchBuild> GetSharedAdvisoryDiagnosticBatchAsync()
    {
        return s_sharedAdvisoryDiagnosticBatch.Value;
    }

    private static async Task<SharedVerifiedProject> CreateSharedVerifiedIdentityProjectAsync()
    {
        await RequireContainerWorkerAsync();
        var project = await ConsumerProject.CreateAsync(IdentitySource);
        try
        {
            var sarifPath = project.VerifyOutputPath("net8.0", "result.sarif");
            var build = await BuildOkAsync(project.BuildAsync(verify: true, [("SharpProofVerifySarifFile", sarifPath)]));
            var ct = TestContext.CurrentContext.CancellationToken;
            var requestBytes = (await File.ReadAllBytesAsync(project.RequestPath, ct)).ToImmutableArray();
            var resultBytes = (await File.ReadAllBytesAsync(project.ResultPath, ct)).ToImmutableArray();
            var manifestBytes = (await File.ReadAllBytesAsync(project.CompilerManifestPath, ct)).ToImmutableArray();
            return new SharedVerifiedProject(project, build, sarifPath, requestBytes, resultBytes, manifestBytes);
        }
        catch
        {
            project.Dispose();
            throw;
        }
    }

    private static async Task CopyRestoredAssetsAsync(SharedVerifiedProject shared, ConsumerProject destination)
    {
        ArgumentNullException.ThrowIfNull(shared);
        ArgumentNullException.ThrowIfNull(destination);
        var sourceObj = Path.Combine(shared.Project.Root, "obj");
        var destinationObj = Path.Combine(destination.Root, "obj");
        Directory.CreateDirectory(destinationObj);
        var ct = TestContext.CurrentContext.CancellationToken;
        foreach (
            var fileName in ImmutableArray.Create(
                "project.assets.json",
                "Consumer.csproj.nuget.dgspec.json",
                "Consumer.csproj.nuget.g.props",
                "Consumer.csproj.nuget.g.targets"
            )
        )
        {
            var sourcePath = Path.Combine(sourceObj, fileName);
            if (!File.Exists(sourcePath))
            {
                continue;
            }
            var content = await File.ReadAllTextAsync(sourcePath, ct);
            content = content.Replace(shared.Project.Root, destination.Root, StringComparison.Ordinal);
            await File.WriteAllTextAsync(Path.Combine(destinationObj, fileName), content, ct);
        }
    }

    private static async Task CopyVerifiedTripleAsync(SharedVerifiedProject shared, ConsumerProject destination)
    {
        ArgumentNullException.ThrowIfNull(shared);
        ArgumentNullException.ThrowIfNull(destination);
        await CopyRestoredAssetsAsync(shared, destination);
        var directory = Path.GetDirectoryName(destination.ResultPath)!;
        Directory.CreateDirectory(directory);
        var ct = TestContext.CurrentContext.CancellationToken;
        await File.WriteAllBytesAsync(destination.RequestPath, shared.RequestBytes.AsMemory(), ct);
        await File.WriteAllBytesAsync(destination.ResultPath, shared.ResultBytes.AsMemory(), ct);
        await File.WriteAllBytesAsync(destination.CompilerManifestPath, shared.ManifestBytes.AsMemory(), ct);
    }

    private static async Task<SharedBatchBuild> CreateSharedStrictNet8BatchAsync()
    {
        await RequireContainerWorkerAsync();
        const string source = """
            using SharpProof.Attributes;
            public static class MethodSuppressedSubject {
                [SharpProofSuppress("reviewed scope")]
                [DoesNotThrow]
                public static void Throwing() =>
                    throw new System.InvalidOperationException();

                [SharpProofSuppress("reviewed scope")]
                public static long Wrong(long value) {
                    Contract.Ensures(
                        Contract.Result<long>() > value);
                    return value;
                }
            }
            [SharpProofSuppress("reviewed scope")]
            public static class TypeSuppressedSubject {
                [DoesNotThrow]
                public static void Throwing() =>
                    throw new System.InvalidOperationException();

                public static long Wrong(long value) {
                    Contract.Ensures(
                        Contract.Result<long>() > value);
                    return value;
                }
            }
            public static class MinimalCheckedCalculator {
                public static long Increment(long value) {
                    Contract.Requires(value >= 0 && value < long.MaxValue);
                    Contract.Ensures(Contract.Result<long>() == Contract.Old(value) + 1);
                    return checked(value + 1);
                }
            }
            public static class UncheckedOverflowCalculator {
                public static int Increment(int value) {
                    Contract.Requires(value >= 0);
                    Contract.Ensures(Contract.Result<int>() > value);
                    return value + 1;
                }
            }
            """;
        var project = await ConsumerProject.CreateConfiguredAsync(
            source,
            [
                ("SharpProofProfile", "strict"),
                ("SharpProofFeatures", "all"),
                ("SharpProofVerifyPolicy", "require-proven"),
                ("SharpProofAssumptionPolicy", "error"),
            ]
        );
        try
        {
            var build = await project.BuildAsync(verify: true, []);
            var ct = TestContext.CurrentContext.CancellationToken;
            var request = WorkerProtocolJson.DeserializeRequest(await File.ReadAllTextAsync(project.RequestPath, ct))!;
            var response = WorkerProtocolJson.DeserializeResponse(await File.ReadAllTextAsync(project.ResultPath, ct))!;
            return new SharedBatchBuild(project, build, request, response);
        }
        catch
        {
            project.Dispose();
            throw;
        }
    }

    private static async Task<SharedBatchBuild> CreateSharedAdvisoryDiagnosticBatchAsync()
    {
        await RequireContainerWorkerAsync();
        const string source = """
            using SharpProof.Attributes;
            public static class NormalizeSubject {
                public static long Normalize(long value) {
                    Contract.Ensures(Contract.Result<long>() / value == 0L);
                    return 0L;
                }
            }
            public static class NonNegativeSubject {
                public static long NonNegative(long value) {
                    Contract.Assume(value >= 0);
                    Contract.Ensures(Contract.Result<long>() >= 0);
                    return value;
                }
            }
            """;
        var project = await ConsumerProject.CreateAsync(source);
        try
        {
            var build = await BuildOkAsync(project.BuildAsync(verify: true, [("SharpProofVerifyPolicy", "advisory"), ("SharpProofAssumptionPolicy", "allow")]));
            var ct = TestContext.CurrentContext.CancellationToken;
            var request = WorkerProtocolJson.DeserializeRequest(await File.ReadAllTextAsync(project.RequestPath, ct))!;
            var response = WorkerProtocolJson.DeserializeResponse(await File.ReadAllTextAsync(project.ResultPath, ct))!;
            return new SharedBatchBuild(project, build, request, response);
        }
        catch
        {
            project.Dispose();
            throw;
        }
    }

    private static readonly ImmutableArray<string> s_publicPolicyProperties =
    [
        "SharpProofProfile",
        "SharpProofFeatures",
        "SharpProofVerifyPolicy",
        "SharpProofAssumptionPolicy",
        "SharpProofSpecificationPacks",
    ];
    private static readonly ImmutableArray<string> s_analyzerConfigurationProperties =
    [
        "_SharpProofProfileWasDefaulted",
        "_SharpProofFeaturesWasDefaulted",
    ];
    private static readonly ImmutableArray<string> s_compilerManifestProperties =
    [
        "_SharpProofCompilerManifestPath",
        "_SharpProofCompilationTargetFramework",
        "_SharpProofProjectDirectory",
    ];
    private static readonly ImmutableArray<string> s_reconstructionArguments =
    [
        "--project-directory",
        "--assembly-name",
        "--sources",
        "--references",
        "--constants",
        "--target-framework",
        "--language-version",
        "--nullable",
        "--checked-overflow",
        "--optimize",
        "--allow-unsafe",
        "--deterministic",
        "--output-type",
        "--platform-target",
        "--prefer-32-bit",
        "--features",
    ];
    private static readonly ImmutableArray<string> s_reconstructionListArtifacts =
    [
        "_SharpProofWriteOptionsInput",
        "_SharpProofSourceList",
        "_SharpProofReferenceList",
        "_SharpProofConstantList",
        "WriteLinesToFile",
        "sources.list",
        "references.list",
        "constants.list",
        "options.input",
    ];
    private static readonly ImmutableArray<string> s_manualConsumerElementOrder =
    [
        "Import",
        "Import",
        "PropertyGroup",
        "ItemGroup",
        "Import",
        "Import",
        "Target",
        "Target",
    ];
    private static readonly ImmutableArray<string> s_manualConsumerImportOrder =
    [
        "SharpProof.props",
        "SharpProof.Verifier.props",
        "SharpProof.targets",
        "SharpProof.Verifier.targets",
    ];
    private static readonly ImmutableArray<string> s_runtimeClosureProperties =
    [
        "_SharpProofTestToolsDirectory",
        "SharpProofWorkerPath",
        "SharpProofLauncherPath",
    ];
    private static readonly ImmutableArray<string> s_removedPackagePathProperties =
    [
        "SharpProofAnalyzerDirectory",
        "SharpProofCollectorDirectory",
        "SharpProofCompilerCollectorPath",
        "SharpProofToolsDirectory",
    ];

    [Test]
    public async Task CanonicalContainerSatisfiesTheVerifierHostContract()
    {
        TestRepository.RequireCanonicalContainer();

        Assert.That(await ContainerContract.ValidateRequiredAsync(TestContext.CurrentContext.CancellationToken), Is.Not.Null);
    }

    [Test]
    public async Task ManualConsumerImportsFollowSplitPackageOrder()
    {
        using var project = await ConsumerProject.CreateAsync(IdentitySource);
        var document = XDocument.Parse(await File.ReadAllTextAsync(project.ProjectPath, TestContext.CurrentContext.CancellationToken));
        var elements = document.Root?.Elements().ToImmutableArray()
            ?? throw new InvalidDataException("The generated consumer project has no root.");

        Assert.That(elements.Select(static element => element.Name.LocalName), Is.EqualTo(s_manualConsumerElementOrder));
        Assert.That(
            elements
                .Where(static element => element.Name.LocalName == "Import")
                .Select(static import => Path.GetFileName(import.Attribute("Project")?.Value)),
            Is.EqualTo(s_manualConsumerImportOrder)
        );
    }

    [Test]
    public async Task VerificationIsOffByDefaultAndDuringDesignTimeBuilds()
    {
        using var project = await ConsumerProject.CreateAsync(IdentitySource);
        var projectDirectory = Path.GetDirectoryName(project.ProjectPath)!;
        var normal = await BuildOkAsync(
            project.BuildAsync(
                verify: null,
                [
                    ("SharpProofWorkerPath", Path.Combine(projectDirectory, "missing-worker.dll")),
                    ("SharpProofLauncherPath", Path.Combine(projectDirectory, "missing-launcher.dll")),
                ]
            )
        );

        Assert.That(File.Exists(project.RequestPath), Is.False);
        Assert.That(File.Exists(project.ResultPath), Is.False);

        var designTime = await BuildOkAsync(project.BuildAsync(verify: true, [("DesignTimeBuild", "true")]));

        Assert.That(File.Exists(project.RequestPath), Is.False);
        Assert.That(File.Exists(project.ResultPath), Is.False);
    }

    [Test]
    public async Task GlobalStrictProfileMustMatchMsBuildVerifierProfile()
    {
        using var project = await ConsumerProject.CreateAsync(IdentitySource);
        await File.WriteAllTextAsync(
            Path.Combine(project.Root, ".globalconfig"),
            """
            is_global = true
            sharpproof_profile = strict
            """,
            new System.Text.UTF8Encoding(false)
, TestContext.CurrentContext.CancellationToken        );

        var build = await project.BuildAsync(verify: null, [("SharpProofRunAnalyzersForPackageTests", "true")]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(build.ExitCode, Is.Not.Zero, build.Output);
            Assert.That(build.Output, Does.Contain("error SP0025"), build.Output);
            Assert.That(build.Output, Does.Contain("configuration aliases disagree").And.Contain("strict / advisory"), build.Output);
            Assert.That(File.Exists(project.RequestPath), Is.False);
            Assert.That(File.Exists(project.ResultPath), Is.False);
        }
    }

    [TestCase(false, "advisory")]
    [TestCase(true, "off")]
    public async Task DisabledVerificationInvalidatesPriorPublishedResult(bool verify, string profile)
    {
        ArgumentNullException.ThrowIfNull(profile);

        await RequireContainerWorkerAsync();
        using var project = await ConsumerProject.CreateAsync(IdentitySource);
        var verified = await BuildOkAsync(project.BuildAsync(verify: true, []));

        Assert.That(File.Exists(project.ResultPath), Is.True);

        var disabled = await BuildOkAsync(project.BuildAsync(verify, [("SharpProofProfile", profile)]));

        Assert.That(File.Exists(project.ResultPath), Is.False);
    }

    [TestCaseSource(nameof(s_runtimeClosureProperties))]
    public async Task RuntimeClosureOverridesAreRejected(string property)
    {
        ArgumentNullException.ThrowIfNull(property);

        await RequireContainerWorkerAsync();
        using var project = await ConsumerProject.CreateAsync(IdentitySource);
        var foreign = Path.Combine(Path.GetDirectoryName(project.ProjectPath)!, "foreign-runtime");
        Directory.CreateDirectory(foreign);
        var value = property == "_SharpProofTestToolsDirectory" ? foreign : project.CompilerManifestPath;

        var build = await project.BuildAsync(verify: true, [(property, value)]);

        Assert.That(build.ExitCode, Is.Not.Zero, build.Output);
        Assert.That(build.Output, Does.Contain("exact package-owned runtime closure"));
        Assert.That(File.Exists(project.ResultPath), Is.False);
    }

    [TestCaseSource(nameof(s_runtimeClosureProperties))]
    public async Task ProjectBodyRuntimeClosureOverridesAreRejectedBeforePublication(string property)
    {
        ArgumentNullException.ThrowIfNull(property);

        await RequireContainerWorkerAsync();
        var foreign = Path.Combine(Path.GetTempPath(), "SharpProof.ForeignRuntime", Guid.NewGuid().ToString("N"));
        var value = property == "_SharpProofTestToolsDirectory" ? foreign : Path.Combine(foreign, "foreign.dll");
        using var project = await ConsumerProject.CreateConfiguredAsync(IdentitySource, [(property, value)]);

        var build = await project.BuildAsync(verify: true, []);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(build.ExitCode, Is.Not.Zero, build.Output);
            Assert.That(build.Output, Does.Contain("exact package-owned runtime closure"));
            Assert.That(File.Exists(project.ResultPath), Is.False);
        }
    }

    [TestCaseSource(nameof(s_removedPackagePathProperties))]
    public async Task RemovedPackagePathOverridesAreRejected(string property)
    {
        ArgumentNullException.ThrowIfNull(property);

        using var project = await ConsumerProject.CreateConfiguredAsync(IdentitySource, [(property, "legacy-path-override")]);

        var build = await project.BuildAsync(verify: null, []);

        Assert.That(build.ExitCode, Is.Not.Zero, build.Output);
        Assert.That(build.Output, Does.Contain(property + " is not supported"));
    }

    [Test]
    public async Task ProjectBodyAnalyzerAndCollectorOverridesNormalizeLate()
    {
        var analyzerDirectory = Path.Combine("relative", "analyzers");
        var collectorDirectory = Path.Combine(Path.GetTempPath(), "absolute-collector");
        using var project = await ConsumerProject.CreateConfiguredAsync(
            IdentitySource,
            [
                ("_SharpProofTestAnalyzerDirectory", analyzerDirectory),
                ("_SharpProofTestCollectorDirectory", collectorDirectory),
                ("_SharpProofTestCompilerCollectorPath", " "),
            ]
        );

        var properties = await project.EvaluatePropertiesAsync([
            "_SharpProofAnalyzerDirectory",
            "_SharpProofAnalyzerPath",
            "_SharpProofCollectorDirectory",
            "_SharpProofCompilerCollectorPath",
        ]);

        var expectedAnalyzerDirectory = Path.GetFullPath(Path.Combine(project.Root, analyzerDirectory));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(properties["_SharpProofAnalyzerDirectory"], Is.EqualTo(expectedAnalyzerDirectory));
            Assert.That(
                properties["_SharpProofAnalyzerPath"],
                Is.EqualTo(Path.Combine(expectedAnalyzerDirectory, "SharpProof.Analyzer.dll"))
            );
            Assert.That(properties["_SharpProofCollectorDirectory"], Is.EqualTo(Path.GetFullPath(collectorDirectory)));
            Assert.That(
                properties["_SharpProofCompilerCollectorPath"],
                Is.EqualTo(Path.Combine(Path.GetFullPath(collectorDirectory), "SharpProof.CompilerCollector.dll"))
            );
        }
    }

    [Test]
    public async Task NonBuildingEvaluationPreservesPublishedVerificationFiles()
    {
        using var project = await ConsumerProject.CreateAsync(IdentitySource);
        var sarifPath = project.VerifyOutputPath("net8.0", "result.sarif");
        Directory.CreateDirectory(Path.GetDirectoryName(project.ResultPath)!);
        var request = ImmutableArray.Create<byte>(1, 2, 3);
        var result = ImmutableArray.Create<byte>(4, 5, 6);
        var manifest = ImmutableArray.Create<byte>(7, 8, 9);
        var sarif = ImmutableArray.Create<byte>(10, 11, 12);
        await File.WriteAllBytesAsync(project.RequestPath, request.AsMemory(), TestContext.CurrentContext.CancellationToken);
        await File.WriteAllBytesAsync(project.ResultPath, result.AsMemory(), TestContext.CurrentContext.CancellationToken);
        await File.WriteAllBytesAsync(project.CompilerManifestPath, manifest.AsMemory(), TestContext.CurrentContext.CancellationToken);
        await File.WriteAllBytesAsync(sarifPath, sarif.AsMemory(), TestContext.CurrentContext.CancellationToken);

        var evaluation = await project.RunNonBuildingInitializationAsync(sarifPath);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(evaluation.ExitCode, Is.Zero, evaluation.Output);
            Assert.That(await File.ReadAllBytesAsync(project.RequestPath, TestContext.CurrentContext.CancellationToken), Is.EqualTo(request));
            Assert.That(await File.ReadAllBytesAsync(project.ResultPath, TestContext.CurrentContext.CancellationToken), Is.EqualTo(result));
            Assert.That(await File.ReadAllBytesAsync(project.CompilerManifestPath, TestContext.CurrentContext.CancellationToken), Is.EqualTo(manifest));
            Assert.That(await File.ReadAllBytesAsync(sarifPath, TestContext.CurrentContext.CancellationToken), Is.EqualTo(sarif));
        }
    }

    [Test]
    public async Task OptInBuildUsesFinalCompilerArtifact()
    {
        var shared = await GetSharedVerifiedIdentityProjectAsync();
        var project = shared.Project;
        var sarifPath = shared.SarifPath;
        var build = shared.Build;

        Assert.That(build.Output, Does.Contain("SharpProof Proven"));
        Assert.That(File.Exists(project.RequestPath), Is.True);
        Assert.That(File.Exists(project.ResultPath), Is.True);
        Assert.That(File.Exists(sarifPath), Is.True);
        using (var sarif = JsonDocument.Parse(await File.ReadAllTextAsync(sarifPath, TestContext.CurrentContext.CancellationToken)))
        {
            var run = sarif.RootElement.GetProperty("runs")[0];
            var result = run.GetProperty("results")[0];
            using (Assert.EnterMultipleScope())
            {
                JsonAssert.Equal(sarif.RootElement, "version", "2.1.0");
                JsonAssert.Equal(run, "invocations[0].executionSuccessful", true);
                JsonAssert.Equal(result, "ruleId", "SharpProof.Proven");
                JsonAssert.Equal(result, "kind", "pass");
            }
        }

        var request = WorkerProtocolJson.DeserializeRequest(System.Text.Encoding.UTF8.GetString(shared.RequestBytes.AsSpan()))!;
        var artifact = await CompilerManifestArtifact.ReadAsync(request.CompilerManifest.Path);

        Assert.That(artifact.ClaimPaths, Is.Not.Empty);
        Assert.That(artifact.ClaimPaths, Has.Some.EndsWith("Subject.cs"));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(request.Budgets.QueryRlimit, Is.EqualTo(WorkerBudgets.DefaultQueryRlimit));
            Assert.That(request.Budgets.MethodRlimit, Is.EqualTo(WorkerBudgets.DefaultMethodRlimit));
            Assert.That(request.Budgets.MethodWallTimeMilliseconds, Is.EqualTo(WorkerBudgets.DefaultMethodWallTimeMilliseconds));
            Assert.That(request.Budgets.ProjectWallTimeMilliseconds, Is.EqualTo(WorkerBudgets.DefaultProjectWallTimeMilliseconds));
            Assert.That(request.Budgets.MaximumExpressionDepth, Is.EqualTo(WorkerBudgets.DefaultMaximumExpressionDepth));
            Assert.That(request.Cache.Enabled, Is.True);
            Assert.That(request.Cache.MaximumBytes, Is.EqualTo(WorkerCacheOptions.DefaultMaximumBytes));
            Assert.That(request.VerifyPolicy, Is.EqualTo(WorkerVerifyPolicy.Advisory));
            Assert.That(artifact.Features, Is.EqualTo(WorkerFeatureSet.All));
            Assert.That(request.AssumptionPolicy, Is.EqualTo(WorkerAssumptionPolicy.Allow));
            Assert.That(request.CompilerManifest.Path, Does.EndWith("compiler-manifest.json"));
            Assert.That(request.CompilerManifest.Sha256, Does.Match("^[0-9a-f]{64}$"));
        }

        var response = WorkerProtocolJson.DeserializeResponse(System.Text.Encoding.UTF8.GetString(shared.ResultBytes.AsSpan()))!;
        await AssertPublicationBindingAsync(request, response);
        var manifestBytes = shared.ManifestBytes;
        using var manifestDocument = JsonDocument.Parse(manifestBytes.AsMemory());

        Assert.That(response.Errors, Is.Empty);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(WorkerProtocolJson.ComputeSha256(manifestBytes), Is.EqualTo(request.CompilerManifest.Sha256));
            JsonAssert.Equal(manifestDocument.RootElement, "manifest.hash", response.Manifest.Hash);
            Assert.That(response.ClaimResults.Single().Outcome, Is.EqualTo(WorkerClaimOutcome.Proven));
            Assert.That(request.CompilerManifest.Path, Is.EqualTo(Path.GetFullPath(project.CompilerManifestPath)));
        }
    }

    [Test]
    [NonParallelizable]
    public async Task InheritedStartupHookCannotRunInsideWorker()
    {
        await RequireContainerWorkerAsync();
        using var project = await ConsumerProject.CreateAsync(IdentitySource);
        using var temporary = new TempDirectory("sharp-worker-hook-");
        var hookDirectory = Path.Combine(temporary.FullName, "src/SharpProof.Worker");
        Directory.CreateDirectory(hookDirectory);
        var markerPath = Path.Combine(hookDirectory, "startup-hook-loaded");
        var originalStartupHooks = Environment.GetEnvironmentVariable("DOTNET_STARTUP_HOOKS");
        var originalTemporaryDirectory = Environment.GetEnvironmentVariable("TMPDIR");
        BuildResult build;
        try
        {
            Environment.SetEnvironmentVariable("DOTNET_STARTUP_HOOKS", typeof(global::StartupHook).Assembly.Location);
            Environment.SetEnvironmentVariable("TMPDIR", hookDirectory);
            build = await BuildOkAsync(project.BuildAsync(verify: true, []));
        }
        finally
        {
            Environment.SetEnvironmentVariable("DOTNET_STARTUP_HOOKS", originalStartupHooks);
            Environment.SetEnvironmentVariable("TMPDIR", originalTemporaryDirectory);
        }

        var response = WorkerProtocolJson.DeserializeResponse(await File.ReadAllTextAsync(project.ResultPath, TestContext.CurrentContext.CancellationToken))!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(build.Output, Does.Contain("SharpProof Proven"));
            Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));
            Assert.That(File.Exists(markerPath), Is.False, "The worker must not load startup hooks inherited from the build environment.");
        }
    }

    [Test]
    public async Task RelationalSpecificationPackIsExplicitAndPackaged()
    {
        await RequireContainerWorkerAsync();
        using var project = await ConsumerProject.CreateAsync(
            """
            using System;
            using SharpProof.Attributes;
            public static class Subject {
                public static int Maximum(int left, int right) {
                    Contract.Ensures(
                        Contract.Result<int>() ==
                        (left >= right ? left : right));
                    return Math.Max(left, right);
                }
            }
            """
        );

        var disabledBuild = await BuildOkAsync(project.BuildAsync(verify: true, []));
        var disabled = WorkerProtocolJson.DeserializeResponse(await File.ReadAllTextAsync(project.ResultPath, TestContext.CurrentContext.CancellationToken))!;

        var enabledBuild = await BuildOkAsync(project.BuildAsync(verify: true, [("SharpProofSpecificationPacks", "dotnet.scalar")]));
        var enabled = WorkerProtocolJson.DeserializeResponse(await File.ReadAllTextAsync(project.ResultPath, TestContext.CurrentContext.CancellationToken))!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(disabled.ClaimResults.Single().Outcome, Is.EqualTo(WorkerClaimOutcome.Unknown));
            Assert.That(disabled.ClaimResults.Single().Reason, Is.EqualTo(WorkerClaimReason.CounterexampleNotReplayable));
            Assert.That(enabled.ClaimResults.Single().Outcome, Is.EqualTo(WorkerClaimOutcome.Proven));
            Assert.That(
                enabled
                    .ClaimResults.Single()
                    .ProofCore.Any(static item => item.StartsWith("spec-pack:dotnet.scalar@1:", StringComparison.Ordinal)),
                Is.False
            );
        }
    }

    private const string ExportingLibrarySource = """
        using SharpProof.Attributes;
        public static class Remote {
            public static int Take(int n) {
                Contract.Requires(n > 0);
                return n;
            }
        }
        public sealed class Counter {
            private int _limit = 10;
            public int Below(int n) {
                Contract.Requires(n < _limit);
                return n;
            }
        }
        public class Shape {
            public virtual int Area(int side) {
                Contract.Requires(side > 0);
                return side * side;
            }
        }
        """;

    private const string ExportingConsumerSource = """
        public static class Consumer {
            public static int Bad() { return Remote.Take(0); }
            public static int Good() { return Remote.Take(5); }
            public static int Dispatched(Shape shape) { return shape.Area(0); }
            public static int State(Counter counter) { return counter.Below(3); }
        }
        """;

    private const string IdentitySource = """
        using SharpProof.Attributes;
        public static class Subject {
            public static long Identity(long value) {
                Contract.Ensures(Contract.Result<long>() == value);
                return value;
            }
        }
        """;

    private const string ExecutableIdentitySource =
        IdentitySource
        + """

            public static class Program {
                public static void Main() {
                    _ = Subject.Identity(0);
                }
            }
            """;

    private static async Task<CompilerManifestArtifact> AssertPublicationBindingAsync(
        WorkerVerifyRequest request,
        WorkerVerifyResponse response,
        string? workerPath = null
    )
    {
        var artifact = await CompilerManifestArtifact.ReadAsync(request.CompilerManifest.Path);
        var digest = WorkerProtocolJson.ComputeSha256(artifact.Bytes);
        workerPath ??= WorkerOutputPath();
        var identity = await WorkerCacheIdentity.GetCurrentAsync(TestContext.CurrentContext.CancellationToken);
        var z3Sha256 = await ContainerContract.GetZ3LibrarySha256RequiredAsync(TestContext.CurrentContext.CancellationToken);
        var workerBinarySha256 = await WorkerBinaryIdentity.ComputeSha256Async(workerPath, TestContext.CurrentContext.CancellationToken, z3Sha256);
        var expectedInputHash = CompilerArtifactInputHash.Compute(
            request,
            ArtifactDigest.Compute(artifact.Bytes),
            WorkerCacheIdentity.CurrentToolIdentity,
            identity.ToolVersion,
            workerBinarySha256,
            identity.ApiSpecIdentity,
            identity.ApiSpecVersion,
            identity.ApiSpecContentSha256
        );
        using (Assert.EnterMultipleScope())
        {
            Assert.That(digest, Is.EqualTo(request.CompilerManifest.Sha256));
            Assert.That(response.RequestHash, Is.EqualTo(WorkerProtocolJson.ComputeRequestHash(request)));
            Assert.That(response.InputHash, Is.EqualTo(expectedInputHash));
            Assert.That(response.Summary.Versions.WorkerBinarySha256, Is.EqualTo(workerBinarySha256));
            Assert.That(artifact.ManifestHash, Is.EqualTo(response.Manifest.Hash));
            Assert.That(
                WorkerProtocolJson
                    .ValidateForRequest(
                        response,
                        response.RequestHash,
                        expectedInputHash,
                        response.Manifest,
                        request,
                        response.Summary.Versions
                    )
                    .IsValid,
                Is.True
            );
        }
        return artifact;
    }
}
