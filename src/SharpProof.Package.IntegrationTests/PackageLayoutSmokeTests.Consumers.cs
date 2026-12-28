using System.Collections.Immutable;
using System.IO.Compression;
using System.Reflection;
using System.Reflection.Metadata;
using System.Runtime.Loader;
using System.Security;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using NUnit.Framework;
using SharpProof.CompilerArtifact;
using SharpProof.CompilerProbe.TestAsset;
using SharpProof.Worker;

namespace SharpProof.Package.Test;

public sealed partial class PackageLayoutSmokeTests
{
    [Test]
    public async Task ProfileOffContractsSymbolIsRejectedBeforeConsumerCompilation()
    {
        var feed = await PackagedProductFeed.GetAsync();
        using var workspace = PackageWorkspace.Create();
        workspace.WriteAnalyzerConsumer(
            feed.Version,
            PackagedProductFeed.MainPackageId,
            """
            using SharpProof.Attributes;
            public static class Subject {
                public static int Requires(int value) {
                    Contract.Requires(value > 0);
                    return value;
                }
                public static int Ensures(int value) {
                    Contract.Ensures(value < 0);
                    return value;
                }
                public static int Increment(int value) {
                    Contract.Ensures(
                        Contract.Result<int>() == value + 1);
                    return value + 1;
                }
            }
            public static class Program {
                public static void Main() {
                    System.Console.WriteLine(
                        "requires=" + Subject.Requires(-5));
                    System.Console.WriteLine(
                        "ensures=" + Subject.Ensures(5));
                    System.Console.WriteLine(Subject.Increment(1));
                }
            }
            """,
            "all",
[
            "SP0045"
]);

        var consumerProject = XDocument.Load(workspace.ConsumerProject);
        var consumerProperties = consumerProject.Root!
            .Elements("PropertyGroup")
            .Single();
        consumerProperties.SetElementValue("SharpProofProfile", "off");
        consumerProperties.SetElementValue(
            "DefineConstants",
            "$(DefineConstants);SHARPPROOF_CONTRACTS");
        consumerProject.Save(workspace.ConsumerProject);

        var restore = await BuildOkAsync(RestoreConsumerAsync(workspace, feed));
        var build = await RunDotNetAsync(
            workspace.ConsumerDirectory,
[
            "build",
            workspace.ConsumerProject,
            "-c",
            "Release",
            "--no-restore",
            "--nologo",
            "/nodeReuse:false",
            "-p:OutputType=Exe",
            "-p:UseAppHost=false"
]);
        Assert.That(build.ExitCode, Is.Not.Zero, build.Output);
        Assert.That(
            build.Output,
            Does.Contain(
                "SHARPPROOF_CONTRACTS is reserved and unsupported in every SharpProof profile")
                .And.Not.Contain("Contract.Result<T>() is valid only inside Contract.Ensures(...)"));
        Assert.That(
            File.Exists(Path.Combine(
                workspace.ConsumerDirectory,
                "bin",
                "Release",
                "net8.0",
                "Consumer.dll")),
            Is.False);
    }

    [Test]
    public async Task CollectorAnalyzerItemsFollowVerificationPolicy()
    {
        var feed = await PackagedProductFeed.GetAsync();
        using var workspace = PackageWorkspace.Create();
        workspace.WritePassingVerifierConsumer(
            feed.Version,
            PackagedProductFeed.VerifierPackageId);
        var restore = await BuildOkAsync(RestoreConsumerAsync(workspace, feed));

        AssertPackagedAnalyzerItems(
            await EvaluatePackagedAnalyzerItemsAsync(workspace, []),
            includePortable: true,
            includeCollector: false);
        AssertPackagedAnalyzerItems(
            await EvaluatePackagedAnalyzerItemsAsync(
                workspace,
[
                ("SharpProofVerify", "true")
]),
            includePortable: true,
            includeCollector: true);
        AssertPackagedAnalyzerItems(
            await EvaluatePackagedAnalyzerItemsAsync(
                workspace,
[
                ("SharpProofProfile", "strict")
]),
            includePortable: true,
            includeCollector: true);
        AssertPackagedAnalyzerItems(
            await EvaluatePackagedAnalyzerItemsAsync(
                workspace,
[
                ("SharpProofProfile", "off"),
                ("SharpProofVerify", "true")
]),
            includePortable: false,
            includeCollector: false);
        AssertPackagedAnalyzerItems(
            await EvaluatePackagedAnalyzerItemsAsync(
                workspace,
[
                ("SharpProofVerify", "true"),
                ("DesignTimeBuild", "true")
]),
            includePortable: true,
            includeCollector: false,
            includeCodeFix: true);
        AssertPackagedAnalyzerItems(
            await EvaluatePackagedAnalyzerItemsAsync(
                workspace,
[
                ("SharpProofVerify", "true"),
                ("_SharpProofVerifierHostSupported", "false")
]),
            includePortable: true,
            includeCollector: true);

        var unsupported = await RunDotNetAsync(
            workspace.ConsumerDirectory,
[
            "build",
            workspace.ConsumerProject,
            "-c",
            "Release",
            "--no-restore",
            "--nologo",
            "/nodeReuse:false",
            "-p:SharpProofVerify=true",
            "-p:_SharpProofVerifierHostSupported=false"
]);
        Assert.That(unsupported.ExitCode, Is.Not.Zero, unsupported.Output);
        Assert.That(
            unsupported.Output,
            Does.Contain(
                "SPB020: SharpProof verification is not supported on this build host"));
    }

