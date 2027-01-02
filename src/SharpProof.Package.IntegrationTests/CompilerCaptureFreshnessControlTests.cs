using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using NUnit.Framework;
using SharpProof.Worker.Protocol;
using ConsumerProject = SharpProof.Package.Test.WorkerMsBuildIntegrationTests.ConsumerProject;

namespace SharpProof.Package.Test;

[TestFixture]
[Parallelizable(ParallelScope.Children)]
public sealed class CompilerCaptureFreshnessControlTests
{
    private const string PureSource =
        "using SharpProof.Attributes; public static class Subject { public static int State; [EnforcePure] public static int Target() => 0; }";
    private const string ImpureSource =
        "using SharpProof.Attributes; public static class Subject { public static int State; [EnforcePure] public static int Target() { State++; return State; } }";

    private static readonly Lazy<Task<ConsumerProject>> s_sharedSidecarConsumer = new(CreateBuiltSidecarConsumerAsync);
    private static readonly SemaphoreSlim s_sidecarLock = new(1, 1);

    private static async Task<ConsumerProject> CreateBuiltSidecarConsumerAsync()
    {
        var consumer = await ConsumerProject.CreateAsync(PureSource);
        try
        {
            var first = await consumer.BuildWithAnalyzersAsync([]);
            Assert.That(first.ExitCode, Is.Zero, first.Output);
            return consumer;
        }
        catch
        {
            consumer.Dispose();
            throw;
        }
    }

    [OneTimeTearDown]
    public void DisposeSharedConsumer()
    {
        if (s_sharedSidecarConsumer.IsValueCreated && s_sharedSidecarConsumer.Value.IsCompletedSuccessfully)
        {
            s_sharedSidecarConsumer.Value.Result.Dispose();
        }
    }

    [TestCase(null, false)]
    [TestCase("invalid", false)]
    [TestCase("0123456789abcdef0123456789abcdef", true)]
    public async Task CaptureRequestValidationPrecedesPublishedOutputMutation(string? nonce, bool valid)
    {
        using var directory = new TempDirectory("sharpproof-capture-task-");
        var result = Path.Combine(directory.FullName, "result.json");
        var capture = Path.Combine(directory.FullName, "capture.request");
        await File.WriteAllTextAsync(result, "prior result", TestContext.CurrentContext.CancellationToken);
        await File.WriteAllTextAsync(capture, "prior capture", TestContext.CurrentContext.CancellationToken);
        var engine = new BuildTaskTests.RecordingBuildEngine();
        var task = new SharpProof.BuildTasks.InvalidatePublishedResult
        {
            BuildEngine = engine,
            ProjectDirectory = directory.FullName,
            ResultPath = result,
            WorkerPath = "runtime/worker.dll",
            LauncherPath = "runtime/launcher.dll",
            WorkerProtocolPath = "runtime/protocol.dll",
            CompilerCaptureRequestPath = capture,
            CompilerCaptureNonce = nonce,
        };

        Assert.That(task.Execute(), Is.EqualTo(valid));
        Assert.That(
            await File.ReadAllTextAsync(capture, TestContext.CurrentContext.CancellationToken),
            Is.EqualTo(valid ? nonce : "prior capture")
        );
        Assert.That(File.Exists(result), Is.EqualTo(!valid));
        if (!valid)
        {
            Assert.That(await File.ReadAllTextAsync(result, TestContext.CurrentContext.CancellationToken), Is.EqualTo("prior result"));
            Assert.That(engine.Errors, Has.Length.EqualTo(1));
        }
    }

