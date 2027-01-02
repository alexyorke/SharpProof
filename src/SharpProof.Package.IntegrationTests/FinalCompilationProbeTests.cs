using System.Collections.Immutable;
using System.Security;
using System.Text;
using System.Text.Json;
using NUnit.Framework;
using SharpProof.CompilerArtifact;
using SharpProof.CompilerProbe.TestAsset;
using SharpProof.Worker.Protocol;

namespace SharpProof.Package.Test;

[TestFixture]
[Parallelizable(ParallelScope.Children)]
public sealed class FinalCompilationProbeTests
{
    private const string NetStandardTargetFramework = "netstandard2.0";
    private const string NetTargetFramework = "net8.0";

    private static readonly TempDirectory s_suppressedBatchRoot = TempDirectory.CreateOwned(
        "SharpProof.FinalProbe",
        "suppressed-batch-",
        "Refusing to remove an unexpected suppressed probe batch directory."
    );
    private static readonly Lazy<Task<SuppressedBatchResult>> s_suppressedBatch = new(RunSuppressedBatchAsync);

    internal static void DisposeSharedPackageCache()
    {
        s_suppressedBatchRoot.Dispose();
        ProbeWorkspace.DisposeSharedPackageCache();
    }

    [Test]
    public async Task MultiTargetBuildWritesOneIsolatedFinalCompilationPerTargetFramework()
    {
        using var workspace = ProbeWorkspace.Create();
        await workspace.WriteConsumerAsync(targetFrameworks: NetStandardTargetFramework + ";" + NetTargetFramework, enableProbe: true);

        var build = await workspace.BuildAsync();

        Assert.That(build.ExitCode, Is.Zero, build.Output);

        var artifactPaths = workspace.GetArtifactPaths();

        Assert.That(artifactPaths, Has.Length.EqualTo(2));

        var artifactsBuilder = ImmutableDictionary.CreateBuilder<string, ProbeArtifact>(StringComparer.Ordinal);
        foreach (var artifactPath in artifactPaths)
        {
            var artifact = await ProbeArtifact.ReadAsync(artifactPath);
            if (artifactsBuilder.ContainsKey(artifact.TargetFramework))
            {
                throw new ArgumentException("An item with the same key has already been added. Key: " + artifact.TargetFramework);
            }
            artifactsBuilder.Add(artifact.TargetFramework, artifact);
        }

        var artifacts = artifactsBuilder.ToImmutable();

        Assert.That(artifacts.Keys, Is.EquivalentTo(ImmutableArray.Create(NetStandardTargetFramework, NetTargetFramework)));

        var netStandard = artifacts[NetStandardTargetFramework];
        var net = artifacts[NetTargetFramework];

        using (Assert.EnterMultipleScope())
        {
            Assert.That(netStandard.Options, Is.Not.Empty);
            Assert.That(net.Options, Is.Not.Empty);
            Assert.That(netStandard.Options, Is.Not.EqualTo(net.Options));
            Assert.That(netStandard.Options, Does.Not.Contain("NET8_0"));
            Assert.That(net.Options, Does.Not.Contain("NETSTANDARD2_0"));
            Assert.That(netStandard.PortableReferences, Is.Not.Empty);
            Assert.That(net.PortableReferences, Is.Not.Empty);
            Assert.That(netStandard.PortableReferences, Is.Not.EqualTo(net.PortableReferences));
            Assert.That(netStandard.FrameworkReferences, Has.None.Contains(NetTargetFramework));
            Assert.That(net.FrameworkReferences, Has.None.Contains(NetStandardTargetFramework));
            Assert.That(netStandard.SyntaxTrees, Has.Some.Contains(CompilerProbeContract.GlobalUsingsHintName));
            Assert.That(net.SyntaxTrees, Has.Some.Contains(CompilerProbeContract.GlobalUsingsHintName));
            Assert.That(netStandard.SyntaxTrees, Has.Some.Contains("Consumer.GlobalUsings.g.cs"));
            Assert.That(net.SyntaxTrees, Has.Some.Contains("Consumer.GlobalUsings.g.cs"));
            Assert.That(netStandard.SyntaxTrees, Has.None.Contains(NetTargetFramework));
            Assert.That(net.SyntaxTrees, Has.None.Contains(NetStandardTargetFramework));
            Assert.That(netStandard.AdditionalFiles, Has.Some.Contains(NetStandardTargetFramework));
            Assert.That(net.AdditionalFiles, Has.Some.Contains(NetTargetFramework));
            Assert.That(netStandard.AdditionalFiles, Has.None.Contains(NetTargetFramework));
            Assert.That(net.AdditionalFiles, Has.None.Contains(NetStandardTargetFramework));
        }
    }