    [Test]
    public async Task SourceConsumerAnalyzerItemsFollowVerificationPolicy()
    {
        using var workspace = PackageWorkspace.Create();

        await AssertSourceConsumerAnalyzerItemsAsync(
            workspace,
            includePortable: true,
            includeCollector: false, []);
        await AssertSourceConsumerAnalyzerItemsAsync(
            workspace,
            includePortable: true,
            includeCollector: true,
[
            ("SharpProofVerify", "true")
]);
        await AssertSourceConsumerAnalyzerItemsAsync(
            workspace,
            includePortable: true,
            includeCollector: true,
[
            ("SharpProofProfile", "strict")
]);
        await AssertSourceConsumerAnalyzerItemsAsync(
            workspace,
            includePortable: false,
            includeCollector: false,
[
            ("SharpProofProfile", "off"),
            ("SharpProofVerify", "true")
]);
        await AssertSourceConsumerAnalyzerItemsAsync(
            workspace,
            includePortable: true,
            includeCollector: false,
[
            ("SharpProofVerify", "true"),
            ("DesignTimeBuild", "true")
]);
        await AssertSourceConsumerAnalyzerItemsAsync(
            workspace,
            includePortable: true,
            includeCollector: true,
[
            ("SharpProofVerify", "true"),
            ("_SharpProofVerifierHostSupported", "false")
]);
    }

