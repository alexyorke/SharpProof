using Microsoft.Build.Utilities;
using NUnit.Framework;
using SharpProof.BuildTasks;
using SharpProof.Host;

namespace SharpProof.Package.Test;

[TestFixture]
[NonParallelizable]
public sealed class PublicationRuntimeProtectionTests
{
    [TestCase("managed")]
    [TestCase("native")]
    [TestCase("staging")]
    public async System.Threading.Tasks.Task CleanRejectsRuntimeCollisionsBeforeDeletingAnyPublication(string collision)
    {
        ArgumentNullException.ThrowIfNull(collision);

        using var fixture = new Fixture();
        await fixture.WriteFilesAsync();
        var protectedPath = collision == "managed" ? fixture.Worker : fixture.Native;
        var task = new ResetPublishedVerification
        {
            BuildEngine = fixture.Engine,
            ProjectDirectory = fixture.Root,
            RequestPath = "request.json",
            ResultPath = collision == "staging" ? "result.json" : protectedPath,
            ManifestPath = "manifest.json",
            WorkerPath = fixture.Worker,
            CompilerManifestStagingPath = collision == "staging" ? protectedPath : null,
        };

        Assert.That(task.Execute(), Is.False);
        Assert.That(await File.ReadAllTextAsync(protectedPath, TestContext.CurrentContext.CancellationToken), Is.EqualTo("runtime"));
        Assert.That(
            await File.ReadAllTextAsync(Path.Combine(fixture.Root, "request.json"), TestContext.CurrentContext.CancellationToken),
            Is.EqualTo("request")
        );
        Assert.That(
            await File.ReadAllTextAsync(Path.Combine(fixture.Root, "result.json"), TestContext.CurrentContext.CancellationToken),
            Is.EqualTo("result")
        );
    }

    [TestCase(false, false)]
    [TestCase(false, true)]
    [TestCase(true, false)]
    [TestCase(true, true)]
    public async System.Threading.Tasks.Task InvalidationProtectsManagedAndNativeCaptureAndResultPaths(bool capture, bool native)
    {
        using var fixture = new Fixture();
        await fixture.WriteFilesAsync();
        var task = fixture.Invalidation();
        var protectedPath = native ? fixture.Native : fixture.Worker;
        if (capture)
        {
            task.InvocationManifestPath = protectedPath;
        }
        else
        {
            task.ResultPath = protectedPath;
        }

        Assert.That(task.Execute(), Is.False);
        Assert.That(await File.ReadAllTextAsync(protectedPath, TestContext.CurrentContext.CancellationToken), Is.EqualTo("runtime"));
        Assert.That(
            await File.ReadAllTextAsync(Path.Combine(fixture.Root, "result.json"), TestContext.CurrentContext.CancellationToken),
            Is.EqualTo("result")
        );
    }