    [Test]
    public async Task PackedCollectorCapturesAndVerifiesGeneratorOutput()
    {
        TestRepository.RequireCanonicalContainer();
        var feed = await PackagedProductFeed.GetAsync();
        using var workspace = ProbeWorkspace.Create();
        await workspace.WritePackedConsumerAsync(feed.Version);
        var handwrittenSource = (await File.ReadAllBytesAsync(workspace.SubjectPath, TestContext.CurrentContext.CancellationToken)).ToImmutableArray();

        var restore = await workspace.RestoreAsync(feed.Source);

        Assert.That(restore.ExitCode, Is.Zero, restore.Output);

        var first = await workspace.RebuildAsync();
        AssertPackedBuildOutcome(first);
        var firstOracle = await ProbeArtifact.ReadAsync(workspace.PackedProbeArtifactPath);
        var firstManifest = await CompilerManifestArtifact.ReadAsync(workspace.CompilerManifestPath);
        var firstCompilation = CompilerManifestArtifactJson.Deserialize(
            Encoding.UTF8.GetString(firstManifest.Bytes.AsSpan()),
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );
        var firstResponse = WorkerProtocolJson.DeserializeResponse(await File.ReadAllTextAsync(workspace.VerifyResultPath, TestContext.CurrentContext.CancellationToken))
            ?? throw new InvalidOperationException("The first worker response was not published.");

        Assert.That(firstOracle.SyntaxTreePaths, Has.Some.EndsWith(CompilerProbeContract.GlobalUsingsHintName));
        Assert.That(firstOracle.SyntaxTreePaths, Has.Some.EndsWith(CompilerProbeContract.ContractHintName));
        Assert.That(firstManifest.ClaimPaths, Has.Some.EndsWith(CompilerProbeContract.ContractHintName));

        var firstGeneratedChecksum = firstOracle.GetTreeChecksum(CompilerProbeContract.ContractHintName);
        var firstHandwrittenChecksum = firstOracle.GetTreeChecksum("Subject.cs");

        var noOp = await workspace.RebuildAsync();
        AssertPackedBuildOutcome(noOp);

        Assert.That(await File.ReadAllBytesAsync(workspace.CompilerManifestPath, TestContext.CurrentContext.CancellationToken), Is.EqualTo(firstManifest.Bytes));

        var noOpOracle = await ProbeArtifact.ReadAsync(workspace.PackedProbeArtifactPath);

        Assert.That(noOpOracle.GetTreeChecksum(CompilerProbeContract.ContractHintName), Is.EqualTo(firstGeneratedChecksum));

        var noOpResponse = WorkerProtocolJson.DeserializeResponse(await File.ReadAllTextAsync(workspace.VerifyResultPath, TestContext.CurrentContext.CancellationToken))!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(firstResponse.Summary.CacheStatus, Is.EqualTo(WorkerCacheStatus.Written));
            Assert.That(noOpResponse.InputHash, Is.EqualTo(firstResponse.InputHash));
            Assert.That(noOpResponse.Summary.CacheStatus, Is.EqualTo(WorkerCacheStatus.Hit));
            Assert.That(noOpResponse.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));
            Assert.That(noOpResponse.ClaimResults.Single().Outcome, Is.EqualTo(WorkerClaimOutcome.Proven));
        }

        await workspace.WriteProbeInputAsync("changed-generator-input");
        var changed = await workspace.RebuildAsync();
        AssertPackedBuildOutcome(changed);
        var changedOracle = await ProbeArtifact.ReadAsync(workspace.PackedProbeArtifactPath);
        var changedManifest = await CompilerManifestArtifact.ReadAsync(workspace.CompilerManifestPath);
        var changedCompilation = CompilerManifestArtifactJson.Deserialize(
            Encoding.UTF8.GetString(changedManifest.Bytes.AsSpan()),
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );

        using (Assert.EnterMultipleScope())
        {
            Assert.That(await File.ReadAllBytesAsync(workspace.SubjectPath, TestContext.CurrentContext.CancellationToken), Is.EqualTo(handwrittenSource));
            Assert.That(changedOracle.GetTreeChecksum("Subject.cs"), Is.EqualTo(firstHandwrittenChecksum));
            Assert.That(changedOracle.GetTreeChecksum(CompilerProbeContract.ContractHintName), Is.Not.EqualTo(firstGeneratedChecksum));
            Assert.That(changedManifest.ClaimPaths, Has.Some.EndsWith(CompilerProbeContract.ContractHintName));
            Assert.That(
                changedManifest.ArtifactSha256,
                Is.Not.EqualTo(firstManifest.ArtifactSha256),
                "The retained final-compilation snapshot includes changed generated source bytes."
            );
            Assert.That(
                JsonSerializer.Serialize(changedCompilation.Compilation.SyntaxTrees, WorkerProtocolJson.Options),
                Is.Not.EqualTo(JsonSerializer.Serialize(firstCompilation.Compilation.SyntaxTrees, WorkerProtocolJson.Options))
            );
            Assert.That(changedCompilation.Compilation.References, Is.Not.Empty);
            Assert.That(
                JsonSerializer.Serialize(changedCompilation.Manifest, WorkerProtocolJson.Options),
                Is.EqualTo(JsonSerializer.Serialize(firstCompilation.Manifest, WorkerProtocolJson.Options)),
                "Unrelated generated constants must preserve every callable and claim identity."
            );
            Assert.That(
                JsonSerializer.Serialize(changedCompilation.Callables, WorkerProtocolJson.Options),
                Is.EqualTo(JsonSerializer.Serialize(firstCompilation.Callables, WorkerProtocolJson.Options)),
                "Unrelated generated constants must preserve selected callable IR."
            );
            Assert.That(
                JsonSerializer.Serialize(changedCompilation.ReachableSource, WorkerProtocolJson.Options),
                Is.EqualTo(JsonSerializer.Serialize(firstCompilation.ReachableSource, WorkerProtocolJson.Options)),
                "Unrelated generated constants must preserve reachable source IR."
            );
        }

        var changedResponse = WorkerProtocolJson.DeserializeResponse(await File.ReadAllTextAsync(workspace.VerifyResultPath, TestContext.CurrentContext.CancellationToken))!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(changedResponse.InputHash, Is.Not.EqualTo(firstResponse.InputHash));
            Assert.That(changedResponse.Summary.CacheStatus, Is.EqualTo(WorkerCacheStatus.Written));
            Assert.That(firstResponse.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));
            Assert.That(changedResponse.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));
            Assert.That(firstResponse.ClaimResults.Single().Outcome, Is.EqualTo(WorkerClaimOutcome.Proven));
            Assert.That(changedResponse.ClaimResults.Single().Outcome, Is.EqualTo(WorkerClaimOutcome.Proven));
            Assert.That(changedResponse.ClaimResults.Single().ClaimId, Is.EqualTo(firstResponse.ClaimResults.Single().ClaimId));
            Assert.That(changedResponse.CallableResults, Is.Not.Empty);
            Assert.That(
                JsonSerializer.Serialize(changedResponse.CallableResults, WorkerProtocolJson.Options),
                Is.EqualTo(JsonSerializer.Serialize(firstResponse.CallableResults, WorkerProtocolJson.Options)),
                "All callable response identities and coverage must remain stable."
            );
        }

        var verification = await workspace.VerifyPackedArtifactAsync();
        var replayResponse = WorkerProtocolJson.DeserializeResponse(await File.ReadAllTextAsync(workspace.VerifyResultPath, TestContext.CurrentContext.CancellationToken))!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(verification.ExitCode, Is.Zero, verification.Output);
            Assert.That(verification.Output, Does.Contain("SharpProof Proven"));
            Assert.That(await File.ReadAllBytesAsync(workspace.CompilerManifestPath, TestContext.CurrentContext.CancellationToken), Is.EqualTo(changedManifest.Bytes));
            Assert.That(replayResponse.InputHash, Is.EqualTo(changedResponse.InputHash));
            Assert.That(replayResponse.Summary.CacheStatus, Is.EqualTo(WorkerCacheStatus.Hit));
            Assert.That(replayResponse.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));
            Assert.That(replayResponse.ClaimResults.Single().Outcome, Is.EqualTo(WorkerClaimOutcome.Proven));
            Assert.That(replayResponse.ClaimResults.Single().ClaimId, Is.EqualTo(changedResponse.ClaimResults.Single().ClaimId));
        }
    }

    [Test]
    public async Task PackedCollectorEmitsManifestBeforeUnsupportedHostRejection()
    {
        var feed = await PackagedProductFeed.GetAsync();
        using var workspace = ProbeWorkspace.Create();
        await workspace.WritePackedConsumerAsync(feed.Version);

        var restore = await workspace.RestoreAsync(feed.Source);

        Assert.That(restore.ExitCode, Is.Zero, restore.Output);

        var build = await workspace.RebuildAsync(forceUnsupportedWorkerHost: true);

        Assert.That(build.ExitCode, Is.Not.Zero, build.Output);
        Assert.That(build.Output, Does.Contain("SPB020: SharpProof verification is not supported on this build host"));
        _ = await ProbeArtifact.ReadAsync(workspace.PackedProbeArtifactPath);
        _ = await CompilerManifestArtifact.ReadAsync(workspace.InvocationCompilerManifestPath);
    }

    [Test]
    public async Task GeneratedRefutationTraversesArtifactReplayAndCache()
    {
        TestRepository.RequireCanonicalContainer();
        var feed = await PackagedProductFeed.GetAsync();
        using var workspace = ProbeWorkspace.Create();
        await workspace.WritePackedConsumerAsync(feed.Version);
        await workspace.WriteProbeInputAsync("refute:whole-pipeline");

        var restore = await workspace.RestoreAsync(feed.Source);

        Assert.That(restore.ExitCode, Is.Zero, restore.Output);

        var build = await workspace.RebuildAsync();

        Assert.That(build.ExitCode, Is.Not.Zero, build.Output);

        var firstResponse = WorkerProtocolJson.DeserializeResponse(await File.ReadAllTextAsync(workspace.VerifyResultPath, TestContext.CurrentContext.CancellationToken))!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(firstResponse.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));
            Assert.That(firstResponse.ClaimResults, Has.Length.EqualTo(1));
            Assert.That(firstResponse.ClaimResults[0].Outcome, Is.EqualTo(WorkerClaimOutcome.Refuted));
            Assert.That(firstResponse.ClaimResults[0].Model, Is.Not.Empty);
            Assert.That(firstResponse.Summary.CacheStatus, Is.EqualTo(WorkerCacheStatus.Written));
        }

        var second = await workspace.VerifyPackedArtifactAsync();

        Assert.That(second.ExitCode, Is.Not.Zero, second.Output);

        var secondResponse = WorkerProtocolJson.DeserializeResponse(await File.ReadAllTextAsync(workspace.VerifyResultPath, TestContext.CurrentContext.CancellationToken))!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                secondResponse.ClaimResults.Select(static result => (result.ClaimId, result.Outcome, result.Reason)),
                Is.EqualTo(firstResponse.ClaimResults.Select(static result => (result.ClaimId, result.Outcome, result.Reason)))
            );
            Assert.That(secondResponse.Summary.CacheStatus, Is.EqualTo(WorkerCacheStatus.Hit));
        }
    }

    [TestCase(ProbeSuppression.DesignTimeBuild)]
    [TestCase(ProbeSuppression.ProfileOff)]
    [TestCase(ProbeSuppression.MissingControl)]
    public async Task SuppressedCompilationDoesNotWriteAnArtifact(ProbeSuppression suppression)
    {
        var batch = await s_suppressedBatch.Value.WaitAsync(TestContext.CurrentContext.CancellationToken);
        var artifactDirectory = batch.ArtifactDirectories[suppression];

        Assert.That(batch.ExitCode, Is.Zero, batch.Output);
        Assert.That(
            Directory.Exists(artifactDirectory)
                ? Directory.GetFiles(artifactDirectory, "*.json", SearchOption.AllDirectories)
                : [],
            Is.Empty
        );
    }

    private sealed record SuppressedBatchResult(
        int ExitCode,
        string Output,
        ImmutableDictionary<ProbeSuppression, string> ArtifactDirectories
    );

    private static async Task<SuppressedBatchResult> RunSuppressedBatchAsync()
    {
        var batchDir = s_suppressedBatchRoot.FullName;
        var projectItems = new StringBuilder();
        var artifactDirectories = ImmutableDictionary.CreateBuilder<ProbeSuppression, string>();
        var suppressions = ImmutableArray.Create(
            ProbeSuppression.DesignTimeBuild,
            ProbeSuppression.ProfileOff,
            ProbeSuppression.MissingControl
        );

        foreach (var suppression in suppressions)
        {
            var caseDir = Directory.CreateDirectory(Path.Combine(batchDir, suppression.ToString())).FullName;
            File.Copy(Path.Combine(TestRepository.FindRoot(), "global.json"), Path.Combine(caseDir, "global.json"), overwrite: true);
            await ProbeWorkspace.WriteConsumerToDirectoryAsync(
                caseDir,
                targetFrameworks: NetTargetFramework,
                enableProbe: suppression != ProbeSuppression.MissingControl,
                profile: suppression == ProbeSuppression.ProfileOff ? "off" : "advisory",
                designTimeBuild: suppression == ProbeSuppression.DesignTimeBuild
            );
            var projectPath = Path.Combine(caseDir, "Consumer.csproj");
            projectItems.AppendLine($"    <BatchProject Include=\"{PackageTestXml.EscapeOrThrow(projectPath, "Failed to escape project path.")}\" />");
            artifactDirectories[suppression] = Path.Combine(caseDir, "probe");
        }

        var traversalPath = Path.Combine(batchDir, "SuppressedBatch.proj");
        var traversalXml = $"""
            <Project>
              <ItemGroup>
            {projectItems}  </ItemGroup>
              <Target Name="RestoreAndBuild">
                <MSBuild Projects="@(BatchProject)" Targets="Restore" BuildInParallel="true" StopOnFirstFailure="false" />
                <MSBuild Projects="@(BatchProject)" Targets="Build" Properties="Configuration=Release" BuildInParallel="true" StopOnFirstFailure="false" />
              </Target>
            </Project>
            """;
        await File.WriteAllTextAsync(traversalPath, traversalXml, new UTF8Encoding(false), TestContext.CurrentContext.CancellationToken);

        var startInfo = ProcessRunner.CreateStartInfo(batchDir, "dotnet", ["msbuild", traversalPath, "-m", "-t:RestoreAndBuild", "--nologo", "-v:minimal"]);
        var result = await ProcessRunner.RunCapturedAsync(startInfo, TestContext.CurrentContext.CancellationToken);
        return new SuppressedBatchResult(result.ExitCode, result.CombinedOutput, artifactDirectories.ToImmutable());
    }

    private static void AssertPackedBuildOutcome(ProcessResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        Assert.That(result.ExitCode, Is.Zero, result.Output);
    }

    public enum ProbeSuppression
    {
        DesignTimeBuild,
        ProfileOff,
        MissingControl,
    }

    private sealed class ProbeArtifact
    {
        private readonly ImmutableArray<SyntaxTreeRow> _syntaxTreeRows;

        private ProbeArtifact(
            string targetFramework,
            string options,
            ImmutableArray<string> syntaxTrees,
            ImmutableArray<SyntaxTreeRow> syntaxTreeRows,
            ImmutableArray<string> portableReferences,
            ImmutableArray<string> additionalFiles
        )
        {
            if (additionalFiles.IsDefault)
            {
                throw new ArgumentException("Array must be initialized.", nameof(additionalFiles));
            }
            if (portableReferences.IsDefault)
            {
                throw new ArgumentException("Array must be initialized.", nameof(portableReferences));
            }
            if (syntaxTreeRows.IsDefault)
            {
                throw new ArgumentException("Array must be initialized.", nameof(syntaxTreeRows));
            }
            if (syntaxTrees.IsDefault)
            {
                throw new ArgumentException("Array must be initialized.", nameof(syntaxTrees));
            }
            ArgumentNullException.ThrowIfNull(options);
            ArgumentNullException.ThrowIfNull(targetFramework);
            TargetFramework = targetFramework;
            Options = options;
            SyntaxTrees = syntaxTrees;
            _syntaxTreeRows = syntaxTreeRows;
            PortableReferences = portableReferences;
            AdditionalFiles = additionalFiles;
        }

        internal string TargetFramework { get; }
        internal string Options { get; }
        internal ImmutableArray<string> SyntaxTrees { get; }
        internal ImmutableArray<string> PortableReferences { get; }
        internal ImmutableArray<string> AdditionalFiles { get; }
        internal ImmutableArray<string> SyntaxTreePaths => [.. _syntaxTreeRows.Select(static tree => tree.Path)];
        internal ImmutableArray<string> FrameworkReferences =>
            [
                .. PortableReferences.Where(static reference =>
                    !reference.Contains("SharpProof.Attributes.dll", StringComparison.OrdinalIgnoreCase)
                ),
            ];

        internal static async Task<ProbeArtifact> ReadAsync(string path)
        {
            var text = await File.ReadAllTextAsync(path, TestContext.CurrentContext.CancellationToken);
            Assert.That(text, Does.Not.Contain('\r'), path);
            using var document = JsonDocument.Parse(text);
            var root = document.RootElement;
            Assert.That(root.GetProperty("schema").GetString(), Is.EqualTo(CompilerProbeContract.SchemaName), path);
            Assert.That(root.GetProperty("schemaVersion").GetInt32(), Is.EqualTo(CompilerProbeContract.SchemaVersion), path);
            var canonical = JsonSerializer.Serialize(root);
            Assert.That(text, Is.EqualTo(canonical).Or.EqualTo(canonical + "\n"), path);

            var artifactDirectory = Path.GetDirectoryName(path)
                ?? throw new InvalidDataException("The probe artifact has no parent directory.");
            var pathTargetFramework = Path.GetFileName(artifactDirectory);
            if (string.IsNullOrEmpty(pathTargetFramework))
            {
                throw new InvalidDataException("The probe artifact has no target-framework directory.");
            }

            _ = GetCanonicalRawRows(root, "consumedOptions", path);
            var targetFramework = root.GetProperty("consumedOptions")
                .EnumerateArray()
                .Single(option => option.GetProperty("key").GetString() == CompilerProbeContract.GlobalValueOptionKey)
                .GetProperty("value")
                .GetString();
            Assert.That(targetFramework, Is.EqualTo(pathTargetFramework).And.Not.Empty, path);
            var syntaxTreeRows = GetCanonicalSyntaxTrees(root, path);
            return new ProbeArtifact(
                targetFramework!,
                root.GetProperty("options").GetRawText(),
                [.. syntaxTreeRows.Select(static tree => tree.Raw)],
                syntaxTreeRows,
                GetCanonicalRawRows(root, "portableReferences", path),
                GetCanonicalRawRows(root, "additionalFiles", path)
            );
        }

        internal string GetTreeChecksum(string pathSuffix)
        {
            ArgumentNullException.ThrowIfNull(pathSuffix);
            var matches = _syntaxTreeRows
                .Where(tree => tree.Path.EndsWith(pathSuffix, StringComparison.OrdinalIgnoreCase))
                .ToImmutableArray();
            Assert.That(matches, Has.Length.EqualTo(1), "syntax tree suffix: " + pathSuffix);
            return matches[0].TextSha256;
        }

        private static ImmutableArray<SyntaxTreeRow> GetCanonicalSyntaxTrees(JsonElement root, string path)
        {
            if (root.ValueKind == System.Text.Json.JsonValueKind.Undefined)
            {
                throw new System.ArgumentException("Value must be initialized.", nameof(root));
            }

            ArgumentNullException.ThrowIfNull(path);
            var trees = root.GetProperty("syntaxTrees")
                .EnumerateArray()
                .Select(tree =>
                    (
                        (tree.ValueKind == System.Text.Json.JsonValueKind.Undefined)
                            ? throw new System.ArgumentException("Value must be initialized.", nameof(tree))
                            : (
                                new SyntaxTreeRow(
                                    tree.GetProperty("path").GetString() ?? "",
                                    tree.GetProperty("ordinal").GetInt32(),
                                    tree.GetProperty("textSha256").GetString() ?? string.Empty,
                                    tree.GetRawText()
                                )
                            )
                    )
                )
                .ToImmutableArray();
            Assert.That(
                trees.Select(static tree => (tree.Path, tree.Ordinal)),
                Is.EqualTo(
                    trees
                        .OrderBy(static tree => tree.Path, StringComparer.Ordinal)
                        .ThenBy(static tree => tree.Ordinal)
                        .Select(static tree => (tree.Path, tree.Ordinal))
                ),
                path + ": syntaxTrees"
            );
            Assert.That(
                trees.Select(static tree => tree.Raw).Distinct(StringComparer.Ordinal).Count(),
                Is.EqualTo(trees.Length),
                path + ": syntaxTrees"
            );
            return trees;
        }

        private static ImmutableArray<string> GetCanonicalRawRows(JsonElement root, string propertyName, string path)
        {
            if (root.ValueKind == System.Text.Json.JsonValueKind.Undefined)
            {
                throw new System.ArgumentException("Value must be initialized.", nameof(root));
            }

            ArgumentNullException.ThrowIfNull(path);
            ArgumentNullException.ThrowIfNull(propertyName);
            var rows = root.GetProperty(propertyName)
                .EnumerateArray()
                .Select(static row =>
                    (
                        (row.ValueKind == System.Text.Json.JsonValueKind.Undefined)
                            ? throw new System.ArgumentException("Value must be initialized.", nameof(row))
                            : (row.GetRawText())
                    )
                )
                .ToImmutableArray();
            Assert.That(rows, Is.Ordered.Using<string>(StringComparer.Ordinal), path + ": " + propertyName);
            Assert.That(rows.Distinct(StringComparer.Ordinal).Count(), Is.EqualTo(rows.Length), path + ": " + propertyName);
            return rows;
        }

        private sealed record SyntaxTreeRow(string Path, int Ordinal, string TextSha256, string Raw)
        {
            public string Path { get; init; } = Path ?? throw new System.ArgumentNullException(nameof(Path));
            public string TextSha256 { get; init; } = TextSha256 ?? throw new System.ArgumentNullException(nameof(TextSha256));
            public string Raw { get; init; } = Raw ?? throw new System.ArgumentNullException(nameof(Raw));
        }
    }

    private sealed record CompilerManifestArtifact(ImmutableArray<byte> Bytes, string ArtifactSha256, ImmutableArray<string> ClaimPaths)
    {
        internal static async Task<CompilerManifestArtifact> ReadAsync(string path)
        {
            ArgumentNullException.ThrowIfNull(path);
            Assert.That(File.Exists(path), Is.True, path);
            var bytes = (await File.ReadAllBytesAsync(path, TestContext.CurrentContext.CancellationToken)).ToImmutableArray();
            var text = Encoding.UTF8.GetString(bytes.AsSpan());
            Assert.That(text, Does.Not.Contain('\r'), path);
            using var document = JsonDocument.Parse(bytes.AsMemory());
            var root = document.RootElement;
            var compilationSha256 = WorkerProtocolJson.ComputeSha256(bytes);
            var claimPaths = root.GetProperty("manifest")
                .GetProperty("claims")
                .EnumerateArray()
                .Select(static claim =>
                    (
                        (claim.ValueKind == System.Text.Json.JsonValueKind.Undefined)
                            ? throw new System.ArgumentException("Value must be initialized.", nameof(claim))
                            : (claim.GetProperty("location").GetProperty("path").GetString() ?? string.Empty)
                    )
                )
                .ToImmutableArray();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(root.GetProperty("schema").GetString(), Is.EqualTo("SharpProof.CompilerManifest"), path);
                Assert.That(root.GetProperty("schemaVersion").GetInt32(), Is.EqualTo(CompilerManifestArtifactVersions.Current), path);
                Assert.That(compilationSha256, Does.Match("^[0-9a-f]{64}$"), path);
            }
            return new CompilerManifestArtifact(bytes, compilationSha256!, claimPaths);
        }

        public ImmutableArray<byte> Bytes { get; init; } =
            Bytes.IsDefault ? throw new System.ArgumentException("Array must be initialized.", nameof(Bytes)) : Bytes;
        public string ArtifactSha256 { get; init; } = ArtifactSha256 ?? throw new System.ArgumentNullException(nameof(ArtifactSha256));
        public ImmutableArray<string> ClaimPaths { get; init; } =
            ClaimPaths.IsDefault ? throw new System.ArgumentException("Array must be initialized.", nameof(ClaimPaths)) : ClaimPaths;
    }

    private sealed class ProbeWorkspace : IDisposable
    {
        private static readonly TempDirectory s_sharedPackageCache = TempDirectory.CreateOwned(
            "SharpProof.FinalProbe",
            "package-cache-",
            "Refusing to remove an unexpected shared package cache."
        );
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Lazy<Task<RestoreTemplate>>> s_restoreTemplates = new(
            StringComparer.Ordinal
        );
        private readonly TempDirectory _temporary;
        private readonly string _root;
        private string? _packedPackageVersion;

        private sealed record RestoreTemplate(
            TempDirectory Directory,
            string Root,
            string NuGetConfig,
            ImmutableArray<(string RelativePath, string Content, bool IsText)> ObjFiles
        ) : IDisposable
        {
            public void Dispose() => Directory.Dispose();
        }

        private ProbeWorkspace(TempDirectory temporary)
        {
            ArgumentNullException.ThrowIfNull(temporary);
            _temporary = temporary;
            _root = temporary.FullName;
            var root = _root;
            ProjectPath = Path.Combine(root, "Consumer.csproj");
            ArtifactDirectory = Path.Combine(root, "probe");
            PackageCache = s_sharedPackageCache.FullName;
            CompilerManifestPath = Path.Combine(root, "published", "compiler-manifest.json");
            InvocationCompilerManifestPath = Path.Combine(root, "invocation", "compiler-manifest.json");
            PackedProbeArtifactPath = Path.Combine(root, "probe", NetTargetFramework, "final-compilation.json");
            VerifyResultPath = Path.Combine(root, "published", "result.json");
            SubjectPath = Path.Combine(root, "Subject.cs");
        }

        internal string ProjectPath { get; }
        internal string ArtifactDirectory { get; }
        internal string PackageCache { get; }
        internal string CompilerManifestPath { get; }
        internal string InvocationCompilerManifestPath { get; }
        internal string PackedProbeArtifactPath { get; }
        internal string VerifyResultPath { get; }
        internal string SubjectPath { get; }

        internal static ProbeWorkspace Create()
        {
            var temporary = TempDirectory.CreateOwned(
                "SharpProof.FinalProbe",
                string.Empty,
                "Refusing to remove an unexpected final-probe workspace."
            );
            try
            {
                File.Copy(Path.Combine(TestRepository.FindRoot(), "global.json"), Path.Combine(temporary.FullName, "global.json"));
                return new ProbeWorkspace(temporary);
            }
            catch
            {
                temporary.Dispose();
                throw;
            }
        }

        internal static void DisposeSharedPackageCache()
        {
            foreach (var entry in s_restoreTemplates.Values)
            {
                if (entry.IsValueCreated && entry.Value.IsCompletedSuccessfully)
                {
                    entry.Value.Result.Dispose();
                }
            }
            s_restoreTemplates.Clear();
            s_sharedPackageCache.Dispose();
        }

        internal static async Task WriteConsumerToDirectoryAsync(
            string root,
            string targetFrameworks,
            bool enableProbe,
            string profile = "advisory",
            bool designTimeBuild = false
        )
        {
            ArgumentNullException.ThrowIfNull(root);
            ArgumentNullException.ThrowIfNull(profile);
            ArgumentNullException.ThrowIfNull(targetFrameworks);
            await WriteUtf8Async(
                Path.Combine(root, "Subject.cs"),
                """
                namespace ProbeConsumer;
                public static class Subject {
                    public static int Identity(int value) => value;
                }
                """
            );
            await WriteUtf8Async(Path.Combine(root, CompilerProbeContract.AdditionalFileName), "probe-input\n");
            await WriteUtf8Async(Path.Combine(root, "Consumer.csproj"), CreateProjectXml(targetFrameworks, enableProbe, profile, designTimeBuild));
        }

        internal Task WriteConsumerAsync(
            string targetFrameworks,
            bool enableProbe,
            string profile = "advisory",
            bool designTimeBuild = false
        )
        {
            return WriteConsumerToDirectoryAsync(_root, targetFrameworks, enableProbe, profile, designTimeBuild);
        }

        internal async Task WritePackedConsumerAsync(string packageVersion)
        {
            ArgumentNullException.ThrowIfNull(packageVersion);
            _packedPackageVersion = packageVersion;
            await WriteUtf8Async(
                SubjectPath,
                """
                namespace ProbeConsumer;
                public static class Subject {
                    public static int Identity(int value) => value;
                }
                """
            );
            await WriteProbeInputAsync("initial-generator-input");
            await WriteUtf8Async(ProjectPath, CreatePackedProjectXml(packageVersion));
        }

        internal async Task WriteProbeInputAsync(string value)
        {
            ArgumentNullException.ThrowIfNull(value);
            await WriteUtf8Async(Path.Combine(_root, CompilerProbeContract.AdditionalFileName), value + "\n");
        }

        internal Task<ProcessResult> BuildAsync()
        {
            return RunDotNetAsync(["build", ProjectPath, "-c", "Release", "--nologo"]);
        }

        internal Task<ProcessResult> RebuildAsync(bool forceUnsupportedWorkerHost = false)
        {
            var arguments = ImmutableArray.CreateBuilder<string>();
            arguments.AddRange(
                ImmutableArray.Create<string>("build", ProjectPath, "-t:Rebuild", "-c", "Release", "--no-restore", "--nologo")
            );
            if (forceUnsupportedWorkerHost)
            {
                arguments.Add("-p:_SharpProofVerifierHostSupported=false");
            }

            return RunDotNetAsync(arguments.ToImmutable());
        }

        internal Task<ProcessResult> VerifyPackedArtifactAsync()
        {
            var invocationId = Guid.NewGuid().ToString("N");
            var runDirectory = Path.Combine(_root, "verify-run");
            var publishDirectory = Path.Combine(_root, "published");
            Directory.CreateDirectory(runDirectory);
            var invocationManifestPath = Path.Combine(runDirectory, "compiler-manifest.json");
            File.Copy(CompilerManifestPath, invocationManifestPath, overwrite: true);
            return RunDotNetAsync([
                "msbuild",
                ProjectPath,
                "/t:_SharpProofVerifyCore",
                "/nologo",
                "-p:Configuration=Release",
                "-p:TargetFramework=" + NetTargetFramework,
                "-p:SharpProofVerify=true",
                "-p:_SharpProofCompilerManifestPath=" + invocationManifestPath,
                "-p:_SharpProofInvocationId=" + invocationId,
                "-p:SharpProofVerifyRequestFile=" + Path.Combine(publishDirectory, "request.json"),
                "-p:SharpProofVerifyResultFile=" + Path.Combine(publishDirectory, "result.json"),
                "-p:SharpProofCompilerManifestFile=" + CompilerManifestPath,
                "-p:SharpProofVerifyCacheDirectory=" + Path.Combine(publishDirectory, "cache"),
            ]);
        }

        internal async Task<ProcessResult> RestoreAsync(string packageSource)
        {
            ArgumentNullException.ThrowIfNull(packageSource);
            var nugetConfig = await IsolatedPackageFeedConfiguration.WriteAsync(_root, packageSource);
            if (_packedPackageVersion is null)
            {
                return await RunDotNetAsync([
                    "restore",
                    ProjectPath,
                    "--nologo",
                    "--configfile",
                    nugetConfig,
                    "--packages",
                    PackageCache,
                    "-p:NuGetAudit=false",
                ]);
            }

            var templateKey = $"{Path.GetFullPath(packageSource)}|{_packedPackageVersion}";
            var template = await s_restoreTemplates
                .GetOrAdd(templateKey, _ => new Lazy<Task<RestoreTemplate>>(() => CreateRestoreTemplateAsync(packageSource, _packedPackageVersion)))
                .Value.WaitAsync(TestContext.CurrentContext.CancellationToken);

            var templateRoot = template.Root;
            var templateRootJson = JsonEncodedText.Encode(templateRoot).Value;
            var targetRootJson = JsonEncodedText.Encode(_root).Value;
            var templateRootForward = templateRoot.Replace('\\', '/');
            var targetRootForward = _root.Replace('\\', '/');

            foreach (var (relativePath, content, isText) in template.ObjFiles)
            {
                var destination = Path.Combine(_root, relativePath);
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                if (isText)
                {
                    var rewritten = content
                        .Replace(templateRootJson, targetRootJson, StringComparison.Ordinal)
                        .Replace(templateRootForward, targetRootForward, StringComparison.Ordinal)
                        .Replace(templateRoot, _root, StringComparison.Ordinal);
                    await WriteUtf8Async(destination, rewritten);
                }
                else
                {
                    File.Copy(Path.Combine(templateRoot, relativePath), destination, overwrite: true);
                }
            }

            return new ProcessResult(0, string.Empty);
        }

        private static async Task<RestoreTemplate> CreateRestoreTemplateAsync(string packageSource, string packageVersion)
        {
            var directory = TempDirectory.CreateOwned(
                "SharpProof.FinalProbe",
                "restore-template-",
                "Refusing to remove an unexpected final-probe restore template."
            );
            try
            {
                var root = directory.FullName;
                File.Copy(Path.Combine(TestRepository.FindRoot(), "global.json"), Path.Combine(root, "global.json"));
                var projectPath = Path.Combine(root, "Consumer.csproj");
                await WriteUtf8Async(projectPath, CreatePackedProjectXml(root, packageVersion));
                await WriteUtf8Async(Path.Combine(root, "Subject.cs"), "public static class Subject { public static int Identity(int value) => value; }\n");
                await WriteUtf8Async(Path.Combine(root, CompilerProbeContract.AdditionalFileName), "template\n");
                var nugetConfig = await IsolatedPackageFeedConfiguration.WriteAsync(root, packageSource);
                var startInfo = ProcessRunner.CreateStartInfo(
                    root,
                    "dotnet",
                    [
                        "restore",
                        projectPath,
                        "--nologo",
                        "--configfile",
                        nugetConfig,
                        "--packages",
                        s_sharedPackageCache.FullName,
                        "-p:NuGetAudit=false",
                    ]
                );
                var restore = await ProcessRunner.RunCapturedAsync(startInfo, TestContext.CurrentContext.CancellationToken);
                if (restore.ExitCode != 0)
                {
                    throw new InvalidOperationException("Failed to create packed consumer restore template:\n" + restore.CombinedOutput);
                }

                var objDirectory = Path.Combine(root, "obj");
                var files = ImmutableArray.CreateBuilder<(string RelativePath, string Content, bool IsText)>();
                foreach (var file in Directory.GetFiles(objDirectory, "*", SearchOption.AllDirectories))
                {
                    var relativePath = Path.GetRelativePath(root, file);
                    var extension = Path.GetExtension(file);
                    var isText = extension is ".json" or ".props" or ".targets" or ".cache" or ".txt";
                    var content = isText ? await File.ReadAllTextAsync(file, TestContext.CurrentContext.CancellationToken) : string.Empty;
                    files.Add((relativePath, content, isText));
                }

                return new RestoreTemplate(directory, root, nugetConfig, files.ToImmutable());
            }
            catch
            {
                directory.Dispose();
                throw;
            }
        }

        private async Task<ProcessResult> RunDotNetAsync(IEnumerable<string> arguments)
        {
            ArgumentNullException.ThrowIfNull(arguments, nameof(arguments));
            var startInfo = ProcessRunner.CreateStartInfo(_root, "dotnet", arguments);

            var result = await ProcessRunner.RunCapturedAsync(startInfo, TestContext.CurrentContext.CancellationToken);
            return new ProcessResult(result.ExitCode, result.CombinedOutput);
        }

        internal ImmutableArray<string> GetArtifactPaths()
        {
            return Directory.Exists(ArtifactDirectory)
                ? Directory.GetFiles(ArtifactDirectory, "*.json", SearchOption.AllDirectories).ToImmutableArray()
                : [];
        }

        public void Dispose()
        {
            _temporary.Dispose();
        }

        private static string CreateProjectXml(string targetFrameworks, bool enableProbe, string profile, bool designTimeBuild)
        {
            ArgumentNullException.ThrowIfNull(profile);
            ArgumentNullException.ThrowIfNull(targetFrameworks);
            var targetFrameworkProperty = targetFrameworks.Contains(';', StringComparison.Ordinal) ? "TargetFrameworks" : "TargetFramework";
            var control = enableProbe ? "<EmitSharpProofProbe>true</EmitSharpProofProbe>" : "";
            var analyzerPath = Escape(ProductBuildOutputs.CompilerProbeAssemblyPath());
            var attributesPath = Escape(ProductBuildOutputs.AttributesAssemblyPath());
            var additionalFile = Escape(CompilerProbeContract.AdditionalFileName);
            var outputProperty = Escape(CompilerProbeContract.OutputPathPropertyName);
            var globalProperty = Escape(CompilerProbeContract.GlobalValuePropertyName);
            var metadataName = Escape(CompilerProbeContract.AdditionalFileMetadataName);
            return $"""
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <{targetFrameworkProperty}>{Escape(targetFrameworks)}</{targetFrameworkProperty}>
                    <AssemblyName>ProbeConsumer.$(TargetFramework)</AssemblyName>
                    <ImplicitUsings>enable</ImplicitUsings>
                    <LangVersion>12.0</LangVersion>
                    <Nullable>enable</Nullable>
                    <SharpProofProfile>{Escape(profile)}</SharpProofProfile>
                    <DesignTimeBuild>{(designTimeBuild ? "true" : "false")}</DesignTimeBuild>
                    {control}
                    <{outputProperty} Condition="'$(TargetFramework)' != '' And '$(EmitSharpProofProbe)' == 'true' And '$(DesignTimeBuild)' != 'true' And '$(SharpProofProfile)' != 'off'">$(MSBuildProjectDirectory)/probe/$(TargetFramework)/final-compilation.json</{outputProperty}>
                    <{globalProperty}>$(TargetFramework)</{globalProperty}>
                    <CheckForOverflowUnderflow Condition="'$(TargetFramework)' == '{NetTargetFramework}'">true</CheckForOverflowUnderflow>
                    <WarningsAsErrors>CS8032;CS8785</WarningsAsErrors>
                  </PropertyGroup>
                  <ItemGroup>
                    <CompilerVisibleProperty Include="{outputProperty}" />
                    <CompilerVisibleProperty Include="{globalProperty}" />
                    <CompilerVisibleItemMetadata Include="AdditionalFiles" MetadataName="{metadataName}" />
                    <AdditionalFiles Include="{additionalFile}">
                      <{metadataName}>$(TargetFramework)</{metadataName}>
                    </AdditionalFiles>
                    <Analyzer Include="{analyzerPath}"
                              Condition="'$({outputProperty})' != '' And '$(SharpProofProfile)' != 'off' And '$(DesignTimeBuild)' != 'true'" />
                    <Reference Include="SharpProof.Attributes">
                      <HintPath>{attributesPath}</HintPath>
                      <Private>false</Private>
                    </Reference>
                  </ItemGroup>
                </Project>
                """;
        }

        private string CreatePackedProjectXml(string packageVersion) => CreatePackedProjectXml(_root, packageVersion);

        private static string CreatePackedProjectXml(string root, string packageVersion)
        {
            ArgumentNullException.ThrowIfNull(packageVersion);
            var analyzerPath = Escape(ProductBuildOutputs.CompilerProbeAssemblyPath());
            var additionalFile = Escape(CompilerProbeContract.AdditionalFileName);
            var outputProperty = Escape(CompilerProbeContract.OutputPathPropertyName);
            var globalProperty = Escape(CompilerProbeContract.GlobalValuePropertyName);
            var metadataName = Escape(CompilerProbeContract.AdditionalFileMetadataName);
            var verifyResultPath = Path.Combine(root, "published", "result.json");
            var invocationCompilerManifestPath = Path.Combine(root, "invocation", "compiler-manifest.json");
            var packedProbeArtifactPath = Path.Combine(root, "probe", NetTargetFramework, "final-compilation.json");
            return $"""
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>{NetTargetFramework}</TargetFramework>
                    <AssemblyName>ProbeConsumer.$(TargetFramework)</AssemblyName>
                    <ImplicitUsings>enable</ImplicitUsings>
                    <LangVersion>12.0</LangVersion>
                    <Nullable>enable</Nullable>
                    <SharpProofProfile>advisory</SharpProofProfile>
                    <SharpProofVerify>true</SharpProofVerify>
                    <SharpProofVerifyRequestFile>{Escape(Path.Combine(root, "published", "request.json"))}</SharpProofVerifyRequestFile>
                    <SharpProofVerifyResultFile>{Escape(verifyResultPath)}</SharpProofVerifyResultFile>
                    <SharpProofCompilerManifestFile>{Escape(
                    Path.Combine(root, "published", "compiler-manifest.json")
                )}</SharpProofCompilerManifestFile>
                    <_SharpProofCompilerManifestPath>{Escape(invocationCompilerManifestPath)}</_SharpProofCompilerManifestPath>
                    <SharpProofVerifyCacheDirectory>{Escape(Path.Combine(root, "published", "cache"))}</SharpProofVerifyCacheDirectory>
                    <_SharpProofCompilationTargetFramework>$(TargetFramework)</_SharpProofCompilationTargetFramework>
                    <_SharpProofProjectDirectory>$(MSBuildProjectDirectory)</_SharpProofProjectDirectory>
                    <{outputProperty}>{Escape(packedProbeArtifactPath)}</{outputProperty}>
                    <{globalProperty}>$(TargetFramework)</{globalProperty}>
                    <WarningsAsErrors>AD0001;CS8032;CS8785</WarningsAsErrors>
                  </PropertyGroup>
                  <ItemGroup>
                    <PackageReference Include="SharpProof.Verifier"
                                      Version="{Escape(packageVersion)}" />
                    <Analyzer Include="{analyzerPath}" />
                    <AdditionalFiles Include="{additionalFile}">
                      <{metadataName}>packed-metadata</{metadataName}>
                    </AdditionalFiles>
                    <CompilerVisibleProperty Include="{outputProperty}" />
                    <CompilerVisibleProperty Include="{globalProperty}" />
                    <CompilerVisibleItemMetadata Include="AdditionalFiles"
                                                 MetadataName="{metadataName}" />
                  </ItemGroup>
                </Project>
                """;
        }

        private static string Escape(string value)
        {
            ArgumentNullException.ThrowIfNull(value);
            return PackageTestXml.EscapeOrThrow(value, "Failed to escape an MSBuild value.");
        }

        private static Task WriteUtf8Async(string path, string contents)
        {
            ArgumentNullException.ThrowIfNull(contents);
            ArgumentNullException.ThrowIfNull(path);
            return File.WriteAllTextAsync(path, contents, new UTF8Encoding(false), TestContext.CurrentContext.CancellationToken);
        }
    }

    private sealed record ProcessResult(int ExitCode, string Output)
    {
        public string Output { get; init; } = Output ?? throw new System.ArgumentNullException(nameof(Output));
    }
}
