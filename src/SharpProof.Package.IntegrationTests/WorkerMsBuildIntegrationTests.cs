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
[NonParallelizable]
public sealed partial class WorkerMsBuildIntegrationTests
{
    [OneTimeTearDown]
    public void DisposeSharedCompilerPayload()
    {
        ConsumerProject.DisposeSharedCompilerPayload();
    }

    private static readonly string s_sharedCompilationServerId =
        SharedCompilerServer.Register(
            "sharpproof-worker-integration-" +
            typeof(WorkerMsBuildIntegrationTests).Assembly.ManifestModule
                .ModuleVersionId.ToString("N") + "-" +
            Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
    private static readonly ImmutableArray<string> s_publicPolicyProperties = [
        "SharpProofProfile",
        "SharpProofFeatures",
        "SharpProofVerifyPolicy",
        "SharpProofAssumptionPolicy",
        "SharpProofSpecificationPacks"
    ];
    private static readonly ImmutableArray<string> s_analyzerConfigurationProperties = [
        "_SharpProofProfileWasDefaulted",
        "_SharpProofFeaturesWasDefaulted"
    ];
    private static readonly ImmutableArray<string> s_compilerManifestProperties = [
        "_SharpProofCompilerManifestPath",
        "_SharpProofCompilationTargetFramework",
        "_SharpProofProjectDirectory"
    ];
    private static readonly ImmutableArray<string> s_reconstructionArguments = [
        "--project-directory", "--assembly-name", "--sources", "--references",
        "--constants", "--target-framework", "--language-version", "--nullable",
        "--checked-overflow", "--optimize", "--allow-unsafe", "--deterministic",
        "--output-type", "--platform-target", "--prefer-32-bit", "--features"
    ];
    private static readonly ImmutableArray<string> s_reconstructionListArtifacts = [
        "_SharpProofWriteOptionsInput", "_SharpProofSourceList",
        "_SharpProofReferenceList", "_SharpProofConstantList",
        "WriteLinesToFile", "sources.list", "references.list",
        "constants.list", "options.input"
    ];
    private static readonly ImmutableArray<string> s_manualConsumerElementOrder = [
        "Import",
        "Import",
        "PropertyGroup",
        "ItemGroup",
        "Import",
        "Import",
        "Target",
        "Target"
    ];
    private static readonly ImmutableArray<string> s_manualConsumerImportOrder = [
        "SharpProof.props",
        "SharpProof.Verifier.props",
        "SharpProof.targets",
        "SharpProof.Verifier.targets"
    ];
    private static readonly ImmutableArray<string> s_runtimeClosureProperties = [
        "_SharpProofTestToolsDirectory",
        "SharpProofWorkerPath",
        "SharpProofLauncherPath"
    ];
    private static readonly ImmutableArray<string> s_removedPackagePathProperties = [
        "SharpProofAnalyzerDirectory",
        "SharpProofCollectorDirectory",
        "SharpProofCompilerCollectorPath",
        "SharpProofToolsDirectory"
    ];

    [Test]
    public void CanonicalContainerSatisfiesTheVerifierHostContract()
    {
        TestRepository.RequireCanonicalContainer();
        Assert.That(ContainerContract.ValidateRequired(), Is.Not.Null);
    }

    [Test]
    public void ManualConsumerImportsFollowSplitPackageOrder()
    {
        using var project = ConsumerProject.Create(IdentitySource);
        var document = XDocument.Load(project.ProjectPath);
        var elements = document.Root?.Elements().ToImmutableArray() ??
            throw new InvalidDataException(
                "The generated consumer project has no root.");

        Assert.That(
            elements.Select(static element => element.Name.LocalName),
            Is.EqualTo(s_manualConsumerElementOrder));
        Assert.That(
            elements.Where(static element =>
                    element.Name.LocalName == "Import")
                .Select(static import => Path.GetFileName(
                    import.Attribute("Project")?.Value)),
            Is.EqualTo(s_manualConsumerImportOrder));
    }

    [Test]
    public async Task VerificationIsOffByDefaultAndDuringDesignTimeBuilds()
    {
        using var project = ConsumerProject.Create(IdentitySource);
        var projectDirectory = Path.GetDirectoryName(project.ProjectPath)!;
        var normal = await BuildOkAsync(project.BuildAsync(
            verify: null, [            (
                "SharpProofWorkerPath",
                Path.Combine(projectDirectory, "missing-worker.dll")),             (
                "SharpProofLauncherPath",
                Path.Combine(projectDirectory, "missing-launcher.dll"))]));
        Assert.That(File.Exists(project.RequestPath), Is.False);
        Assert.That(File.Exists(project.ResultPath), Is.False);

        var designTime = await BuildOkAsync(project.BuildAsync(
            verify: true, [("DesignTimeBuild", "true")]));
        Assert.That(File.Exists(project.RequestPath), Is.False);
        Assert.That(File.Exists(project.ResultPath), Is.False);
    }

    [Test]
    public async Task GlobalStrictProfileMustMatchMsBuildVerifierProfile()
    {
        using var project = ConsumerProject.Create(IdentitySource);
        await File.WriteAllTextAsync(
            Path.Combine(project.Root, ".globalconfig"),
            """
            is_global = true
            sharpproof_profile = strict
            """,
            new System.Text.UTF8Encoding(false));

        var build = await project.BuildAsync(
            verify: null, [("SharpProofRunAnalyzersForPackageTests", "true")]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(build.ExitCode, Is.Not.Zero, build.Output);
            Assert.That(build.Output, Does.Contain("error SP0025"), build.Output);
            Assert.That(
                build.Output,
                Does.Contain("configuration aliases disagree").And.Contain("strict / advisory"),
                build.Output);
            Assert.That(File.Exists(project.RequestPath), Is.False);
            Assert.That(File.Exists(project.ResultPath), Is.False);
        }
    }

    [TestCase(false, "advisory")]
    [TestCase(true, "off")]
    public async Task DisabledVerificationInvalidatesPriorPublishedResult(
        bool verify,
        string profile)
    {
        System.ArgumentNullException.ThrowIfNull(profile);
        RequireContainerWorker();
        using var project = ConsumerProject.Create(IdentitySource);
        var verified = await BuildOkAsync(project.BuildAsync(verify: true, []));
        Assert.That(File.Exists(project.ResultPath), Is.True);

        var disabled = await BuildOkAsync(project.BuildAsync(
            verify, [("SharpProofProfile", profile)]));
        Assert.That(File.Exists(project.ResultPath), Is.False);
    }

    [TestCaseSource(nameof(s_runtimeClosureProperties))]
    public async Task RuntimeClosureOverridesAreRejected(string property)
    {
        System.ArgumentNullException.ThrowIfNull(property);
        RequireContainerWorker();
        using var project = ConsumerProject.Create(IdentitySource);
        var foreign = Path.Combine(
            Path.GetDirectoryName(project.ProjectPath)!,
            "foreign-runtime");
        Directory.CreateDirectory(foreign);
        var value = property == "_SharpProofTestToolsDirectory"
            ? foreign
            : project.CompilerManifestPath;

        var build = await project.BuildAsync(
            verify: true, [(property, value)]);

        Assert.That(build.ExitCode, Is.Not.Zero, build.Output);
        Assert.That(build.Output, Does.Contain("exact package-owned runtime closure"));
        Assert.That(File.Exists(project.ResultPath), Is.False);
    }

    [TestCaseSource(nameof(s_runtimeClosureProperties))]
    public async Task ProjectBodyRuntimeClosureOverridesAreRejectedBeforePublication(
        string property)
    {
        System.ArgumentNullException.ThrowIfNull(property);
        RequireContainerWorker();
        var foreign = Path.Combine(
            Path.GetTempPath(),
            "SharpProof.ForeignRuntime",
            Guid.NewGuid().ToString("N"));
        var value = property == "_SharpProofTestToolsDirectory"
            ? foreign
            : Path.Combine(foreign, "foreign.dll");
        using var project = ConsumerProject.CreateConfigured(
            IdentitySource, [(property, value)]);

        var build = await project.BuildAsync(verify: true, []);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(build.ExitCode, Is.Not.Zero, build.Output);
            Assert.That(
                build.Output,
                Does.Contain("exact package-owned runtime closure"));
            Assert.That(File.Exists(project.ResultPath), Is.False);
        }
    }