    [TestCase(false)]
    [TestCase(true)]
    public async System.Threading.Tasks.Task MissingStandaloneWorkerDoesNotClaimItsParentDirectory(bool clean)
    {
        using var fixture = new Fixture();
        await fixture.WriteFilesAsync();
        var worker = Path.Combine(fixture.Root, "missing-worker.dll");
        var invalidation = fixture.Invalidation();
        invalidation.WorkerPath = worker;
        var succeeded = clean
            ? new ResetPublishedVerification
            {
                BuildEngine = fixture.Engine,
                ProjectDirectory = fixture.Root,
                RequestPath = "request.json",
                ResultPath = "result.json",
                ManifestPath = "manifest.json",
                WorkerPath = worker,
            }.Execute()
            : invalidation.Execute();

        Assert.That(succeeded, Is.True);
        Assert.That(fixture.Engine.Errors, Is.Empty);
        Assert.That(File.Exists(Path.Combine(fixture.Root, "result.json")), Is.False);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async System.Threading.Tasks.Task MissingPackageWorkerStillProtectsNativePayloads(bool clean)
    {
        using var fixture = new Fixture();
        await fixture.WriteFilesAsync();
        File.Delete(fixture.Worker);
        var invalidation = fixture.Invalidation();
        invalidation.InvocationManifestPath = fixture.Native;
        var succeeded = clean
            ? new ResetPublishedVerification
            {
                BuildEngine = fixture.Engine,
                ProjectDirectory = fixture.Root,
                RequestPath = "request.json",
                ResultPath = fixture.Native,
                ManifestPath = "manifest.json",
                WorkerPath = fixture.Worker,
            }.Execute()
            : invalidation.Execute();

        Assert.That(succeeded, Is.False);
        Assert.That(fixture.Engine.Errors.Single().Message, Does.Contain("inside the worker runtime"));
        Assert.That(await File.ReadAllTextAsync(fixture.Native, TestContext.CurrentContext.CancellationToken), Is.EqualTo("runtime"));
        Assert.That(
            await File.ReadAllTextAsync(Path.Combine(fixture.Root, "request.json"), TestContext.CurrentContext.CancellationToken),
            Is.EqualTo("request")
        );
        Assert.That(
            await File.ReadAllTextAsync(Path.Combine(fixture.Root, "result.json"), TestContext.CurrentContext.CancellationToken),
            Is.EqualTo("result")
        );
    }

    [Test]
    public async System.Threading.Tasks.Task ExistingStandaloneWorkerStillProtectsItsParentDirectory()
    {
        using var fixture = new Fixture();
        await fixture.WriteFilesAsync();
        var worker = Path.Combine(fixture.Root, "standalone-worker.dll");
        await File.WriteAllTextAsync(worker, "runtime", TestContext.CurrentContext.CancellationToken);
        var task = fixture.Invalidation();
        task.WorkerPath = worker;

        Assert.That(task.Execute(), Is.False);
        Assert.That(fixture.Engine.Errors.Single().Message, Does.Contain("inside the worker runtime"));
        Assert.That(await File.ReadAllTextAsync(worker, TestContext.CurrentContext.CancellationToken), Is.EqualTo("runtime"));
        Assert.That(
            await File.ReadAllTextAsync(Path.Combine(fixture.Root, "result.json"), TestContext.CurrentContext.CancellationToken),
            Is.EqualTo("result")
        );
    }

    [TestCase("compiler")]
    [TestCase("source")]
    [TestCase("publication")]
    [TestCase("nonce")]
    [TestCase("receipt")]
    [TestCase("invocation")]
    public async System.Threading.Tasks.Task CaptureManifestAliasesAreRejectedBeforeInvalidation(string collision)
    {
        ArgumentNullException.ThrowIfNull(collision);

        using var fixture = new Fixture();
        await fixture.WriteFilesAsync();
        var task = fixture.Invalidation();
        task.CompilerCaptureRequestPath = "capture.request";
        task.CompilerCaptureNonce = Guid.NewGuid().ToString("N");
        task.InvocationRequestPath = "invocation-request.json";
        task.InvocationManifestPath = collision switch
        {
            "compiler" => "consumer.dll",
            "source" => "Subject.cs",
            "publication" => "manifest.json",
            "nonce" => "capture.request",
            "receipt" => "capture.request.completed",
            "invocation" => "invocation-request.json",
            _ => throw new ArgumentOutOfRangeException(nameof(collision)),
        };
        task.CompilerOutputPaths = [new TaskItem("consumer.dll")];
        task.CompilerInputPaths = [new TaskItem("Subject.cs")];
        var protectedPath = Path.Combine(fixture.Root, task.InvocationManifestPath);
        await File.WriteAllTextAsync(protectedPath, "protected", TestContext.CurrentContext.CancellationToken);

        Assert.That(task.Execute(), Is.False);
        Assert.That(await File.ReadAllTextAsync(protectedPath, TestContext.CurrentContext.CancellationToken), Is.EqualTo("protected"));
        Assert.That(
            await File.ReadAllTextAsync(Path.Combine(fixture.Root, "result.json"), TestContext.CurrentContext.CancellationToken),
            Is.EqualTo("result")
        );
    }

    [TestCase("Subject.cs")]
    [TestCase("Dependency.dll")]
    [Platform("Linux")]
    public async System.Threading.Tasks.Task CaptureManifestCannotReplaceTheTargetOfACompilerInputSymlink(string inputName)
    {
        ArgumentNullException.ThrowIfNull(inputName);

        using var fixture = new Fixture();
        await fixture.WriteFilesAsync();
        var target = Path.Combine(fixture.Root, "capture.json");
        var input = Path.Combine(fixture.Root, inputName);
        var original = new byte[] { 0, 1, 2, 127, 255 };
        await File.WriteAllBytesAsync(target, original, TestContext.CurrentContext.CancellationToken);
        File.CreateSymbolicLink(input, "capture.json");
        var task = fixture.Invalidation();
        task.CompilerInputPaths = [new TaskItem(inputName)];

        Assert.That(task.Execute(), Is.False);
        Assert.That(
            fixture.Engine.Errors.Single().Message,
            Is.EqualTo("SharpProof publication and capture paths must not alias compiler inputs.")
        );
        Assert.That(await File.ReadAllBytesAsync(target, TestContext.CurrentContext.CancellationToken), Is.EqualTo(original));
        Assert.That(await File.ReadAllBytesAsync(input, TestContext.CurrentContext.CancellationToken), Is.EqualTo(original));
        Assert.That(new FileInfo(input).LinkTarget, Is.EqualTo("capture.json"));
        Assert.That(
            await File.ReadAllTextAsync(Path.Combine(fixture.Root, "result.json"), TestContext.CurrentContext.CancellationToken),
            Is.EqualTo("result")
        );
    }

    [Test]
    [Platform("Linux")]
    public async System.Threading.Tasks.Task CaptureNonceReplacesLeafSymlinkWithoutChangingCompilerSource()
    {
        using var fixture = new Fixture();
        await fixture.WriteFilesAsync();
        var source = Path.Combine(fixture.Root, "Subject.cs");
        var capture = Path.Combine(fixture.Root, "capture.request");
        await File.WriteAllTextAsync(source, "public class Subject { }", TestContext.CurrentContext.CancellationToken);
        File.CreateSymbolicLink(capture, source);
        var task = fixture.Invalidation();
        task.CompilerCaptureRequestPath = capture;
        task.CompilerCaptureNonce = Guid.NewGuid().ToString("N");
        task.CompilerInputPaths = [new TaskItem(source)];

        Assert.That(task.Execute(), Is.True);
        Assert.That(
            await File.ReadAllTextAsync(source, TestContext.CurrentContext.CancellationToken),
            Is.EqualTo("public class Subject { }")
        );
        Assert.That(
            await File.ReadAllTextAsync(capture, TestContext.CurrentContext.CancellationToken),
            Is.EqualTo(task.CompilerCaptureNonce)
        );
        Assert.That(new FileInfo(capture).LinkTarget, Is.Null);
    }

    [Test]
    [Platform("Linux")]
    public async System.Threading.Tasks.Task FilesystemInvalidationDoesNotRequireAVerifierHostContract()
    {
        using var fixture = new Fixture();
        await fixture.WriteFilesAsync();
        var previousContainer = Environment.GetEnvironmentVariable("SHARPPROOF_CONTAINER");
        var previousContract = Environment.GetEnvironmentVariable("SHARPPROOF_CONTAINER_CONTRACT");
        try
        {
            Environment.SetEnvironmentVariable("SHARPPROOF_CONTAINER", "1");
            Environment.SetEnvironmentVariable("SHARPPROOF_CONTAINER_CONTRACT", Path.Combine(fixture.Root, "missing-contract.json"));
            Assert.That(fixture.Invalidation().Execute(), Is.True);
            Assert.That(File.Exists(Path.Combine(fixture.Root, "result.json")), Is.False);
        }
        finally
        {
            Environment.SetEnvironmentVariable("SHARPPROOF_CONTAINER", previousContainer);
            Environment.SetEnvironmentVariable("SHARPPROOF_CONTAINER_CONTRACT", previousContract);
        }
    }

    [TestCase(false, true)]
    [TestCase(true, false)]
    public void CaseInsensitivePublicationPoliciesShareContainmentAndLeaseIdentity(bool windows, bool macOs)
    {
        var comparison = PublicationPaths.PathComparison(windows, macOs);
        var root = Path.Combine(Path.GetTempPath(), "SharpProofRuntime");
        var first = Path.Combine(root, "Report.json");
        var alias = first.ToUpperInvariant();

        Assert.That(PublicationPaths.IsWithin(alias, root, comparison), Is.True);
        Assert.That(PublicationLease.LockFileName(alias, comparison), Is.EqualTo(PublicationLease.LockFileName(first, comparison)));
        Assert.That(PublicationPaths.IsWithin(root + "-other", root, comparison), Is.False);
    }

    [TestCase(false, false)]
    [TestCase(false, true)]
    [TestCase(true, false)]
    public void IsWithinNormalizesTrailingDirectorySeparators(bool windows, bool macOs)
    {
        var comparison = PublicationPaths.PathComparison(windows, macOs);
        var root = Path.TrimEndingDirectorySeparator(Path.Combine(Path.GetTempPath(), "SharpProofRuntime"));
        var withSeparator = root + Path.DirectorySeparatorChar;
        var child = Path.Combine(root, "Report.json");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(PublicationPaths.IsWithin(root, withSeparator, comparison), Is.True);
            Assert.That(PublicationPaths.IsWithin(withSeparator, root, comparison), Is.True);
            Assert.That(PublicationPaths.IsWithin(child, withSeparator, comparison), Is.True);
            Assert.That(PublicationPaths.IsWithin(root + "-other", withSeparator, comparison), Is.False);
            Assert.That(PublicationPaths.IsWithin(root + "-other", root, comparison), Is.False);
        }
    }