    [Test]
    [Platform("Linux")]
    public async Task AnalyzerAndProjectIncludesPreserveSemicolonsInPaths()
    {
        using var temporary = new TempDirectory("SharpProof.Package.Semicolon.Test-");
        var root = temporary.FullName;
        var repository = TestRepository.FindRoot();
        var packageRoot = Directory.CreateDirectory(
            Path.Combine(root, "package;layout"));
        var packageBuild = Directory.CreateDirectory(
            Path.Combine(packageRoot.FullName, "build"));
        foreach (var fileName in ImmutableArray.Create("SharpProof.ConsumerContract.props", "SharpProof.props", "SharpProof.targets"))
        {
            File.Copy(
                Path.Combine(
                    repository,
                    "src/SharpProof.Package",
                    "build",
                    fileName),
                Path.Combine(packageBuild.FullName, fileName));
        }

        var packageProject = Path.Combine(root, "PackageConsumer.csproj");
        var configuredPackageRoot = Path.Combine(
            root,
            "configured;package");
        await WriteUtf8Async(
            packageProject,
            $"""
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net8.0</TargetFramework>
                    <SharpProofVerify>true</SharpProofVerify>
                    <_SharpProofTestAnalyzerDirectory>{SecurityElement.Escape(Path.Combine(configuredPackageRoot, "analyzers"))}</_SharpProofTestAnalyzerDirectory>
                    <_SharpProofTestCollectorDirectory>{SecurityElement.Escape(Path.Combine(configuredPackageRoot, "collector"))}</_SharpProofTestCollectorDirectory>
                    <_SharpProofSharedDirectory>{SecurityElement.Escape(Path.Combine(configuredPackageRoot, "shared"))}</_SharpProofSharedDirectory>
                  </PropertyGroup>
                  <Import Project="{EscapeMsBuildImportPath(Path.Combine(packageBuild.FullName, "SharpProof.props"))}" />
                  <Import Project="{EscapeMsBuildImportPath(Path.Combine(packageBuild.FullName, "SharpProof.targets"))}" />
                </Project>
                """);
        var packageEvaluation = await RunDotNetAsync(
            root,
[
            "msbuild",
            packageProject,
            "-getItem:Analyzer",
            "--nologo"
]);
        Assert.That(
            packageEvaluation.ExitCode,
            Is.Zero,
            packageEvaluation.Output);
        var packageAnalyzers = GetEvaluatedItemIdentities(
            packageEvaluation.Output,
            "Analyzer",
            "SharpProofAnalyzerRole");

        var sourceRoot = Directory.CreateDirectory(
            Path.Combine(root, "source;tree"));
        var sourceProps = Path.Combine(
            sourceRoot.FullName,
            "eng/AnalyzerConsumer.props");
        Directory.CreateDirectory(Path.GetDirectoryName(sourceProps)!);
        File.Copy(
            Path.Combine(repository, "eng/AnalyzerConsumer.props"),
            sourceProps);
        var sourcePackageBuild = Directory.CreateDirectory(Path.Combine(
            sourceRoot.FullName,
            "src/SharpProof.Package",
            "build"));
        File.Copy(
            Path.Combine(
                repository,
                "src/SharpProof.Package",
                "build",
                "SharpProof.ConsumerContract.props"),
            Path.Combine(
                sourcePackageBuild.FullName,
                "SharpProof.ConsumerContract.props"));
        var sourceProject = Path.Combine(root, "SourceConsumer.csproj");
        await WriteUtf8Async(
            sourceProject,
            $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net8.0</TargetFramework>
                <SharpProofVerify>true</SharpProofVerify>
              </PropertyGroup>
              <Import Project="{EscapeMsBuildImportPath(sourceProps)}" />
            </Project>
            """);
        var sourceEvaluation = await RunDotNetAsync(
            root,
[
            "msbuild",
            sourceProject,
            "-getItem:Analyzer;ProjectReference",
            "--nologo"
]);
        Assert.That(
            sourceEvaluation.ExitCode,
            Is.Zero,
            sourceEvaluation.Output);
        var sourceAnalyzers = GetEvaluatedItemIdentities(
            sourceEvaluation.Output,
            "Analyzer")
            .Where(path =>
                ExpectedAnalyzerDependencyFileNames.Contains(
                    Path.GetFileName(path),
                    StringComparer.Ordinal) ||
                ExpectedCollectorDependencyFileNames.Contains(
                    Path.GetFileName(path),
                    StringComparer.Ordinal))
            .ToImmutableArray();
        var sourceProjects = GetEvaluatedItemIdentities(
            sourceEvaluation.Output,
            "ProjectReference");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                packageAnalyzers.Select(Path.GetFileName),
                Is.EquivalentTo(
                    ExpectedAnalyzerEntryFileNames
                        .Concat(ExpectedGeneratorEntryFileNames)
                        .Concat(ExpectedAnalyzerDependencyFileNames)
                        .Concat(ExpectedCollectorEntryFileNames)
                        .Concat(ExpectedCollectorDependencyFileNames)));
            Assert.That(
                packageAnalyzers,
                Has.All.Contains("configured;package"));
            Assert.That(
                sourceAnalyzers.Select(Path.GetFileName),
                Is.EquivalentTo(
                    ExpectedAnalyzerDependencyFileNames.Concat(
                        ExpectedCollectorDependencyFileNames)));
            Assert.That(
                sourceProjects.Select(Path.GetFileName),
                Is.EquivalentTo(ExpectedSourceAnalyzerProjectFileNames));
            Assert.That(
                sourceAnalyzers.Concat(sourceProjects),
                Has.All.Contains("source;tree"));
        }
    }

    [Test]
    public async Task SourceConsumerAnalyzerDependenciesUseMappedConfiguration()
    {
        using var workspace = PackageWorkspace.Create();
        var solution = workspace.WriteMappedSourceConsumerSolution();

        var evaluation = await BuildOkAsync(RunDotNetAsync(
            workspace.ConsumerDirectory,
[
            "msbuild",
            solution,
            "-target:Consumer:CaptureMappedAnalyzerItems",
            "-property:Configuration=Debug",
            "-property:Platform=Any CPU",
            "-property:DesignTimeBuild=true",
            "--nologo"
]));
        Assert.That(
            await File.ReadAllLinesAsync(
                workspace.MappedProjectConfigurationsPath),
            Does.Contain("SharpProof.Analyzer|Release"));

        var dependencyPaths = (await File.ReadAllLinesAsync(
                workspace.MappedAnalyzerItemsPath))
            .Where(path => ExpectedAnalyzerDependencyFileNames.Contains(
                Path.GetFileName(path),
                StringComparer.Ordinal))
            .ToImmutableArray();
        Assert.That(
            dependencyPaths.Select(Path.GetFileName),
            Is.EquivalentTo(ExpectedAnalyzerDependencyFileNames));
        Assert.That(
            dependencyPaths,
            Has.All.Matches<string>(path => path.Contains(
                Path.Combine("Release", "netstandard2.0"),
                StringComparison.Ordinal)));
        Assert.That(
            dependencyPaths,
            Has.None.Matches<string>(path => path.Contains(
                Path.Combine("Debug", "netstandard2.0"),
                StringComparison.Ordinal)));
    }

    [TestCase(
        "SharpProofMode",
        "contracts",
        "SharpProofMode is not supported")]
    [TestCase(
        "SharpProofPortableAnalyzerPath",
        "legacy.dll",
        "SharpProofPortableAnalyzerPath is not supported")]
    public async Task SourceConsumerRejectsRetiredConfiguration(
        string property,
        string value,
        string expectedMessage)
    {
        System.ArgumentNullException.ThrowIfNull(expectedMessage);
        System.ArgumentNullException.ThrowIfNull(property);
        System.ArgumentNullException.ThrowIfNull(value);
        using var workspace = PackageWorkspace.Create();
        workspace.WriteSourceConsumerEvaluationProject([(property, value)]);

        var validation = await RunDotNetAsync(
            workspace.ConsumerDirectory,
[
            "msbuild",
            workspace.ConsumerProject,
            "-target:_SharpProofValidateConsumerConfiguration",
            "--nologo"
]);

        Assert.That(validation.ExitCode, Is.Not.Zero, validation.Output);
        Assert.That(validation.Output, Does.Contain(expectedMessage));
    }

    [TestCase("netstandard2.0")]
    [TestCase("net472")]
    public async Task PortablePackageBuildsFrameworkConsumerFromIsolatedFeed(
        string targetFramework)
    {
        System.ArgumentNullException.ThrowIfNull(targetFramework);
        var feed = await PackagedProductFeed.GetAsync();
        using var workspace = PackageWorkspace.Create();
        workspace.WriteFrameworkConsumer(feed.Version, targetFramework);
        var restore = await BuildOkAsync(RestoreConsumerAsync(
            workspace,
            feed,
            includeNetStandardFrameworkPackages:
                targetFramework == "netstandard2.0",
            includeNet472ReferenceAssemblies:
                targetFramework == "net472"));

        var enabledItems = await BuildOkAsync(RunDotNetAsync(
            workspace.ConsumerDirectory,
[
            "msbuild",
            workspace.ConsumerProject,
            "-getItem:Analyzer",
            "--nologo"
]));
        var packagedAnalyzerItems =
            GetPackagedAnalyzerItems(enabledItems.Output);
        Assert.That(
            packagedAnalyzerItems
                .Where(static item => item.Role == "EntryPoint")
                .Select(static item => item.FileName),
            Is.EquivalentTo(ExpectedAnalyzerEntryFileNames));
        Assert.That(
            packagedAnalyzerItems
                .Where(static item => item.Role == "Generator")
                .Select(static item => item.FileName),
            Is.EquivalentTo(ExpectedGeneratorEntryFileNames));

        // net472 qualification is intentionally build-only: the package
        // supplies compiler analyzers, but this test never executes the
        // resulting .NET Framework consumer assembly.
        // Framework qualification only checks that the packaged project can
        // compile on each target; analyzer diagnostics are covered by the
        // dedicated analyzer regression fixtures below. Avoid running the
        // analyzer for these build-only compatibility checks.
        var build = await BuildOkAsync(BuildAnalyzerConsumerAsync(
            workspace,
            runAnalyzers: false));
    }

    [Test]
    public async Task VerifierPackageTransitivelySuppliesPortableProduct()
    {
        var feed = await PackagedProductFeed.GetAsync();
        using var workspace = PackageWorkspace.Create();
        workspace.WritePassingVerifierConsumer(
            feed.Version,
            PackagedProductFeed.VerifierPackageId);
        var restore = await BuildOkAsync(RestoreConsumerAsync(workspace, feed));

        var enabledItems = await BuildOkAsync(RunDotNetAsync(
            workspace.ConsumerDirectory,
[
            "msbuild",
            workspace.ConsumerProject,
            "-getItem:Analyzer",
            "--nologo"
]));
        var packagedAnalyzerItems =
            GetPackagedAnalyzerItems(enabledItems.Output);
        Assert.That(
            packagedAnalyzerItems
                .Where(static item => item.Role == "EntryPoint")
                .Select(static item => item.FileName),
            Is.EquivalentTo(ExpectedAnalyzerEntryFileNames));
        Assert.That(
            packagedAnalyzerItems
                .Where(static item => item.Role == "Generator")
                .Select(static item => item.FileName),
            Is.EquivalentTo(ExpectedGeneratorEntryFileNames));
        Assert.That(
            packagedAnalyzerItems
                .Where(static item => item.Role == "Dependency")
                .Select(static item => item.FileName),
            Is.EquivalentTo(ExpectedAnalyzerDependencyFileNames));

        var advisory = await BuildOkAsync(BuildAnalyzerConsumerAsync(workspace));
        Assert.That(advisory.Output, Does.Not.Contain("SP0045"));

        var verification = await RunDotNetAsync(
            workspace.ConsumerDirectory,
[
            "build",
            workspace.ConsumerProject,
            "-c",
            "Release",
            "--no-restore",
            "--nologo",
            "/nodeReuse:false",
            "-p:SharpProofVerify=true"
]);
        Assert.That(
            verification.ExitCode,
            Is.Zero,
            verification.Output);
        Assert.That(
            verification.Output,
            Does.Contain("SharpProof Proven"));
        Assert.That(File.Exists(workspace.ResultPath), Is.True);
    }

    [Test]
    public async Task PackagedVerifierReplaysObjectAndArrayAllocationEffects()
    {
        TestRepository.RequireCanonicalContainer();
        var feed = await PackagedProductFeed.GetAsync();
        using var workspace = PackageWorkspace.Create();
        workspace.WriteEffectReplayVerifierConsumer(feed.Version);
        var restore = await BuildOkAsync(RestoreConsumerAsync(workspace, feed));

        var verification = await RunDotNetAsync(
            workspace.ConsumerDirectory,
[
            "build",
            workspace.ConsumerProject,
            "-c",
            "Release",
            "--no-restore",
            "--nologo",
            "/nodeReuse:false",
            "-p:SharpProofVerify=true",
            "-p:SharpProofVerifyCacheEnabled=true"
]);
        Assert.That(
            verification.ExitCode,
            Is.Not.Zero,
            verification.Output);
        Assert.That(
            verification.Output,
            Does.Contain("SharpProof Refuted")
                .And.Contain("SP0051"));
        Assert.That(
            File.Exists(workspace.ResultPath),
            Is.True,
            verification.Output);
        Assert.That(
            File.Exists(workspace.CompilerManifestPath),
            Is.True,
            verification.Output);

        using (var manifest = JsonDocument.Parse(
                   await File.ReadAllTextAsync(
                       workspace.CompilerManifestPath)))
        {
            JsonAssert.Equal(manifest.RootElement, "schemaVersion", CompilerManifestArtifactVersions.Current);
            var effectClaims = manifest.RootElement
                .GetProperty("callables")
                .EnumerateArray()
                .SelectMany(static callable => ((callable.ValueKind == System.Text.Json.JsonValueKind.Undefined) ? throw new System.ArgumentException("Value must be initialized.", nameof(callable)) : (callable
                    .GetProperty("effectClaims")
                    .EnumerateArray()
                    .Select(claim => ((claim.ValueKind == System.Text.Json.JsonValueKind.Undefined) ? throw new System.ArgumentException("Value must be initialized.", nameof(claim)) : (new
                    {
                        CallableId = callable
                            .GetProperty("callableId")
                            .GetString() ?? string.Empty,
                        Claim = claim
                    }))))))
                .ToImmutableArray();
            Assert.That(effectClaims, Has.Length.EqualTo(2));
            Assert.That(
                effectClaims.Select(static item => item.Claim
                    .GetProperty("claimId")
                    .GetString()),
                Is.Unique.And.All.Not.Empty);
        }

        using var result = JsonDocument.Parse(
            await File.ReadAllTextAsync(workspace.ResultPath));
        JsonAssert.Equal(result.RootElement, "runStatus", "Complete");
        JsonAssert.Equal(result.RootElement, "summary.cacheStatus", "Written");
        var claims = result.RootElement
            .GetProperty("claimResults")
            .EnumerateArray()
            .ToImmutableArray();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(claims, Has.Length.EqualTo(2));
            Assert.That(
                claims.Select(static claim =>
                    ((claim.ValueKind == System.Text.Json.JsonValueKind.Undefined) ? throw new System.ArgumentException("Value must be initialized.", nameof(claim)) : (claim.GetProperty("outcome").GetString()))),
                Is.All.EqualTo("Refuted"));
            Assert.That(
                claims.Select(static claim =>
                    ((claim.ValueKind == System.Text.Json.JsonValueKind.Undefined) ? throw new System.ArgumentException("Value must be initialized.", nameof(claim)) : (claim.GetProperty("effectCertainty").GetString()))),
                Is.All.EqualTo("DefiniteViolation"));
            Assert.That(
                claims.Select(static claim => ((claim.ValueKind == System.Text.Json.JsonValueKind.Undefined) ? throw new System.ArgumentException("Value must be initialized.", nameof(claim)) : (claim
                        .GetProperty("effectWitness")
                        .GetProperty("kind")
                        .GetString())))
                    .OrderBy(static kind => kind, StringComparer.Ordinal),
                Is.EqualTo(ExpectedAllocationReplayWitnessKinds));
        }
    }

    [Test]
    public async Task PackagedVerifierPreservesLinkedAndMappedLocationsInSarif()
    {
        TestRepository.RequireCanonicalContainer();
        var feed = await PackagedProductFeed.GetAsync();
        using var workspace = PackageWorkspace.Create();
        workspace.WriteLinkedMappedVerifierConsumer(feed.Version);
        var restore = await BuildOkAsync(RestoreConsumerAsync(workspace, feed));

        var verification = await RunDotNetAsync(
            workspace.ConsumerDirectory,
[
            "build",
            workspace.ConsumerProject,
            "-c",
            "Release",
            "--no-restore",
            "--nologo",
            "/nodeReuse:false",
            "-p:SharpProofVerify=true",
            "-p:SharpProofVerifyCacheEnabled=false",
            "-p:SharpProofVerifySarifFile=" + workspace.SarifPath
]);
        Assert.That(verification.ExitCode, Is.Not.Zero);
        Assert.That(
            verification.Output,
            Does.Contain("SharpProof Refuted")
                .And.Contain("SP0051"));
        Assert.That(
            File.Exists(workspace.CompilerManifestPath),
            Is.True,
            verification.Output);
        Assert.That(
            File.Exists(workspace.SarifPath),
            Is.True,
            verification.Output);

        var expectedMappedPath = Path.GetFullPath(
            Path.Combine(
                Path.GetDirectoryName(workspace.LinkedSourcePath)!,
                "mapped",
                "contracts",
                "Identity.cs"));
        using (var manifest = JsonDocument.Parse(
                   await File.ReadAllTextAsync(
                       workspace.CompilerManifestPath)))
        {
            var claims = manifest.RootElement
                .GetProperty("manifest")
                .GetProperty("claims")
                .EnumerateArray()
                .ToImmutableArray();
            Assert.That(claims, Has.Length.EqualTo(1));
            var location = claims[0].GetProperty("location");
            JsonAssert.Equal(location, "path", expectedMappedPath);
            JsonAssert.Equal(location, "line", 73);
        }

        using var sarif = JsonDocument.Parse(
            await File.ReadAllTextAsync(workspace.SarifPath));
        var refuted = sarif.RootElement
            .GetProperty("runs")[0]
            .GetProperty("results")
            .EnumerateArray()
            .Single(static result =>
                result.GetProperty("ruleId").GetString() ==
                "SharpProof.Refuted");
        var physicalLocation = refuted
            .GetProperty("locations")[0]
            .GetProperty("physicalLocation");
        JsonAssert.Equal(
            physicalLocation,
            "artifactLocation.uri",
            new Uri(expectedMappedPath).AbsoluteUri);
        JsonAssert.Equal(physicalLocation, "region.startLine", 73);
    }

    [Test]
    public async Task VerifierPackageRegistersCoreAndFullTaskHostsWithoutDuplicateEntrypoints()
    {
        var feed = await PackagedProductFeed.GetAsync();
        using var archive = await ZipFile.OpenReadAsync(
            feed.GetPackagePath(PackagedProductFeed.VerifierPackageId), TestContext.CurrentContext.CancellationToken);
        var targets = XDocument.Parse(ReadArchiveText(archive, "build/SharpProof.Verifier.targets"));
        var root = targets.Root ?? throw new InvalidDataException("The verifier targets have no project root.");
        var registrations = root.Elements("UsingTask").ToImmutableArray();
        Assert.That(registrations, Has.Length.EqualTo(16));
        var guards = registrations.Single(task => (string?)task.Attribute("TaskName") == "SharpProof.BuildTasks.EmitRuntimeGuards");
        Assert.That((string?)guards.Attribute("AssemblyFile"), Is.EqualTo("$(_SharpProofBuildTasksPath)"));
        Assert.That((string?)guards.Attribute("Condition"), Does.Contain("'$(SharpProofRuntimeGuards)' == 'public'")
            .And.Contain("'$(MSBuildRuntimeType)' == 'Core'"));
        foreach (var taskName in ImmutableArray.Create("InvalidatePublishedResult", "RunVerifier", "ValidatePublishedVerificationResult", "ResetPublishedVerification",
            "StampContractsExport"))
        {
            var coreRegistrations = 0;
            var fullNet472Registrations = 0;
            var fullRegistrations = 0;
            foreach (var registration in registrations)
            {
                if ((string?)registration.Attribute("TaskName") != "SharpProof.BuildTasks." + taskName)
                {
                    continue;
                }
                var condition = (string?)registration.Attribute("Condition");
                if (condition == "'$(MSBuildRuntimeType)' == 'Core'")
                {
                    Assert.That((string?)registration.Attribute("AssemblyFile"), Is.EqualTo("$(_SharpProofBuildTasksPath)"));
                    Assert.That(registration.Attribute("Runtime"), Is.Null);
                    Assert.That(registration.Attribute("TaskFactory"), Is.Null);
                    coreRegistrations++;
                }
                else if ((string?)registration.Attribute("AssemblyFile") == "$(_SharpProofNet472BuildTasksPath)")
                {
                    Assert.That(condition, Does.Contain("'$(MSBuildRuntimeType)' == 'Full'")
                        .And.Contain("'$(MSBuildRuntimeType)' == 'Mono'")
                        .And.Contain("VersionGreaterThanOrEquals('$(MSBuildVersion)', '17.11')")
                        .And.Contain("VersionLessThan('$(MSBuildVersion)', '18.0')"));
                    Assert.That(registration.Attribute("Runtime"), Is.Null);
                    Assert.That(registration.Attribute("TaskFactory"), Is.Null);
                    fullNet472Registrations++;
                }
                else
                {
                    Assert.That((string?)registration.Attribute("AssemblyFile"), Is.EqualTo("$(_SharpProofBuildTasksPath)"));
                    Assert.That(condition, Does.Contain("'$(MSBuildRuntimeType)' == 'Full'")
                        .And.Contain("'$(UsingMicrosoftNETSdk)' == 'true'")
                        .And.Contain("VersionGreaterThanOrEquals('$(MSBuildVersion)', '18.0')"));
                    Assert.That((string?)registration.Attribute("Runtime"), Is.EqualTo("NET"));
                    Assert.That((string?)registration.Attribute("TaskFactory"), Is.EqualTo("TaskHostFactory"));
                    fullRegistrations++;
                }
            }
            Assert.That(coreRegistrations, Is.EqualTo(1), taskName);
            Assert.That(fullNet472Registrations, Is.EqualTo(1), taskName);
            Assert.That(fullRegistrations, Is.EqualTo(1), taskName);
        }
    }

    [Test]
    public async Task VerifierPackageAutoImportEvaluatesSdkRequirementAfterSdkInitialization()
    {
        TestRepository.RequireCanonicalContainer();
        var feed = await PackagedProductFeed.GetAsync();
        using var workspace = PackageWorkspace.Create();
        workspace.WriteConsumer(feed.Version, PackagedProductFeed.VerifierPackageId);
        await BuildOkAsync(RestoreConsumerAsync(workspace, feed));
        var evaluation = await RunDotNetAsync(
            workspace.ConsumerDirectory,
[
            "msbuild", workspace.ConsumerProject,
            "-getProperty:NETCoreSdkVersion,_SharpProofVerifierHostSupported",
            "--nologo"
]);
        Assert.That(evaluation.ExitCode, Is.Zero, evaluation.Output);
        using var document = JsonDocument.Parse(evaluation.Output);
        var properties = document.RootElement.GetProperty("Properties");
        Assert.That(Version.Parse(properties.GetProperty("NETCoreSdkVersion").GetString()!),
            Is.GreaterThanOrEqualTo(new Version(10, 0, 100)));
        Assert.That(properties.GetProperty("_SharpProofVerifierHostSupported").GetString(),
            Is.EqualTo("true"),
            "The package props import must not reject the host before the SDK initializes its version.");
    }

    [TestCase("8.0.100")]
    [TestCase("8.0.399")]
    public async Task VerifierPackageRejectsSdkThatOnlySupportsPortableAnalysis(string sdkVersion)
    {
        System.ArgumentNullException.ThrowIfNull(sdkVersion);
        var feed = await PackagedProductFeed.GetAsync();
        using var workspace = PackageWorkspace.Create();
        workspace.WriteConsumer(feed.Version, PackagedProductFeed.VerifierPackageId);
        var restore = await BuildOkAsync(RestoreConsumerAsync(workspace, feed));
        var verification = await RunDotNetAsync(
            workspace.ConsumerDirectory,
[
            "msbuild", workspace.ConsumerProject,
            "-t:SharpProofRejectUnsupportedWorkerHost",
            "-p:_SharpProofVerifyActive=true",
            "-p:NETCoreSdkVersion=" + sdkVersion,
            "--nologo"
]);
        Assert.That(verification.ExitCode, Is.Not.Zero, verification.Output);
        Assert.That(verification.Output,
            Does.Contain("8.0.400 or newer")
                .And.Contain("SharpProofProfile=advisory"));
    }

    [Test]
    public async Task VerifierPackageRejectsAnUnsupportedBuildProcess()
    {
        var feed = await PackagedProductFeed.GetAsync();
        using var workspace = PackageWorkspace.Create();
        workspace.WriteConsumer(
            feed.Version,
            PackagedProductFeed.VerifierPackageId);
        var restore = await BuildOkAsync(RestoreConsumerAsync(workspace, feed));

        var verification = await RunDotNetAsync(
            workspace.ConsumerDirectory,
[
            "build",
            workspace.ConsumerProject,
            "-c",
            "Release",
            "--no-restore",
            "--nologo",
            "/nodeReuse:false",
            "-p:SharpProofVerify=true",
            "-p:_SharpProofVerifierProcessArchitecture=X86"
]);

        Assert.That(
            verification.ExitCode,
            Is.Not.Zero,
            verification.Output);
        Assert.That(
            verification.Output,
            Does.Contain(
                "SPB020: SharpProof verification is not supported on this build host")
                .And.Contain("process architecture X86"));
    }

    [Test]
    public async Task LibraryAuthorSplitVerifiesAndPacksOnlyAttributesDependency()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var feed = await PackagedProductFeed.GetAsync();
        using var workspace = PackageWorkspace.Create();
        var libraryDirectory = Path.Combine(workspace.ConsumerDirectory, "Library");
        Directory.CreateDirectory(libraryDirectory);
        var libraryProject = Path.Combine(libraryDirectory, "MyVerifiedLibrary.csproj");
        await File.WriteAllTextAsync(libraryProject, $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net8.0</TargetFramework>
                <PackageId>MyVerifiedLibrary</PackageId>
                <Version>1.0.0</Version>
                <RestoreSources>{SecurityElement.Escape(feed.Source)}</RestoreSources>
                <RestorePackagesPath>{SecurityElement.Escape(workspace.PackageCache)}</RestorePackagesPath>
              </PropertyGroup>
              <ItemGroup>
                <PackageReference Include="SharpProof.Attributes" Version="{feed.Version}" />
                <PackageReference Include="SharpProof.Verifier" Version="{feed.Version}" PrivateAssets="all" />
              </ItemGroup>
            </Project>
            """, ct);
        await File.WriteAllTextAsync(Path.Combine(libraryDirectory, "Counter.cs"), """
            using SharpProof.Attributes;

            public static class Counter
            {
                public static int Next(int value)
                {
                    Contract.Requires(value >= 0 && value < int.MaxValue);
                    Contract.Ensures(Contract.Result<int>() == Contract.Old(value) + 1);
                    return checked(value + 1);
                }
            }
            """, ct);

        var packDirectory = Path.Combine(workspace.ConsumerDirectory, "packed");
        Directory.CreateDirectory(packDirectory);
        await BuildOkAsync(RunDotNetAsync(
            libraryDirectory,
            [
                "pack",
                libraryProject,
                "-c",
                "Release",
                "--nologo",
                "/nodeReuse:false",
                "-o",
                packDirectory
            ]));

        var resultPath = Path.Combine(libraryDirectory, "obj", "Release", "net8.0", "SharpProof", "result.json");
        Assert.That(File.Exists(resultPath), Is.True, "Library build with SharpProof.Verifier PrivateAssets=all must still publish verification evidence.");
        var resultJson = await File.ReadAllTextAsync(resultPath, ct);
        Assert.That(resultJson, Does.Contain("\"Proven\""));

        var packagePath = Path.Combine(packDirectory, "MyVerifiedLibrary.1.0.0.nupkg");
        Assert.That(File.Exists(packagePath), Is.True);
        await using var archive = await ZipFile.OpenReadAsync(packagePath, ct);
        var nuspecEntry = archive.Entries.Single(static entry => entry.FullName.EndsWith(".nuspec", StringComparison.OrdinalIgnoreCase));
        await using var stream = await nuspecEntry.OpenAsync(ct);
        var nuspec = XDocument.Load(stream);
        var dependencyIds = nuspec.Descendants()
            .Where(static element => element.Name.LocalName == "dependency")
            .Select(static element => element.Attribute("id")?.Value)
            .ToImmutableArray();
        Assert.That(dependencyIds, Is.EqualTo(ImmutableArray.Create(PackagedProductFeed.AttributesPackageId)));
    }
}
