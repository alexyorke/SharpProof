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
    public async Task PackageGraphAndLayoutsAreExact()
    {
        var feed = await PackagedProductFeed.GetAsync();

        VerifyPackageGraph(feed);
        VerifyPackageLayouts(feed);
    }

    [Test]
    public async Task VerifierUsesFrameworkLibrariesWithoutRedundantWindowsManagedRuntimeTargets()
    {
        var feed = await PackagedProductFeed.GetAsync();
        using var archive = await ZipFile.OpenReadAsync(
            feed.GetPackage(PackagedProductFeed.VerifierPackageId).Path,
            TestContext.CurrentContext.CancellationToken);
        using var dependencies = JsonDocument.Parse(ReadArchiveText(archive, "tools/net10/SharpProof.Worker.deps.json"));
        var windowsAssets = dependencies.RootElement.GetProperty("targets").EnumerateObject()
            .SelectMany(static target => target.Value.ValueKind != JsonValueKind.Object ? throw new System.ArgumentException("Dependency metadata must be an object.", nameof(target)) : (target.Value.EnumerateObject()))
            .Where(static library => library.Value.TryGetProperty("runtimeTargets", out _))
            .SelectMany(static library => library.Value.ValueKind != JsonValueKind.Object ? throw new System.ArgumentException("Dependency metadata must be an object.", nameof(library)) : (library.Value.GetProperty("runtimeTargets").EnumerateObject()))
            .Where(static asset => asset.Value.GetProperty("assetType").GetString() == "runtime" &&
                asset.Value.GetProperty("rid").GetString() is "win" or "win-x64" or "win-arm64")
            .Select(static asset => asset.Value.ValueKind != JsonValueKind.Object ? throw new System.ArgumentException("Dependency metadata must be an object.", nameof(asset)) : (asset.Name)).ToImmutableArray();
        Assert.That(windowsAssets, Is.Empty,
            "The .NET 10 worker uses framework libraries rather than redundant Windows runtime copies.");
        foreach (var asset in windowsAssets)
        {
            Assert.That(archive.GetEntry("tools/net10/" + asset), Is.Not.Null,
                "The portable worker deps manifest selects this managed asset on Windows: " + asset);
        }
    }

    [Test]
    public async Task VerifierNativeToolDoesNotBecomeApplicationRuntimeAsset()
    {
        var feed = await PackagedProductFeed.GetAsync();
        using var workspace = PackageWorkspace.Create();
        workspace.WriteRuntimeAssetIsolationConsumer(feed.Version);
        var restore = await BuildOkAsync(RestoreConsumerAsync(workspace, feed));

        var assetsPath = Path.Combine(
            workspace.ConsumerDirectory,
            "obj",
            "project.assets.json");
        using (var assets = JsonDocument.Parse(
                   await File.ReadAllTextAsync(assetsPath)))
        {
            foreach (var target in assets.RootElement
                         .GetProperty("targets")
                         .EnumerateObject())
            {
                foreach (var library in target.Value.EnumerateObject())
                {
                    foreach (var assetKind in ImmutableArray.Create("native", "runtime", "runtimeTargets"))
                    {
                        if (!library.Value.TryGetProperty(
                                assetKind,
                                out var assetsByPath))
                        {
                            continue;
                        }
                        Assert.That(
                            assetsByPath.EnumerateObject()
                                .Select(static asset => ((asset.Value.ValueKind == System.Text.Json.JsonValueKind.Undefined) ? throw new System.ArgumentException("Value must be initialized.", nameof(asset)) : (asset.Name))),
                            Has.None.EndsWith("libz3.so"),
                            target.Name + "/" + library.Name + "/" + assetKind);
                    }
                }
            }
        }

        var runtimeItems = await BuildOkAsync(RunDotNetAsync(
            workspace.ConsumerDirectory,
[
            "msbuild",
            workspace.ConsumerProject,
            "-t:CaptureRuntimeAssets",
            "--nologo",
            "/nodeReuse:false"
]));
        Assert.That(
            await File.ReadAllTextAsync(Path.Combine(
                workspace.ConsumerDirectory,
                "obj",
                "runtime-assets.txt")),
            Does.Not.Contain("libz3.so"));

        var build = await BuildOkAsync(BuildAnalyzerConsumerAsync(workspace));
        var publish = await BuildOkAsync(RunDotNetAsync(
            workspace.ConsumerDirectory,
[
            "publish",
            workspace.ConsumerProject,
            "-c",
            "Release",
            "--no-build",
            "--no-restore",
            "--nologo",
            "/nodeReuse:false"
]));
        Assert.That(
            Directory.EnumerateFiles(
                workspace.ConsumerDirectory,
                "libz3.so",
                SearchOption.AllDirectories),
            Is.Empty);
    }

    [Test]
    public async Task StrictAnalyzerSetDiscoversEachEntrypointOnce()
    {
        var feed = await PackagedProductFeed.GetAsync();
        using var directory = new TempDirectory(
            "sharpproof-analyzer-discovery-");
        await ZipFile.ExtractToDirectoryAsync(
            feed.GetPackagePath(PackagedProductFeed.VerifierPackageId),
            directory.FullName,
            TestContext.CurrentContext.CancellationToken);
        var analyzerDirectory = Path.Combine(
            directory.FullName,
            "tools",
            "analyzers",
            "dotnet",
            "cs");
        var collectorDirectory = Path.Combine(
            directory.FullName,
            "tools",
            "collector");
        var sharedDirectory = Path.Combine(
            directory.FullName,
            "tools",
            "shared",
            "netstandard2.0");
        using var loader = new PackageAnalyzerAssemblyLoader();
        foreach (var dependencyDirectory in ImmutableArray.Create(analyzerDirectory, collectorDirectory, sharedDirectory))
        {
            foreach (var dependency in Directory.EnumerateFiles(dependencyDirectory, "*.dll"))
            {
                loader.AddDependencyLocation(dependency);
            }
        }

        var failuresBuilder = ImmutableArray.CreateBuilder<string>();
        var analyzersBuilder = ImmutableArray.CreateBuilder<DiagnosticAnalyzer>();
        var generatorsBuilder = ImmutableArray.CreateBuilder<ISourceGenerator>();
        foreach (var path in ImmutableArray.Create(Path.Combine(
                         analyzerDirectory,
                         "SharpProof.Analyzer.dll"), Path.Combine(
                         collectorDirectory,
                         "SharpProof.CompilerCollector.dll"), Path.Combine(
                         sharedDirectory,
                         "SharpProof.Compiler.Semantics.dll")))
        {
            var reference = new AnalyzerFileReference(path, loader);
            reference.AnalyzerLoadFailed += (_, args) =>
            {
                System.ArgumentNullException.ThrowIfNull(args);
                failuresBuilder.Add(args.ErrorCode + ": " + args.Message);
            };
            analyzersBuilder.AddRange(reference.GetAnalyzers(
                LanguageNames.CSharp));
            generatorsBuilder.AddRange(reference.GetGenerators(
                LanguageNames.CSharp));
        }

        var failures = failuresBuilder.ToImmutable();
        var analyzers = analyzersBuilder.ToImmutable();
        var generators = generatorsBuilder.ToImmutable();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(failures, Is.Empty);
            Assert.That(
                analyzers.Count(analyzer =>
                    string.Equals(
                        analyzer.GetType().FullName,
                        "SharpProof.Analyzer.SharpProofAnalyzer",
                        StringComparison.Ordinal)),
                Is.EqualTo(1));
            Assert.That(
                analyzers.Count(analyzer =>
                    string.Equals(
                        analyzer.GetType().FullName,
                        "SharpProof.CompilerCollector.FinalCompilationCollectorAnalyzer",
                        StringComparison.Ordinal)),
                Is.EqualTo(1));
            Assert.That(
                analyzers,
                Has.Length.EqualTo(2));
            Assert.That(
                generators,
                Is.Empty);
        }
    }

    [Test]
    public async Task SymbolPackagesAreExactPortableSourceLinkedAndEmbedded()
    {
        var feed = await PackagedProductFeed.GetAsync();
        var repositoryRoot = TestRepository.FindRoot();
        var revision = await BuildOkAsync(RunProcessAsync(
            repositoryRoot,
            "git",
[
            "rev-parse",
            "HEAD"
]));
        var commit = revision.Output.Trim();
        Assert.That(
            commit,
            Does.Match("^[0-9a-f]{40}$"));

        foreach (var package in feed.Packages)
        {
            VerifyRepositoryMetadata(package.Path, commit);
        }
        foreach (var package in feed.SymbolPackages)
        {
            var symbolPackagePath =
                feed.GetSymbolPackagePath(package.Id);
            VerifyRepositoryMetadata(symbolPackagePath, commit);
            VerifySymbolPackagePair(
                feed.GetPackagePath(package.Id),
                symbolPackagePath,
                package.Id + ".nuspec",
                commit);
        }
    }

    [Test]
    public async Task MainPackageRetainsExplicitAdvisoryAndSuppliesVerifier()
    {
        var feed = await PackagedProductFeed.GetAsync();
        using var workspace = PackageWorkspace.Create();
        workspace.WriteConsumer(feed.Version, PackagedProductFeed.MainPackageId);
        var restore = await BuildOkAsync(RestoreConsumerAsync(workspace, feed));

        var unsupportedCompiler = await RunDotNetAsync(
            workspace.ConsumerDirectory,
[
            "msbuild",
            workspace.ConsumerProject,
            "-t:_SharpProofValidateConfiguration",
            "-p:NETCoreSdkVersion=8.0.300",
            "--nologo"
]);
        Assert.That(
            unsupportedCompiler.ExitCode,
            Is.Not.Zero,
            unsupportedCompiler.Output);
        Assert.That(
            unsupportedCompiler.Output,
            Does.Contain("requires .NET SDK 8.0.400 or newer")
                .And.Contain("Roslyn 4.11 or newer"));
        var disabledOnUnsupportedCompiler = await RunDotNetAsync(
            workspace.ConsumerDirectory,
[
            "msbuild",
            workspace.ConsumerProject,
            "-t:_SharpProofValidateConfiguration",
            "-p:SharpProofProfile=off",
            "-p:NETCoreSdkVersion=8.0.300",
            "--nologo"
]);
        Assert.That(
            disabledOnUnsupportedCompiler.ExitCode,
            Is.Zero,
            disabledOnUnsupportedCompiler.Output);

        var runtimeContracts = await RunDotNetAsync(
            workspace.ConsumerDirectory,
[
            "msbuild",
            workspace.ConsumerProject,
            "-t:_SharpProofValidateConfiguration",
            "-p:DefineConstants=SHARPPROOF_CONTRACTS",
            "--nologo"
]);
        Assert.That(
            runtimeContracts.ExitCode,
            Is.Not.Zero,
            runtimeContracts.Output);
        Assert.That(
            runtimeContracts.Output,
            Does.Contain(
                "SHARPPROOF_CONTRACTS is reserved and unsupported in every SharpProof profile"));
        var disabledRuntimeContracts = await RunDotNetAsync(
            workspace.ConsumerDirectory,
[
            "msbuild",
            workspace.ConsumerProject,
            "-t:_SharpProofValidateConfiguration",
            "-p:SharpProofProfile=off",
            "-p:DefineConstants=SHARPPROOF_CONTRACTS",
            "--nologo"
]);
        Assert.That(
            disabledRuntimeContracts.ExitCode,
            Is.Not.Zero,
            disabledRuntimeContracts.Output);
        Assert.That(
            disabledRuntimeContracts.Output,
            Does.Contain(
                "SHARPPROOF_CONTRACTS is reserved and unsupported in every SharpProof profile"));

        var disabledItems = await BuildOkAsync(RunDotNetAsync(
            workspace.ConsumerDirectory,
[
            "msbuild",
            workspace.ConsumerProject,
            "-getItem:Analyzer",
            "-p:SharpProofProfile=off",
            "--nologo"
]));
        Assert.That(
            GetPackagedAnalyzerItems(disabledItems.Output),
            Is.Empty);
        var enabledItems = await BuildOkAsync(RunDotNetAsync(
            workspace.ConsumerDirectory,
[
            "msbuild",
            workspace.ConsumerProject,
            "-getItem:Analyzer",
            "--nologo"
]));
        Assert.That(
            enabledItems.Output,
            Does.Contain("SharpProof.Analyzer.dll")
                .And.Not.Contain("SharpProof.ContractForGenerator.dll"));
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

        var analyzerBuild = await BuildOkAsync(RunDotNetAsync(
            workspace.ConsumerDirectory,
[
            "build",
            workspace.ConsumerProject,
            "-c",
            "Release",
            "--no-restore",
            "--nologo",
            "/nodeReuse:false"
]));
        Assert.That(analyzerBuild.Output, Does.Contain("SP0045"));

        var explicitVerification = await RunDotNetAsync(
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
        Assert.That(explicitVerification.ExitCode, Is.Not.Zero, explicitVerification.Output);
        Assert.That(explicitVerification.Output, Does.Contain("SP0051"));
        Assert.That(File.Exists(workspace.ResultPath), Is.True, explicitVerification.Output);
        using (var manifest = JsonDocument.Parse(await File.ReadAllTextAsync(workspace.CompilerManifestPath)))
        using (var result = JsonDocument.Parse(await File.ReadAllTextAsync(workspace.ResultPath)))
        {
            string? allocationClaimId = null;
            foreach (var callable in manifest.RootElement.GetProperty("callables").EnumerateArray())
            {
                if (callable.GetProperty("callableId").GetString() == "M:Subject.Allocate~System.Object")
                {
                    allocationClaimId = callable.GetProperty("effectClaims")[0].GetProperty("claimId").GetString();
                }
            }
            Assert.That(allocationClaimId, Is.Not.Null.And.Not.Empty);
            JsonAssert.Equal(result.RootElement, "runStatus", "Complete");
            var foundRefutedAllocation = false;
            foreach (var claim in result.RootElement.GetProperty("claimResults").EnumerateArray())
            {
                if (claim.GetProperty("claimId").GetString() == allocationClaimId)
                {
                    JsonAssert.Equal(claim, "outcome", "Refuted");
                    foundRefutedAllocation = true;
                }
            }
            Assert.That(foundRefutedAllocation, Is.True);
        }

        workspace.WritePassingVerifierConsumer(feed.Version, PackagedProductFeed.MainPackageId);
        File.Delete(workspace.ResultPath);
        var strict = await RunDotNetAsync(
            workspace.ConsumerDirectory,
[
            "build",
            workspace.ConsumerProject,
            "-c",
            "Release",
            "--no-restore",
            "--nologo",
            "/nodeReuse:false",
            "-p:SharpProofProfile=strict"
]);
        Assert.That(strict.ExitCode, Is.Zero, strict.Output);
        Assert.That(File.Exists(workspace.ResultPath), Is.True, strict.Output);
    }

    [Test]
    [Platform("Linux")]
    public async Task NativeLinuxConsumerDecompressesPackagedBrotliZ3OnDemandAndCachesBySha256()
    {
        var feed = await PackagedProductFeed.GetAsync();
        using var workspace = PackageWorkspace.Create();
        using var nativeCache = new TempDirectory("sharpproof-native-br-cache-");
        workspace.WritePassingVerifierConsumer(feed.Version, PackagedProductFeed.MainPackageId);
        _ = await BuildOkAsync(RestoreConsumerAsync(workspace, feed));

        var startInfo = ProcessRunner.CreateStartInfo(
            workspace.ConsumerDirectory,
            "dotnet",
            [
                "build",
                workspace.ConsumerProject,
                "-c",
                "Release",
                "--no-restore",
                "--nologo",
                "/nodeReuse:false",
                "-p:SharpProofProfile=strict",
                "-p:SharpProofVerifyCacheEnabled=false"
            ]);
        startInfo.Environment.Remove("SHARPPROOF_CONTAINER");
        startInfo.Environment.Remove("SHARPPROOF_CONTAINER_CONTRACT");
        startInfo.Environment.Remove("SHARPPROOF_NATIVE_ROOT");
        startInfo.Environment["SHARPPROOF_NATIVE_CACHE_DIR"] = nativeCache.FullName;
        startInfo.Environment["SharedCompilationId"] = GetSharedCompilationServerId(workspace.ConsumerDirectory);

        var build = await ProcessRunner.RunCapturedAsync(startInfo, TestContext.CurrentContext.CancellationToken);
        Assert.That(build.ExitCode, Is.Zero, build.CombinedOutput);
        Assert.That(build.CombinedOutput, Does.Contain("SharpProof Proven"));

        using var catalog = JsonDocument.Parse(await File.ReadAllTextAsync(
            Path.Combine(TestRepository.FindRoot(), "eng", "container", "toolchain.json"),
            TestContext.CurrentContext.CancellationToken));
        var z3 = catalog.RootElement.GetProperty("z3");
        var expectedBytes = z3.GetProperty("libraryBytes").GetInt64();
        var expectedSha256 = z3.GetProperty("librarySha256").GetString()!;
        var cachedLibrary = Path.Combine(nativeCache.FullName, expectedSha256, "libz3.so");

        Assert.That(File.Exists(cachedLibrary), Is.True, "Expected on-demand Brotli extraction into SHA-256 cache.");
        Assert.That(new FileInfo(cachedLibrary).Length, Is.EqualTo(expectedBytes));
        var extractedWriteTime = File.GetLastWriteTimeUtc(cachedLibrary);

        // Second rebuild reuses the SHA-256-cached native binary without re-extracting.
        var rebuildInfo = ProcessRunner.CreateStartInfo(
            workspace.ConsumerDirectory,
            "dotnet",
            [
                "build",
                workspace.ConsumerProject,
                "-t:Rebuild",
                "-c",
                "Release",
                "--no-restore",
                "--nologo",
                "/nodeReuse:false",
                "-p:SharpProofProfile=strict",
                "-p:SharpProofVerifyCacheEnabled=false"
            ]);
        rebuildInfo.Environment.Remove("SHARPPROOF_CONTAINER");
        rebuildInfo.Environment.Remove("SHARPPROOF_CONTAINER_CONTRACT");
        rebuildInfo.Environment.Remove("SHARPPROOF_NATIVE_ROOT");
        rebuildInfo.Environment["SHARPPROOF_NATIVE_CACHE_DIR"] = nativeCache.FullName;
        rebuildInfo.Environment["SharedCompilationId"] = GetSharedCompilationServerId(workspace.ConsumerDirectory);

        var rebuild = await ProcessRunner.RunCapturedAsync(rebuildInfo, TestContext.CurrentContext.CancellationToken);
        Assert.That(rebuild.ExitCode, Is.Zero, rebuild.CombinedOutput);
        Assert.That(File.GetLastWriteTimeUtc(cachedLibrary), Is.EqualTo(extractedWriteTime));
    }
}
