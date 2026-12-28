using System.Collections.Immutable;
using System.Reflection;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Package.Test;

[TestFixture]
public sealed class CompilerCaptureFreshnessControlTests
{
    private const string PureSource =
        "using SharpProof.Attributes; public static class Subject { public static int State; [EnforcePure] public static int Target() => 0; }";
    private const string ImpureSource =
        "using SharpProof.Attributes; public static class Subject { public static int State; [EnforcePure] public static int Target() { State++; return State; } }";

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
        System.ArgumentNullException.ThrowIfNull(disabledProperty);

        using var consumer = new Consumer(PureSource);
        var build = await consumer.BuildAsync([(disabledProperty, "false")]);

        Assert.That(build.Code, Is.Not.Zero, build.Output);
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
        System.ArgumentNullException.ThrowIfNull(disabledProperty);

        using var consumer = new Consumer(PureSource);
        var first = await consumer.BuildAsync([]);

        Assert.That(first.Code, Is.Zero, first.Output);
        Assert.That((await consumer.ResultAsync()).ClaimResults.Single().Outcome, Is.EqualTo(WorkerClaimOutcome.Proven));
        await File.WriteAllTextAsync(consumer.SourcePath, ImpureSource);
        var rejected = await consumer.BuildAsync([(disabledProperty, "false")]);

        Assert.That(rejected.Code, Is.Not.Zero, rejected.Output);
        Assert.That(rejected.Output, Does.Contain("fresh final compiler manifest"));
        Assert.That(File.Exists(consumer.ResultPath), Is.False);
        Assert.That(File.Exists(consumer.StagingPath), Is.False);

        // Source and the emitted intermediate assembly remain unchanged here.
        // The missing capture must force compilation and collection to resume.
        var recovered = await consumer.BuildAsync([]);