    [TestCaseSource(nameof(s_removedPackagePathProperties))]
    public async Task RemovedPackagePathOverridesAreRejected(string property)
    {
        System.ArgumentNullException.ThrowIfNull(property);
        using var project = ConsumerProject.CreateConfigured(
            IdentitySource, [(property, "legacy-path-override")]);

        var build = await project.BuildAsync(verify: null, []);

        Assert.That(build.ExitCode, Is.Not.Zero, build.Output);
        Assert.That(
            build.Output,
            Does.Contain(property + " is not supported"));
    }

    [Test]
    public async Task ProjectBodyAnalyzerAndCollectorOverridesNormalizeLate()
    {
        var analyzerDirectory = Path.Combine("relative", "analyzers");
        var collectorDirectory = Path.Combine(
            Path.GetTempPath(),
            "absolute-collector");
        using var project = ConsumerProject.CreateConfigured(
            IdentitySource, [("_SharpProofTestAnalyzerDirectory", analyzerDirectory), ("_SharpProofTestCollectorDirectory", collectorDirectory), ("_SharpProofTestCompilerCollectorPath", " ")]);

        var properties = await project.EvaluatePropertiesAsync(
["_SharpProofAnalyzerDirectory", "_SharpProofAnalyzerPath", "_SharpProofCollectorDirectory", "_SharpProofCompilerCollectorPath"]);

        var expectedAnalyzerDirectory = Path.GetFullPath(
            Path.Combine(project.Root, analyzerDirectory));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                properties["_SharpProofAnalyzerDirectory"],
                Is.EqualTo(expectedAnalyzerDirectory));
            Assert.That(
                properties["_SharpProofAnalyzerPath"],
                Is.EqualTo(Path.Combine(
                    expectedAnalyzerDirectory,
                    "SharpProof.Analyzer.dll")));
            Assert.That(
                properties["_SharpProofCollectorDirectory"],
                Is.EqualTo(Path.GetFullPath(collectorDirectory)));
            Assert.That(
                properties["_SharpProofCompilerCollectorPath"],
                Is.EqualTo(Path.Combine(
                    Path.GetFullPath(collectorDirectory),
                    "SharpProof.CompilerCollector.dll")));
        }
    }

    [Test]
    public async Task NonBuildingEvaluationPreservesPublishedVerificationFiles()
    {
        using var project = ConsumerProject.Create(IdentitySource);
        var sarifPath = project.VerifyOutputPath("net8.0", "result.sarif");
        Directory.CreateDirectory(Path.GetDirectoryName(project.ResultPath)!);
        var request = ImmutableArray.Create<byte>(1, 2, 3);
        var result = ImmutableArray.Create<byte>(4, 5, 6);
        var manifest = ImmutableArray.Create<byte>(7, 8, 9);
        var sarif = ImmutableArray.Create<byte>(10, 11, 12);
        await File.WriteAllBytesAsync(project.RequestPath, request.AsMemory());
        await File.WriteAllBytesAsync(project.ResultPath, result.AsMemory());
        await File.WriteAllBytesAsync(project.CompilerManifestPath, manifest.AsMemory());
        await File.WriteAllBytesAsync(sarifPath, sarif.AsMemory());

        var evaluation = await project.RunNonBuildingInitializationAsync(sarifPath);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(evaluation.ExitCode, Is.Zero, evaluation.Output);
            Assert.That(await File.ReadAllBytesAsync(project.RequestPath), Is.EqualTo(request));
            Assert.That(await File.ReadAllBytesAsync(project.ResultPath), Is.EqualTo(result));
            Assert.That(await File.ReadAllBytesAsync(project.CompilerManifestPath), Is.EqualTo(manifest));
            Assert.That(await File.ReadAllBytesAsync(sarifPath), Is.EqualTo(sarif));
        }
    }

    [Test]
    public async Task GuardedPublicBoundaryBuildsWithTheFinalCompilerArtifact()
    {
        RequireContainerWorker();
        const string source = """
            using SharpProof.Attributes;
            public static class Subject
            {
                public static int Target(int value)
                {
                    Contract.Requires(value > 0);
                    Contract.Ensures(Contract.Result<int>() > 0);
                    return value;
                }
            }
            """;
        using var project = ConsumerProject.Create(source);
        var build = await BuildOkAsync(project.BuildAsync(verify: true,
            [("SharpProofRuntimeGuards", "public"), ("SharpProofProfile", "strict")]));
        Assert.That(build.Output, Does.Contain("SharpProof Proven"));
        Assert.That(File.Exists(project.ResultPath), Is.True);
        var guarded = Directory.GetFiles(project.VerifyOutputPath("net8.0", "guards"), "*.cs").Single();
        Assert.That(await File.ReadAllTextAsync(guarded, TestContext.CurrentContext.CancellationToken),
            Does.Contain("throw new global::System.ArgumentException"));
    }

    [Test]
    public async Task OptInBuildUsesFinalCompilerArtifact()
    {
        RequireContainerWorker();
        using var project = ConsumerProject.Create(IdentitySource);
        var sarifPath = project.VerifyOutputPath("net8.0", "result.sarif");
        var build = await BuildOkAsync(project.BuildAsync(
            verify: true, [("SharpProofVerifySarifFile", sarifPath)]));
        Assert.That(build.Output, Does.Contain("SharpProof Proven"));
        Assert.That(File.Exists(project.RequestPath), Is.True);
        Assert.That(File.Exists(project.ResultPath), Is.True);
        Assert.That(File.Exists(sarifPath), Is.True);
        using (var sarif = JsonDocument.Parse(
                   await File.ReadAllTextAsync(sarifPath)))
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

        var request = WorkerProtocolJson.DeserializeRequest(
            await File.ReadAllTextAsync(project.RequestPath))!;
        var artifact = await CompilerManifestArtifact.ReadAsync(
            request.CompilerManifest.Path);
        Assert.That(artifact.ClaimPaths, Is.Not.Empty);
        Assert.That(artifact.ClaimPaths, Has.Some.EndsWith("Subject.cs"));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                request.Budgets.QueryRlimit,
                Is.EqualTo(WorkerBudgets.DefaultQueryRlimit));
            Assert.That(
                request.Budgets.MethodRlimit,
                Is.EqualTo(WorkerBudgets.DefaultMethodRlimit));
            Assert.That(
                request.Budgets.MethodWallTimeMilliseconds,
                Is.EqualTo(
                    WorkerBudgets.DefaultMethodWallTimeMilliseconds));
            Assert.That(
                request.Budgets.ProjectWallTimeMilliseconds,
                Is.EqualTo(
                    WorkerBudgets.DefaultProjectWallTimeMilliseconds));
            Assert.That(
                request.Budgets.MaxParallelism,
                Is.EqualTo(WorkerBudgets.MaximumParallelism));
            Assert.That(
                request.Budgets.MaximumExpressionDepth,
                Is.EqualTo(
                    WorkerBudgets.DefaultMaximumExpressionDepth));
            Assert.That(request.Cache.Enabled, Is.True);
            Assert.That(
                request.Cache.MaximumBytes,
                Is.EqualTo(WorkerCacheOptions.DefaultMaximumBytes));
            Assert.That(
                request.VerifyPolicy,
                Is.EqualTo(WorkerVerifyPolicy.Advisory));
            Assert.That(artifact.Features, Is.EqualTo(WorkerFeatureSet.All));
            Assert.That(
                request.AssumptionPolicy,
                Is.EqualTo(WorkerAssumptionPolicy.Allow));
            Assert.That(
                request.CompilerManifest.Path,
                Does.EndWith("compiler-manifest.json"));
            Assert.That(
                request.CompilerManifest.Sha256,
                Does.Match("^[0-9a-f]{64}$"));
        }

        var response = WorkerProtocolJson.DeserializeResponse(
            await File.ReadAllTextAsync(project.ResultPath))!;
        await AssertPublicationBindingAsync(request, response);
        var manifestBytes = (await File.ReadAllBytesAsync(project.CompilerManifestPath)).ToImmutableArray();
        using var manifestDocument = JsonDocument.Parse(manifestBytes.AsMemory());
        Assert.That(response.Errors, Is.Empty);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                WorkerProtocolJson.ComputeSha256(manifestBytes),
                Is.EqualTo(request.CompilerManifest.Sha256));
            JsonAssert.Equal(manifestDocument.RootElement, "manifest.hash", response.Manifest.Hash);
            Assert.That(
                response.ClaimResults.Single().Outcome,
                Is.EqualTo(WorkerClaimOutcome.Proven));
            Assert.That(
                request.CompilerManifest.Path,
                Is.EqualTo(Path.GetFullPath(project.CompilerManifestPath)));
        }
    }

    [Test]
    public async Task InheritedStartupHookCannotRunInsideWorker()
    {
        RequireContainerWorker();
        using var project = ConsumerProject.Create(IdentitySource);
        using var temporary = new TempDirectory("sharp-worker-hook-");
        var hookDirectory = Path.Combine(
            temporary.FullName,
            "src/SharpProof.Worker");
        Directory.CreateDirectory(hookDirectory);
        var markerPath = Path.Combine(
            hookDirectory,
            "startup-hook-loaded");
        var originalStartupHooks = Environment.GetEnvironmentVariable(
            "DOTNET_STARTUP_HOOKS");
        var originalTemporaryDirectory = Environment.GetEnvironmentVariable(
            "TMPDIR");
        BuildResult build;
        try
        {
            Environment.SetEnvironmentVariable(
                "DOTNET_STARTUP_HOOKS",
                typeof(global::StartupHook).Assembly.Location);
            Environment.SetEnvironmentVariable("TMPDIR", hookDirectory);
            build = await BuildOkAsync(project.BuildAsync(verify: true, []));
        }
        finally
        {
            Environment.SetEnvironmentVariable(
                "DOTNET_STARTUP_HOOKS",
                originalStartupHooks);
            Environment.SetEnvironmentVariable(
                "TMPDIR",
                originalTemporaryDirectory);
        }

        var response = WorkerProtocolJson.DeserializeResponse(
            await File.ReadAllTextAsync(project.ResultPath))!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(build.Output, Does.Contain("SharpProof Proven"));
            Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));
            Assert.That(
                File.Exists(markerPath),
                Is.False,
                "The worker must not load startup hooks inherited from the build environment.");
        }
    }

    [Test]
    public async Task RelationalSpecificationPackIsExplicitAndPackaged()
    {
        RequireContainerWorker();
        using var project = ConsumerProject.Create(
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
            """);

        var disabledBuild = await BuildOkAsync(project.BuildAsync(verify: true, []));
        var disabled = WorkerProtocolJson.DeserializeResponse(
            await File.ReadAllTextAsync(project.ResultPath))!;

        var enabledBuild = await BuildOkAsync(project.BuildAsync(
            verify: true, [("SharpProofSpecificationPacks", "dotnet.scalar")]));
        var enabled = WorkerProtocolJson.DeserializeResponse(
            await File.ReadAllTextAsync(project.ResultPath))!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                disabled.ClaimResults.Single().Outcome,
                Is.EqualTo(WorkerClaimOutcome.Unknown));
            Assert.That(
                disabled.ClaimResults.Single().Reason,
                Is.EqualTo(WorkerClaimReason.CounterexampleNotReplayable));
            Assert.That(
                enabled.ClaimResults.Single().Outcome,
                Is.EqualTo(WorkerClaimOutcome.Proven));
            Assert.That(
                enabled.ClaimResults.Single().ProofCore.Any(
                    static item => item.StartsWith(
                        "spec-pack:dotnet.scalar@1:",
                        StringComparison.Ordinal)),
                Is.False);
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

    private const string IdentitySource =
        """
        using SharpProof.Attributes;
        public static class Subject {
            public static long Identity(long value) {
                Contract.Ensures(Contract.Result<long>() == value);
                return value;
            }
        }
        """;

    private const string ExecutableIdentitySource =
        IdentitySource +
        """

        public static class Program {
            public static void Main() {
                _ = Subject.Identity(0);
            }
        }
        """;

    private static async Task<CompilerManifestArtifact>
        AssertPublicationBindingAsync(
        WorkerVerifyRequest request, WorkerVerifyResponse response,
        string? workerPath = null)
    {
        var artifact = await CompilerManifestArtifact.ReadAsync(
            request.CompilerManifest.Path);
        var digest = WorkerProtocolJson.ComputeSha256(artifact.Bytes);
        workerPath ??= WorkerOutputPath();
        var workerBinarySha256 = WorkerBinaryIdentity.ComputeSha256(
            workerPath,
            ContainerContract.GetZ3LibrarySha256Required());
        var expectedInputHash = CompilerArtifactInputHash.Compute(
            request, ArtifactDigest.Compute(artifact.Bytes), WorkerCacheIdentity.CurrentToolIdentity,
            WorkerCacheIdentity.Current.ToolVersion, workerBinarySha256,
            WorkerCacheIdentity.Current.ApiSpecIdentity,
            WorkerCacheIdentity.Current.ApiSpecVersion,
            WorkerCacheIdentity.Current.ApiSpecContentSha256);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(digest, Is.EqualTo(request.CompilerManifest.Sha256));
            Assert.That(response.RequestHash,
                Is.EqualTo(WorkerProtocolJson.ComputeRequestHash(request)));
            Assert.That(response.InputHash, Is.EqualTo(expectedInputHash));
            Assert.That(
                response.Summary.Versions.WorkerBinarySha256,
                Is.EqualTo(workerBinarySha256));
            Assert.That(
                artifact.ManifestHash,
                Is.EqualTo(response.Manifest.Hash));
            Assert.That(WorkerProtocolJson.ValidateForRequest(
                response, response.RequestHash, expectedInputHash,
                response.Manifest, request,
                response.Summary.Versions).IsValid,
                Is.True);
        }
        return artifact;
    }
}