    private sealed class Fixture : IDisposable
    {
        private readonly TempDirectory directory = new("publication-runtime-protection-");
        internal string Root => directory.FullName;
        internal string Worker { get; }
        internal string Native { get; }
        internal BuildTaskTests.RecordingBuildEngine Engine { get; } = new();

        internal Fixture()
        {
            Worker = Path.Combine(Root, "tools", "net10", "SharpProof.Worker.dll");
            Native = Path.Combine(Root, "tools", "native", "linux-x64", "libz3.so");
            Directory.CreateDirectory(Path.GetDirectoryName(Worker)!);
            Directory.CreateDirectory(Path.GetDirectoryName(Native)!);
        }

        internal async System.Threading.Tasks.Task WriteFilesAsync()
        {
            var token = TestContext.CurrentContext.CancellationToken;
            await File.WriteAllTextAsync(Worker, "runtime", token);
            await File.WriteAllTextAsync(Native, "runtime", token);
            await File.WriteAllTextAsync(Path.Combine(Root, "request.json"), "request", token);
            await File.WriteAllTextAsync(Path.Combine(Root, "result.json"), "result", token);
        }

        internal InvalidatePublishedResult Invalidation()
        {
            return new()
            {
                BuildEngine = Engine,
                ProjectDirectory = Root,
                RequestPath = "request.json",
                ResultPath = "result.json",
                ManifestPath = "manifest.json",
                InvocationManifestPath = "capture.json",
                WorkerPath = Worker,
                LauncherPath = Worker,
                WorkerProtocolPath = Path.Combine(Root, "tools", "net10", "SharpProof.Worker.Protocol.dll"),
            };
        }

        public void Dispose()
        {
            directory.Dispose();
        }
    }
}