        Assert.That(recovered.Code, Is.Not.Zero, recovered.Output);
        Assert.That(File.Exists(consumer.StagingPath), Is.True);
        Assert.That((await consumer.ResultAsync()).ClaimResults.Single().Outcome, Is.EqualTo(WorkerClaimOutcome.Refuted));
    }

    [Test]
    public async Task UnchangedBuildReusesCaptureAndChangedEnabledBuildCollectsAgain()
    {
        using var consumer = new Consumer(PureSource);
        var first = await consumer.BuildAsync([]);

        Assert.That(first.Code, Is.Zero, first.Output);

        var firstCompletion = await File.ReadAllTextAsync(consumer.CompletionPath);
        var firstCapture = (await File.ReadAllBytesAsync(consumer.StagingPath)).ToImmutableArray();

        var unchanged = await consumer.BuildAsync([]);

        Assert.That(unchanged.Code, Is.Zero, unchanged.Output);
        Assert.That(await File.ReadAllTextAsync(consumer.CompletionPath), Is.EqualTo(firstCompletion));
        Assert.That(await File.ReadAllBytesAsync(consumer.StagingPath), Is.EqualTo(firstCapture));
        Assert.That((await consumer.ResultAsync()).Summary.CacheStatus, Is.EqualTo(WorkerCacheStatus.Hit));

        await File.WriteAllTextAsync(consumer.SourcePath, PureSource.Replace("=> 0", "=> 1", StringComparison.Ordinal));
        var changed = await consumer.BuildAsync([]);

        Assert.That(changed.Code, Is.Zero, changed.Output);
        Assert.That(await File.ReadAllTextAsync(consumer.CompletionPath), Is.Not.EqualTo(firstCompletion));
        Assert.That((await consumer.ResultAsync()).ClaimResults.Single().Outcome, Is.EqualTo(WorkerClaimOutcome.Proven));
    }

    [TestCase("SharpProofVerifyResultFile", "compiler-capture.request")]
    [TestCase("SharpProofCompilerManifestFile", "compiler-capture.request.completed")]
    public async Task PublicationCannotOverwriteCaptureSidecars(string property, string fileName)
    {
        System.ArgumentNullException.ThrowIfNull(fileName);
        System.ArgumentNullException.ThrowIfNull(property);

        using var consumer = new Consumer(PureSource);
        var first = await consumer.BuildAsync([]);

        Assert.That(first.Code, Is.Zero, first.Output);

        var sidecar = Path.Combine(Path.GetDirectoryName(consumer.ResultPath)!, fileName);
        var original = (await File.ReadAllBytesAsync(sidecar)).ToImmutableArray();
        var rejected = await consumer.BuildAsync([(property, sidecar)]);

        Assert.That(rejected.Code, Is.Not.Zero, rejected.Output);
        Assert.That(rejected.Output, Does.Contain("compiler-owned outputs"));
        Assert.That(await File.ReadAllBytesAsync(sidecar), Is.EqualTo(original));
    }

    [Test]
    public async Task FixedPublicationInvocationCannotReuseStaleCaptureAndPreservesCallerHook()
    {
        using var consumer = new Consumer(PureSource);
        var project = await File.ReadAllTextAsync(consumer.ProjectPath);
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
        await File.WriteAllTextAsync(consumer.ProjectPath, project);
        ImmutableArray<(string Name, string Value)> properties =
        [
            ("_SharpProofInvocationId", "0123456789abcdef0123456789abcdef"),
            ("_SharpProofCompilerCaptureNonce", "0123456789abcdef0123456789abcdef"),
            ("_SharpProofCompilerCaptureRequestPath", Path.Combine(consumer.Root, "redirected-request")),
            ("TargetsTriggeredByCompilation", "CallerCompilationHook"),
        ];
        var first = await consumer.BuildAsync(properties);

        Assert.That(first.Code, Is.Zero, first.Output);
        Assert.That(File.Exists(Path.Combine(consumer.Root, "caller-hook.txt")), Is.True);
        Assert.That(File.Exists(Path.Combine(consumer.Root, "redirected-request")), Is.False);
        await File.WriteAllTextAsync(consumer.SourcePath, ImpureSource);
        var rejected = await consumer.BuildAsync([.. properties, ("RunAnalyzersDuringBuild", "false")]);

        Assert.That(rejected.Code, Is.Not.Zero, rejected.Output);
        Assert.That(rejected.Output, Does.Contain("fresh final compiler manifest"));
        Assert.That(File.Exists(consumer.ResultPath), Is.False);
        Assert.That(File.Exists(consumer.StagingPath), Is.False);
    }

    [Test]
    public async Task RemovedCollectorCannotReusePriorCapture()
    {
        using var consumer = new Consumer(PureSource);
        var first = await consumer.BuildAsync([]);

        Assert.That(first.Code, Is.Zero, first.Output);

        var project = await File.ReadAllTextAsync(consumer.ProjectPath);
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
        await File.WriteAllTextAsync(consumer.ProjectPath, project);
        await File.WriteAllTextAsync(consumer.SourcePath, ImpureSource);
        var rejected = await consumer.BuildAsync([]);

        Assert.That(rejected.Code, Is.Not.Zero, rejected.Output);
        Assert.That(rejected.Output, Does.Contain("fresh final compiler manifest"));
        Assert.That(File.Exists(consumer.ResultPath), Is.False);
        Assert.That(File.Exists(consumer.StagingPath), Is.False);
    }

    [Test]
    public async Task CaptureManifestCannotOverwriteAResolvedReference()
    {
        using var consumer = new Consumer(PureSource.Replace("=> 0", "=> Dependency.Value - 1", StringComparison.Ordinal));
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

        var expected = (await File.ReadAllBytesAsync(dependencyPath)).ToImmutableArray();
        var project = await File.ReadAllTextAsync(consumer.ProjectPath);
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
        await File.WriteAllTextAsync(consumer.ProjectPath, project);
        var baseline = await consumer.BuildAsync([]);

        Assert.That(baseline.Code, Is.Zero, baseline.Output);

        var rejected = await consumer.BuildAsync([("_SharpProofCompilerManifestPath", dependencyPath)]);

        Assert.That(rejected.Code, Is.Not.Zero, rejected.Output);
        Assert.That(rejected.Output, Does.Contain("must not alias compiler inputs"));
        Assert.That(await File.ReadAllBytesAsync(dependencyPath), Is.EqualTo(expected));
    }

    private sealed class Consumer : IDisposable
    {
        private const BindingFlags Members = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
        private readonly Type _type = typeof(WorkerMsBuildIntegrationTests).GetNestedType("ConsumerProject", BindingFlags.NonPublic)!;
        private readonly IDisposable _project;

        internal Consumer(string source)
        {
            System.ArgumentNullException.ThrowIfNull(source);
            _project = (IDisposable)_type.GetMethod("Create", Members)!.Invoke(null, [source, false])!;
        }

        internal string Root => PathProperty("Root");
        internal string ProjectPath => PathProperty("ProjectPath");
        internal string SourcePath => Path.Combine(Root, "Subject.cs");
        internal string ResultPath => PathProperty("ResultPath");
        internal string StagingPath => Path.Combine(Path.GetDirectoryName(ResultPath)!, "compiler-manifest.staging.json");
        internal string CompletionPath => Path.Combine(Path.GetDirectoryName(ResultPath)!, "compiler-capture.request.completed");

        private string PathProperty(string name)
        {
            System.ArgumentNullException.ThrowIfNull(name);
            return (string)_type.GetProperty(name, Members)!.GetValue(_project)!;
        }

        internal async Task<(int Code, string Output)> BuildAsync(ImmutableArray<(string Name, string Value)> properties)
        {
            if (properties.IsDefault)
            {
                throw new System.ArgumentException("Array must be initialized.", nameof(properties));
            }
            var configuredBuilder = ImmutableArray.CreateBuilder<(string Name, string Value)>();
            configuredBuilder.Add(("SharpProofRunAnalyzersForPackageTests", "true"));
            configuredBuilder.AddRange(properties);
            var configured = configuredBuilder.ToImmutable();
            var task = (Task)_type.GetMethod("BuildAsync", Members)!.Invoke(_project, [true, configured])!;
            await task;
            var result = task.GetType().GetProperty("Result")!.GetValue(task)!;
            return (
                (int)result.GetType().GetProperty("ExitCode")!.GetValue(result)!,
                (string)result.GetType().GetProperty("Output")!.GetValue(result)!
            );
        }

        internal async Task<WorkerVerifyResponse> ResultAsync()
        {
            return WorkerProtocolJson.DeserializeResponse(await File.ReadAllTextAsync(ResultPath))!;
        }

        public void Dispose()
        {
            _project.Dispose();
        }
    }
}
