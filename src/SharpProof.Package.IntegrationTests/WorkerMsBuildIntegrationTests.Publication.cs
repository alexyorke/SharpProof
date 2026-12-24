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
    public async Task VerifierLaunchPreservesPercentCharactersInPaths()
    {
        RequireContainerWorker();
        using var project = ConsumerProject.CreateWithPercentPath(
            IdentitySource, [("TargetFrameworks", "netstandard2.0")]);
        var requestPath = project.VerifyOutputPath(
            "netstandard2.0",
            "request.json");
        var resultPath = project.VerifyOutputPath(
            "netstandard2.0",
            "result.json");
        var manifestPath = project.VerifyOutputPath(
            "netstandard2.0",
            "compiler-manifest.json");

        var build = await project.BuildAsync(verify: true, []);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(build.ExitCode, Is.Zero, build.Output);
            Assert.That(File.Exists(requestPath), Is.True, build.Output);
            Assert.That(File.Exists(resultPath), Is.True, build.Output);
            Assert.That(File.Exists(manifestPath), Is.True, build.Output);
        }
    }

    [Test]
    public async Task LongLocalPublicationPathsWorkInTheContainer()
    {
        RequireContainerWorker();
        using var project = ConsumerProject.CreateConfigured(
            IdentitySource, [("TargetFrameworks", "netstandard2.0")]);
        var segment = new string('l', 48);
        var publicationDirectory = Path.Combine(
            project.Root,
            segment + "1",
            segment + "2",
            segment + "3",
            segment + "4",
            segment + "5");
        Directory.CreateDirectory(publicationDirectory);
        var configuredRequestPath = Path.Combine(
            publicationDirectory, "request.json");
        var configuredResultPath = Path.Combine(
            publicationDirectory, "result.json");
        var configuredManifestPath = Path.Combine(
            publicationDirectory, "manifest.json");
        var effectiveDirectory = Path.Combine(
            publicationDirectory, "netstandard2.0");
        var requestPath = Path.Combine(effectiveDirectory, "request.json");
        var resultPath = Path.Combine(effectiveDirectory, "result.json");
        var manifestPath = Path.Combine(effectiveDirectory, "manifest.json");
        var sarifPath = Path.Combine(publicationDirectory, "result.sarif");
        var effectiveSarifPath = Path.Combine(
            publicationDirectory,
            "netstandard2.0",
            Path.GetFileName(sarifPath));
        var cachePath = Path.Combine(publicationDirectory, "cache");
        Assert.That(resultPath.Length, Is.GreaterThan(260));

        var dotnet = await project.BuildAsync(
            verify: true, [("SharpProofVerifyRequestFile", configuredRequestPath), ("SharpProofVerifyResultFile", configuredResultPath), ("SharpProofCompilerManifestFile", configuredManifestPath), ("SharpProofVerifyCacheDirectory", cachePath), ("SharpProofVerifySarifFile", sarifPath)]);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(dotnet.ExitCode, Is.Zero, dotnet.Output);
            Assert.That(File.Exists(requestPath), Is.True);
            Assert.That(File.Exists(resultPath), Is.True);
            Assert.That(File.Exists(manifestPath), Is.True);
            Assert.That(File.Exists(effectiveSarifPath), Is.True);
        }
    }

    [Test]
    public async Task LongProjectDirectoryWorksInTheContainer()
    {
        RequireContainerWorker();
        using var project = ConsumerProject.CreateWithLongPath(IdentitySource);
        Assert.That(project.Root.Length, Is.GreaterThan(239));

        var restore = await project.RestoreAsync([]);
        var build = await project.BuildAsync(verify: true, []);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(restore.ExitCode, Is.Zero, restore.Output);
            Assert.That(build.ExitCode, Is.Zero, build.Output);
            Assert.That(
                File.Exists(project.VerifyOutputPath(
                    "netstandard2.0",
                    "result.json")),
                Is.True,
                build.Output);
        }
    }

    [Test]
    public async Task PublicationStagesAFullSetBeforeCommittingLongSarifBasename()
    {
        RequireContainerWorker();
        using var project = ConsumerProject.CreateConfigured(
            IdentitySource, [("TargetFrameworks", "netstandard2.0")]);
        var publicationDirectory = Directory.CreateDirectory(
            Path.Combine(project.Root, "long-basename-publication"));
        var configuredRequestPath = Path.Combine(
            publicationDirectory.FullName, "request.json");
        var configuredResultPath = Path.Combine(
            publicationDirectory.FullName, "result.json");
        var configuredManifestPath = Path.Combine(
            publicationDirectory.FullName, "compiler-manifest.json");
        var effectiveDirectory = Path.Combine(
            publicationDirectory.FullName, "netstandard2.0");
        var requestPath = Path.Combine(effectiveDirectory, "request.json");
        var resultPath = Path.Combine(effectiveDirectory, "result.json");
        var manifestPath = Path.Combine(
            effectiveDirectory, "compiler-manifest.json");
        var sarifPath = Path.Combine(
            publicationDirectory.FullName,
            new string('s', 220) + ".sarif");
        var effectiveSarifPath = Path.Combine(
            publicationDirectory.FullName,
            "netstandard2.0",
            Path.GetFileName(sarifPath));
        Assert.That(Path.GetFileName(sarifPath).Length, Is.EqualTo(226));

        var first = await project.BuildAsync(
            verify: true, [("SharpProofVerifyRequestFile", configuredRequestPath), ("SharpProofVerifyResultFile", configuredResultPath), ("SharpProofCompilerManifestFile", configuredManifestPath), ("SharpProofVerifySarifFile", sarifPath)]);
        var second = await project.BuildAsync(
            verify: true, [("SharpProofVerifyRequestFile", configuredRequestPath), ("SharpProofVerifyResultFile", configuredResultPath), ("SharpProofCompilerManifestFile", configuredManifestPath), ("SharpProofVerifySarifFile", sarifPath)]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(first.ExitCode, Is.Zero, first.Output);
            Assert.That(second.ExitCode, Is.Zero, second.Output);
            Assert.That(File.Exists(requestPath), Is.True, second.Output);
            Assert.That(File.Exists(resultPath), Is.True, second.Output);
            Assert.That(File.Exists(manifestPath), Is.True, second.Output);
            Assert.That(File.Exists(effectiveSarifPath), Is.True, second.Output);
        }

        var request = WorkerProtocolJson.DeserializeRequest(
            await File.ReadAllTextAsync(requestPath))!;
        var response = WorkerProtocolJson.DeserializeResponse(
            await File.ReadAllTextAsync(resultPath))!;
        await AssertPublicationBindingAsync(request, response);
    }

    [Test]
    public async Task VerificationPublishesCompilerManifestPerTargetFramework()
    {
        RequireContainerWorker();
        using var project = ConsumerProject.Create(IdentitySource);

        var build = await BuildOkAsync(project.BuildAsync(verify: true, []));
        Assert.That(File.Exists(project.CompilerManifestPath), Is.True);
        var manifest = await File.ReadAllTextAsync(project.CompilerManifestPath);
        var request = WorkerProtocolJson.DeserializeRequest(
            await File.ReadAllTextAsync(project.RequestPath))!;
        var response = WorkerProtocolJson.DeserializeResponse(
            await File.ReadAllTextAsync(project.ResultPath))!;
        await AssertPublicationBindingAsync(request, response);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                project.CompilerManifestPath,
                Does.Contain(
                    Path.Combine("Release", "net8.0", "SharpProof")));
            Assert.That(
                manifest,
                Does.Contain("\"schema\":\"SharpProof.CompilerManifest\""));
            Assert.That(request.CompilerManifest.Path,
                Does.Contain(Path.Combine("Release", "net8.0", "SharpProof")));
            Assert.That(response.ClaimResults, Has.Length.EqualTo(1));
            Assert.That(response.ClaimResults[0].Outcome,
                Is.EqualTo(WorkerClaimOutcome.Proven));
            Assert.That(manifest, Does.Not.Contain('\r'));
        }
    }

    // Regression: self-verifying SharpProof.Attributes, a netstandard2.0
    // library with XML docs and WarningsAsErrors=CS8019, ended
    // Failed (CompilationFailure) naming only CS8019. The compiler never fails
    // a build on an unused using, so verification must not either.
    [Test]
    public async Task NetStandardLibraryWithUnusedUsingUnderWarningsAsErrorsVerifies()
    {
        RequireContainerWorker();
        using var project = ConsumerProject.CreateConfigured(
            "using System.Text;" + Environment.NewLine + IdentitySource,
            [
                ("TargetFramework", "netstandard2.0"),
                ("GenerateDocumentationFile", "true"),
                ("NoWarn", "$(NoWarn);CS1591"),
                ("TreatWarningsAsErrors", "true"),
                ("WarningsAsErrors", "$(WarningsAsErrors);CS8019")
            ]);

        var build = await BuildOkAsync(project.BuildAsync(verify: true, []));
        var request = WorkerProtocolJson.DeserializeRequest(
            await File.ReadAllTextAsync(project.VerifyOutputPath("netstandard2.0", "request.json")))!;
        var response = WorkerProtocolJson.DeserializeResponse(
            await File.ReadAllTextAsync(project.VerifyOutputPath("netstandard2.0", "result.json")))!;
        await AssertPublicationBindingAsync(request, response);
        using var manifest = JsonDocument.Parse(await File.ReadAllTextAsync(request.CompilerManifest.Path));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(build.Output, Does.Not.Contain("CompilationFailure"));
            Assert.That(manifest.RootElement.GetProperty("compilerDiagnostics").GetArrayLength(), Is.Zero);
            Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));
            Assert.That(response.Errors, Is.Empty);
            Assert.That(response.ClaimResults.Single().Outcome, Is.EqualTo(WorkerClaimOutcome.Proven));
        }
    }

    [Test]
    public async Task WhitespaceCacheDirectoryUsesFrameworkScopedDefault()
    {
        RequireContainerWorker();
        using var project = ConsumerProject.Create(IdentitySource);
        var build = await BuildOkAsync(project.BuildAsync(
            verify: true, [("SharpProofVerifyCacheDirectory", " ")]));

        var request = WorkerProtocolJson.DeserializeRequest(
            await File.ReadAllTextAsync(project.RequestPath))!;
        Assert.That(
            request.Cache.Directory,
            Is.EqualTo(Path.Combine(
                Path.GetDirectoryName(project.RequestPath)!, "cache")));
    }

    [Test]
    public async Task MultiTargetVerificationPublishesOneBoundTriplePerFramework()
    {
        RequireContainerWorker();
        using var project = ConsumerProject.CreateConfigured(
            IdentitySource, [("TargetFrameworks", "net8.0;net9.0")]);

        var build = await BuildOkAsync(project.BuildParallelAsync(verify: true, []));
        foreach (var framework in ImmutableArray.Create("net8.0", "net9.0"))
        {
            var request = WorkerProtocolJson.DeserializeRequest(
                await File.ReadAllTextAsync(
                    project.VerifyOutputPath(framework, "request.json")))!;
            var response = WorkerProtocolJson.DeserializeResponse(
                await File.ReadAllTextAsync(
                    project.VerifyOutputPath(framework, "result.json")))!;
            _ = await AssertPublicationBindingAsync(
                request, response);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(
                    request.CompilerManifest.Path,
                    Is.EqualTo(Path.GetFullPath(
                        project.VerifyOutputPath(
                            framework, "compiler-manifest.json"))));
            }
        }
    }

    [Test]
    public async Task MultiTargetConfiguredPublicationTripleIsFrameworkScoped()
    {
        RequireContainerWorker();
        using var project = ConsumerProject.CreateConfigured(
            IdentitySource, [("TargetFrameworks", "net8.0;net9.0"), ("BuildInParallel", "false"), ("SharpProofVerifyRequestFile", "evidence/request.json"), ("SharpProofVerifyResultFile", "evidence/result.json"), ("SharpProofCompilerManifestFile", "evidence/compiler-manifest.json")]);

        var build = await BuildOkAsync(project.BuildAsync(verify: true, []));
        foreach (var framework in ImmutableArray.Create("net8.0", "net9.0"))
        {
            var directory = Path.Combine(project.Root, "evidence", framework);
            var requestPath = Path.Combine(directory, "request.json");
            var resultPath = Path.Combine(directory, "result.json");
            var manifestPath = Path.Combine(directory, "compiler-manifest.json");
            var request = WorkerProtocolJson.DeserializeRequest(
                await File.ReadAllTextAsync(requestPath))!;
            var response = WorkerProtocolJson.DeserializeResponse(
                await File.ReadAllTextAsync(resultPath))!;
            _ = await AssertPublicationBindingAsync(request, response);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(request.CompilerManifest.Path,
                    Is.EqualTo(Path.GetFullPath(manifestPath)));
                Assert.That(File.Exists(manifestPath), Is.True, build.Output);
            }
        }
    }

    [Test]
    public async Task MultiTargetConfiguredSarifIsFrameworkScoped()
    {
        RequireContainerWorker();
        using var project = ConsumerProject.CreateConfigured(
            IdentitySource, [("TargetFrameworks", "net8.0;net9.0"), ("SharpProofVerifySarifFile", "evidence/result.sarif")]);

        var build = await BuildOkAsync(project.BuildParallelAsync(verify: true, []));
        foreach (var framework in ImmutableArray.Create("net8.0", "net9.0"))
        {
            var sarif = Path.Combine(
                project.Root,
                "evidence",
                framework,
                "result.sarif");
            using (Assert.EnterMultipleScope())
            {
                Assert.That(File.Exists(sarif), Is.True, build.Output);
            }
        }
    }

    [Test]
    public async Task ThreeTargetAbsoluteSarifSurvivesSerialInitialAndParallelIncrementalAndCleanBuilds()
    {
        RequireContainerWorker();
        using var project = ConsumerProject.CreateConfigured(
            IdentitySource, [("TargetFrameworks", "net9.0;net8.0;netstandard2.0"), ("BuildInParallel", "false")]);
        var configured = Path.Combine(
            project.Root,
            "absolute-evidence",
            "verification.sarif");

        var first = await BuildOkAsync(project.BuildSerialAsync(
            verify: true, [("SharpProofVerifySarifFile", configured)]));
        AssertFrameworkScopedSarif(first.Output);
        // Keep one serial build to exercise the explicit BuildInParallel=false
        // contract. The incremental and clean builds verify the same
        // framework-scoped outputs through the normal parallel dispatch path,
        // avoiding three repeated analyzer passes on one scheduler lane.
        var incremental = await BuildOkAsync(project.BuildParallelAsync(
            verify: true, [("SharpProofVerifySarifFile", configured)]));
        AssertFrameworkScopedSarif(incremental.Output);

        var rebuilt = await project.RebuildParallelAsync(
            verify: true, [("SharpProofVerifySarifFile", configured)]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(rebuilt.ExitCode, Is.Zero, rebuilt.Output);
            Assert.That(
                File.Exists(Path.Combine(project.Root, "obj", "project.assets.json")),
                Is.True,
                "Rebuild must preserve and reuse the restored dependency graph.");
            Assert.That(rebuilt.Output,
                Does.Not.Contain("Determining projects to restore"));
        }
        AssertFrameworkScopedSarif(rebuilt.Output);

        void AssertFrameworkScopedSarif(string output)
        {
            System.ArgumentNullException.ThrowIfNull(output);
            var markerIdentities = ImmutableArray.CreateBuilder<string>();
            foreach (var framework in ImmutableArray.Create("net9.0", "net8.0", "netstandard2.0"))
            {
                var sarif = Path.Combine(
                    project.Root,
                    "absolute-evidence",
                    framework,
                    "verification.sarif");
                Assert.That(File.Exists(sarif), Is.True, output);
                using var document = JsonDocument.Parse(File.ReadAllText(sarif));
                Assert.That(document.RootElement.GetProperty("runs").GetArrayLength(), Is.EqualTo(1), sarif);
                markerIdentities.Add(sarif);
            }
            Assert.That(markerIdentities.ToImmutable(), Is.Unique);
        }
    }

    [Test]
    public async Task MissingCompilerManifestFailsBeforeWorkerLaunch()
    {
        RequireContainerWorker();
        using var project = ConsumerProject.Create(IdentitySource);
        var baseline = await BuildOkAsync(project.BuildAsync(verify: false, []));

        var build = await project.RunVerificationTargetAsync([]);

        Assert.That(build.ExitCode, Is.Not.Zero);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(build.Output, Does.Contain("SPB031"));
            Assert.That(
                build.Output,
                Does.Contain(
                    "required final compiler manifest"));
            Assert.That(File.Exists(project.RequestPath), Is.False);
            Assert.That(File.Exists(project.ResultPath), Is.False);
        }
    }

    [Test]
    public async Task PrepublicationFailuresInvalidatePriorStableResult()
    {
        RequireContainerWorker();
        using var project = ConsumerProject.Create(IdentitySource);
        var sarifPath = project.VerifyOutputPath(
            "net8.0", "stale-result.sarif");
        var baseline = await BuildOkAsync(project.BuildAsync(
            verify: true, [("SharpProofVerifySarifFile", sarifPath)]));
        var stableResult = (await File.ReadAllBytesAsync(project.ResultPath)).ToImmutableArray();

        await AssertInvalidatedAsync(
[            ("_SharpProofCompilerManifestPath",
                project.CompilerManifestPath + ".missing")]);
        await AssertInvalidatedAsync(
[            ("_SharpProofCompilerManifestPath",
                project.CompilerManifestPath + ".invocation"),             ("SharpProofLauncherPath",
                project.CompilerManifestPath + ".missing-launcher.dll")]);
        await AssertInvalidatedAsync(
[            ("_SharpProofCompilerManifestPath",
                project.CompilerManifestPath + ".invocation"),             ("SharpProofWorkerPath",
                project.CompilerManifestPath + ".missing-worker.dll")]);
        await AssertInvalidatedAsync(
[            ("_SharpProofCompilerManifestPath",
                project.CompilerManifestPath + ".invocation"),             ("SharpProofVerifyPolicy", "invalid")]);
        await AssertInvalidatedAsync(
[            ("_SharpProofCompilerManifestPath",
                project.CompilerManifestPath + ".invocation"),             ("SharpProofVerifyQueryRlimit", "0")]);

        async Task AssertInvalidatedAsync(
            ImmutableArray<(string Name, string Value)> properties)
        {
            if (properties.IsDefault)
            {
                throw new System.ArgumentException("Array must be initialized.", nameof(properties));
            }
            await File.WriteAllBytesAsync(project.ResultPath, stableResult.AsMemory());
            await File.WriteAllTextAsync(sarifPath, "stale");

            var propertyBuilder = properties.ToBuilder();
            propertyBuilder.Add(("SharpProofVerifySarifFile", sarifPath));
            var failure = await project.RunVerificationTargetAsync(propertyBuilder.ToImmutable());

            Assert.That(failure.ExitCode, Is.Not.Zero, failure.Output);
            Assert.That(
                File.Exists(project.ResultPath),
                Is.False,
                failure.Output);
            Assert.That(File.Exists(sarifPath), Is.False, failure.Output);
        }
    }

    [Test]
    public async Task PublicationRejectsCompilerOwnedOutputsBeforeMutation()
    {
        RequireContainerWorker();
        ImmutableArray<(string PublicationProperty, string OutputKind)> collisions =
        [
            ("SharpProofVerifyResultFile", "target"),
            ("SharpProofVerifyRequestFile", "intermediate"),
            ("SharpProofCompilerManifestFile", "documentation"),
            ("SharpProofVerifySarifFile", "debug-symbols"),
            ("SharpProofVerifyRequestFile", "reference-assembly"),
            ("SharpProofCompilerManifestFile", "generated-editorconfig")
        ];
        var collisionProjects = ImmutableArray.CreateBuilder<(
            (string PublicationProperty, string OutputKind) Collision,
            ConsumerProject Project,
            ImmutableArray<(string Name, string Value)> Properties)>(collisions.Length);
        try
        {
            foreach (var collision in collisions)
            {
                var project = ConsumerProject.Create(IdentitySource);
                var compilerOutput = project.CompilerOutputPath(
                    collision.OutputKind);
                var properties = ImmutableArray.CreateBuilder<(string Name, string Value)>();
                properties.Add((collision.PublicationProperty, compilerOutput));
                if (collision.OutputKind == "documentation")
                {
                    properties.Add(("DocumentationFile", compilerOutput));
                }

                collisionProjects.Add((
                    collision,
                    project,
                    properties.ToImmutable()));
            }

            // Every project and compiler-owned path is independent, so run the
            // negative builds together instead of serializing six full builds.
            var projects = collisionProjects.ToImmutable();
            var builds = (await Task.WhenAll(projects.Select(
                static item => item.Project.BuildAsync(
                    verify: true,
                    item.Properties)))).ToImmutableArray();
            for (var index = 0; index < projects.Length; index++)
            {
                var (collision, project, _) = projects[index];
                var compilerOutput = project.CompilerOutputPath(
                    collision.OutputKind);
                var build = builds[index];

                Assert.That(
                    build.ExitCode,
                    Is.Not.Zero,
                    $"{collision.PublicationProperty} -> " +
                    $"{collision.OutputKind}{Environment.NewLine}" +
                    build.Output);
                Assert.That(
                    build.Output,
                    Does.Contain("compiler-owned outputs"),
                    $"{collision.PublicationProperty} -> {collision.OutputKind}");
                Assert.That(
                    File.Exists(compilerOutput),
                    Is.False,
                    $"{collision.PublicationProperty} -> {collision.OutputKind}");
            }
        }
        finally
        {
            foreach (var (_, project, _) in collisionProjects)
            {
                project.Dispose();
            }
        }

        using var incremental = ConsumerProject.Create(IdentitySource);
        var baseline = await BuildOkAsync(incremental.BuildAsync(verify: true, []));
        var targetPath = incremental.CompilerOutputPath("target");
        var targetBytes = (await File.ReadAllBytesAsync(targetPath)).ToImmutableArray();

        var rejected = await incremental.BuildAsync(
            verify: true, [("SharpProofVerifyResultFile", targetPath)]);

        Assert.That(rejected.ExitCode, Is.Not.Zero, rejected.Output);
        Assert.That(
            await File.ReadAllBytesAsync(targetPath),
            Is.EqualTo(targetBytes));
    }

    [TestCase("intermediate-apphost")]
    [TestCase("final-apphost")]
    public async Task PublicationRejectsAppHostOutputsBeforeMutation(
        string outputKind)
    {
        System.ArgumentNullException.ThrowIfNull(outputKind);
        RequireContainerWorker();
        using var project = ConsumerProject.CreateConfigured(
            ExecutableIdentitySource, [("OutputType", "Exe"), ("UseAppHost", "true")]);
        var compilerOutput = project.CompilerOutputPath(outputKind);

        var build = await project.BuildAsync(
            verify: true, [("SharpProofVerifyResultFile", compilerOutput)]);

        Assert.That(build.ExitCode, Is.Not.Zero, build.Output);
        Assert.That(build.Output, Does.Contain("compiler-owned outputs"));
        Assert.That(File.Exists(compilerOutput), Is.False);
    }
}