    [TestCase("RunAnalyzers")]
    [TestCase("RunAnalyzersDuringBuild")]
    public async Task FreshBuildRequiresExecutedCollector(string disabledProperty)
    {
        ArgumentNullException.ThrowIfNull(disabledProperty);

        using var consumer = await ConsumerProject.CreateAsync(PureSource);
        var build = await consumer.BuildWithAnalyzersAsync([(disabledProperty, "false")]);

        Assert.That(build.ExitCode, Is.Not.Zero, build.Output);
        Assert.That(build.Output, Does.Contain("SPB031"));
        Assert.That(File.Exists(consumer.ResultPath), Is.False);
        Assert.That(File.Exists(consumer.StagingPath), Is.False);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task CaptureSidecarRuntimeLinksRejectBeforeAnyMutation(bool completed)
    {
        using var directory = new TempDirectory("sharpproof-capture-link-");
        var runtime = Path.Combine(directory.FullName, "runtime");
        Directory.CreateDirectory(runtime);
        var worker = Path.Combine(runtime, "worker.dll");
        var companion = Path.Combine(runtime, "worker.deps.json");
        await File.WriteAllTextAsync(worker, "preserved worker", TestContext.CurrentContext.CancellationToken);
        await File.WriteAllTextAsync(companion, "preserved companion", TestContext.CurrentContext.CancellationToken);
        var result = Path.Combine(directory.FullName, "result.json");
        var capture = Path.Combine(directory.FullName, "capture.request");
        await File.WriteAllTextAsync(result, "prior result", TestContext.CurrentContext.CancellationToken);
        File.CreateSymbolicLink(completed ? capture + ".completed" : capture, companion);
        var engine = new BuildTaskTests.RecordingBuildEngine();
        var task = new SharpProof.BuildTasks.InvalidatePublishedResult
        {
            BuildEngine = engine,
            ProjectDirectory = directory.FullName,
            ResultPath = result,
            WorkerPath = worker,
            LauncherPath = worker,
            WorkerProtocolPath = companion,
            CompilerCaptureRequestPath = capture,
            CompilerCaptureNonce = "0123456789abcdef0123456789abcdef",
        };

        Assert.That(task.Execute(), Is.False);
        Assert.That(await File.ReadAllTextAsync(result, TestContext.CurrentContext.CancellationToken), Is.EqualTo("prior result"));
        Assert.That(
            await File.ReadAllTextAsync(companion, TestContext.CurrentContext.CancellationToken),
            Is.EqualTo("preserved companion")
        );
        Assert.That(await File.ReadAllTextAsync(worker, TestContext.CurrentContext.CancellationToken), Is.EqualTo("preserved worker"));
        Assert.That(engine.Errors, Has.Length.EqualTo(1));
    }

    [TestCase("RunAnalyzers")]
    [TestCase("RunAnalyzersDuringBuild")]
    public async Task ReenabledCollectorRecoversAfterRejectedChangedBuild(string disabledProperty)
    {
        ArgumentNullException.ThrowIfNull(disabledProperty);

        using var consumer = await ConsumerProject.CreateAsync(PureSource);
        var first = await consumer.BuildWithAnalyzersAsync([]);

        Assert.That(first.ExitCode, Is.Zero, first.Output);
        Assert.That((await consumer.ReadResultAsync()).ClaimResults.Single().Outcome, Is.EqualTo(WorkerClaimOutcome.Proven));
        await File.WriteAllTextAsync(consumer.SourcePath, ImpureSource, TestContext.CurrentContext.CancellationToken);
        var rejected = await consumer.BuildWithAnalyzersAsync([(disabledProperty, "false")]);

        Assert.That(rejected.ExitCode, Is.Not.Zero, rejected.Output);
        Assert.That(rejected.Output, Does.Contain("fresh final compiler manifest"));
        Assert.That(File.Exists(consumer.ResultPath), Is.False);
        Assert.That(File.Exists(consumer.StagingPath), Is.False);

        var recovered = await consumer.BuildWithAnalyzersAsync([]);

        Assert.That(recovered.ExitCode, Is.Not.Zero, recovered.Output);
        Assert.That(File.Exists(consumer.StagingPath), Is.True);
        Assert.That((await consumer.ReadResultAsync()).ClaimResults.Single().Outcome, Is.EqualTo(WorkerClaimOutcome.Refuted));
    }

    [Test]
    public async Task UnchangedBuildReusesCaptureAndChangedEnabledBuildCollectsAgain()
    {
        using var consumer = await ConsumerProject.CreateAsync(PureSource);
        var first = await consumer.BuildWithAnalyzersAsync([]);

        Assert.That(first.ExitCode, Is.Zero, first.Output);

        var firstCompletion = await File.ReadAllTextAsync(consumer.CompletionPath, TestContext.CurrentContext.CancellationToken);
        var firstCapture = (await File.ReadAllBytesAsync(consumer.StagingPath, TestContext.CurrentContext.CancellationToken)).ToImmutableArray();

        var unchanged = await consumer.BuildWithAnalyzersAsync([]);

        Assert.That(unchanged.ExitCode, Is.Zero, unchanged.Output);
        Assert.That(await File.ReadAllTextAsync(consumer.CompletionPath, TestContext.CurrentContext.CancellationToken), Is.EqualTo(firstCompletion));
        Assert.That(await File.ReadAllBytesAsync(consumer.StagingPath, TestContext.CurrentContext.CancellationToken), Is.EqualTo(firstCapture));
        Assert.That((await consumer.ReadResultAsync()).Summary.CacheStatus, Is.EqualTo(WorkerCacheStatus.Hit));

        await File.WriteAllTextAsync(consumer.SourcePath, PureSource.Replace("=> 0", "=> 1", StringComparison.Ordinal), TestContext.CurrentContext.CancellationToken);
        var changed = await consumer.BuildWithAnalyzersAsync([]);

        Assert.That(changed.ExitCode, Is.Zero, changed.Output);
        Assert.That(await File.ReadAllTextAsync(consumer.CompletionPath, TestContext.CurrentContext.CancellationToken), Is.Not.EqualTo(firstCompletion));
        Assert.That((await consumer.ReadResultAsync()).ClaimResults.Single().Outcome, Is.EqualTo(WorkerClaimOutcome.Proven));
    }

    [TestCase("SharpProofVerifyResultFile", "compiler-capture.request")]
    [TestCase("SharpProofCompilerManifestFile", "compiler-capture.request.completed")]
    public async Task PublicationCannotOverwriteCaptureSidecars(string property, string fileName)
    {
        ArgumentNullException.ThrowIfNull(fileName);
        ArgumentNullException.ThrowIfNull(property);

        var consumer = await s_sharedSidecarConsumer.Value.WaitAsync(TestContext.CurrentContext.CancellationToken);
        await s_sidecarLock.WaitAsync(TestContext.CurrentContext.CancellationToken);
        try
        {
            var sidecar = Path.Combine(Path.GetDirectoryName(consumer.ResultPath)!, fileName);
            var original = (await File.ReadAllBytesAsync(sidecar, TestContext.CurrentContext.CancellationToken)).ToImmutableArray();
            var rejected = await consumer.BuildWithAnalyzersAsync([(property, sidecar)]);

            Assert.That(rejected.ExitCode, Is.Not.Zero, rejected.Output);
            Assert.That(rejected.Output, Does.Contain("compiler-owned outputs"));
            Assert.That(await File.ReadAllBytesAsync(sidecar, TestContext.CurrentContext.CancellationToken), Is.EqualTo(original));
        }
        finally
        {
            s_sidecarLock.Release();
        }
    }

    [Test]
    public async Task FixedPublicationInvocationCannotReuseStaleCaptureAndPreservesCallerHook()
    {
        using var consumer = await ConsumerProject.CreateAsync(PureSource);
        var project = await File.ReadAllTextAsync(consumer.ProjectPath, TestContext.CurrentContext.CancellationToken);
        project = project.Replace(
            "</Project>",
            """
              <Target Name="CallerCompilationHook">
                <WriteLinesToFile File="$(MSBuildProjectDirectory)/caller-hook.txt" Lines="called" Overwrite="true" />
              </Target>
            </Project>
            """,
            StringComparison.Ordinal
        );
        await File.WriteAllTextAsync(consumer.ProjectPath, project, TestContext.CurrentContext.CancellationToken);
        ImmutableArray<(string Name, string Value)> properties =
        [
            ("_SharpProofInvocationId", "0123456789abcdef0123456789abcdef"),
            ("_SharpProofCompilerCaptureNonce", "0123456789abcdef0123456789abcdef"),
            ("_SharpProofCompilerCaptureRequestPath", Path.Combine(consumer.Root, "redirected-request")),
            ("TargetsTriggeredByCompilation", "CallerCompilationHook"),
        ];
        var first = await consumer.BuildWithAnalyzersAsync(properties);

        Assert.That(first.ExitCode, Is.Zero, first.Output);
        Assert.That(File.Exists(Path.Combine(consumer.Root, "caller-hook.txt")), Is.True);
        Assert.That(File.Exists(Path.Combine(consumer.Root, "redirected-request")), Is.False);
        await File.WriteAllTextAsync(consumer.SourcePath, ImpureSource, TestContext.CurrentContext.CancellationToken);
        var rejected = await consumer.BuildWithAnalyzersAsync([.. properties, ("RunAnalyzersDuringBuild", "false")]);

        Assert.That(rejected.ExitCode, Is.Not.Zero, rejected.Output);
        Assert.That(rejected.Output, Does.Contain("fresh final compiler manifest"));
        Assert.That(File.Exists(consumer.ResultPath), Is.False);
        Assert.That(File.Exists(consumer.StagingPath), Is.False);
    }

    [Test]
    public async Task RemovedCollectorCannotReusePriorCapture()
    {
        using var consumer = await ConsumerProject.CreateAsync(PureSource);
        var first = await consumer.BuildWithAnalyzersAsync([]);

        Assert.That(first.ExitCode, Is.Zero, first.Output);

        var project = await File.ReadAllTextAsync(consumer.ProjectPath, TestContext.CurrentContext.CancellationToken);
        project = project.Replace(
            "</Project>",
            """
              <Target Name="RemoveCollectorForFreshnessControl" BeforeTargets="CoreCompile">
                <ItemGroup><Analyzer Remove="$(_SharpProofCompilerCollectorPath)" /></ItemGroup>
              </Target>
            </Project>
            """,
            StringComparison.Ordinal
        );
        await File.WriteAllTextAsync(consumer.ProjectPath, project, TestContext.CurrentContext.CancellationToken);
        await File.WriteAllTextAsync(consumer.SourcePath, ImpureSource, TestContext.CurrentContext.CancellationToken);
        var rejected = await consumer.BuildWithAnalyzersAsync([]);

        Assert.That(rejected.ExitCode, Is.Not.Zero, rejected.Output);
        Assert.That(rejected.Output, Does.Contain("fresh final compiler manifest"));
        Assert.That(File.Exists(consumer.ResultPath), Is.False);
        Assert.That(File.Exists(consumer.StagingPath), Is.False);
    }

    [Test]
    public async Task CaptureManifestCannotOverwriteAResolvedReference()
    {
        using var consumer = await ConsumerProject.CreateAsync(PureSource.Replace("=> 0", "=> Dependency.Value - 1", StringComparison.Ordinal));
        var dependencyPath = Path.Combine(consumer.Root, "lib", "Dependency.dll");
        Directory.CreateDirectory(Path.GetDirectoryName(dependencyPath)!);
        var dependency = CSharpCompilation.Create(
            "Dependency",
            [CSharpSyntaxTree.ParseText("public static class Dependency { public const int Value = 1; }")],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        var emitted = dependency.Emit(dependencyPath);

        Assert.That(emitted.Success, Is.True, string.Join("\n", emitted.Diagnostics));

        var expected = (await File.ReadAllBytesAsync(dependencyPath, TestContext.CurrentContext.CancellationToken)).ToImmutableArray();
        var project = await File.ReadAllTextAsync(consumer.ProjectPath, TestContext.CurrentContext.CancellationToken);
        project = project.Replace(
            "</Project>",
            """
              <ItemGroup>
                <Reference Include="Dependency"><HintPath>lib/Dependency.dll</HintPath></Reference>
              </ItemGroup>
            </Project>
            """,
            StringComparison.Ordinal
        );
        await File.WriteAllTextAsync(consumer.ProjectPath, project, TestContext.CurrentContext.CancellationToken);
        var baseline = await consumer.BuildWithAnalyzersAsync([]);

        Assert.That(baseline.ExitCode, Is.Zero, baseline.Output);

        var rejected = await consumer.BuildWithAnalyzersAsync([("_SharpProofCompilerManifestPath", dependencyPath)]);

        Assert.That(rejected.ExitCode, Is.Not.Zero, rejected.Output);
        Assert.That(rejected.Output, Does.Contain("must not alias compiler inputs"));
        Assert.That(await File.ReadAllBytesAsync(dependencyPath, TestContext.CurrentContext.CancellationToken), Is.EqualTo(expected));
    }
}
