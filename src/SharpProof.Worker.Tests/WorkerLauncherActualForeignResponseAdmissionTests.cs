using System.Collections.Immutable;
using System.Text;
using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

internal sealed partial class WorkerTests
{
    [Test]
    public async Task PublicationRejectsActualOtherProjectNativeResponseBeforeStableWrites()
    {
        const string firstSource =
            "using SharpProof.Attributes; public static class FirstSubject { public static int Target(int value) { Contract.Ensures(Contract.Result<int>() == value); return value; } }";
        const string otherSource =
            "using SharpProof.Attributes; public static class OtherSubject { public static int Target(int value) { Contract.Ensures(Contract.Result<int>() == value); return value; } }";
        using var first = await TestProject.CreateAsync(firstSource);
        using var other = await TestProject.CreateAsync(otherSource);
        foreach (var project in ImmutableArray.Create(first, other))
        {
            var compilation = await project.CreateCompilationAsync();
            CompilationAssert.NoErrors(compilation);
            using var image = new MemoryStream();
            var emitted = compilation.Emit(image);
            Assert.That(emitted.Success, Is.True, string.Join("\n", emitted.Diagnostics));
        }
        var request = await first.CreateRequestAsync(cacheEnabled: false);
        var otherRequest = await other.CreateRequestAsync(cacheEnabled: false);
        var originalRequestJson = WorkerProtocolJson.SerializeRequest(request);
        var originalManifestPath = request.CompilerManifest.Path;
        var artifactBytes = (await File.ReadAllBytesAsync(originalManifestPath, TestContext.CurrentContext.CancellationToken)).ToImmutableArray();
        var snapshot = await WorkerInputSnapshot.LoadAsync(
            request,
            await WorkerCacheIdentity.GetCurrentAsync(TestContext.CurrentContext.CancellationToken),
            TestContext.CurrentContext.CancellationToken
        );
        using var firstWorker = SharpProofWorker.Create(request.Budgets);
        using var otherWorker = SharpProofWorker.Create(otherRequest.Budgets);
        var actual = await firstWorker.VerifyAsync(request, snapshot, TestContext.CurrentContext.CancellationToken);
        var foreign = await otherWorker.VerifyAsync(otherRequest, cancellationToken: TestContext.CurrentContext.CancellationToken);
        foreach (var response in ImmutableArray.Create(actual, foreign))
        {
            Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));
            Assert.That(response.FailureReason, Is.EqualTo(WorkerRunFailureReason.None));
            Assert.That(response.ClaimResults.Single().Outcome, Is.EqualTo(WorkerClaimOutcome.Proven));
            Assert.That(response.ClaimResults.Single().Reason, Is.EqualTo(WorkerClaimReason.None));
            Assert.That(WorkerProtocolJson.Validate(response).IsValid, Is.True);
        }

        Assert.That(foreign.InputHash, Is.Not.EqualTo(actual.InputHash));
        Assert.That(foreign.Manifest.Claims.Single().ClaimId, Is.Not.EqualTo(actual.Manifest.Claims.Single().ClaimId));

        var privateRequest = Path.Combine(first.DirectoryPath, "private-request.json");
        var privateResult = Path.Combine(first.DirectoryPath, "private-result.json");
        await File.WriteAllTextAsync(privateRequest, originalRequestJson, new UTF8Encoding(false), TestContext.CurrentContext.CancellationToken);
        var privateResultBytes = Encoding.UTF8.GetBytes(WorkerProtocolJson.SerializeCanonicalResponse(actual)).ToImmutableArray();
        await File.WriteAllBytesAsync(privateResult, privateResultBytes.AsMemory(), TestContext.CurrentContext.CancellationToken);
        var versions = await Launcher.Program.ExpectedVersionsAsync(TestContext.CurrentContext.CancellationToken);
        var positive = Arguments("accepted");
        await Launcher.Program.PublishOutputsAsync(
            positive,
            request,
            snapshot.CompilerManifest,
            artifactBytes,
            snapshot.InputHash,
            versions,
            actual,
            TestContext.CurrentContext.CancellationToken
        );

        Assert.That(await File.ReadAllBytesAsync(positive.PublishCompilerManifestPath!, TestContext.CurrentContext.CancellationToken), Is.EqualTo(artifactBytes));

        var published = WorkerProtocolJson.DeserializeResponse(await File.ReadAllTextAsync(positive.PublishResultPath!, TestContext.CurrentContext.CancellationToken))
            ?? throw new AssertionException("Matching actual response was not published.");
        var publishedRequest = WorkerProtocolJson.DeserializeRequest(await File.ReadAllTextAsync(positive.PublishRequestPath!, TestContext.CurrentContext.CancellationToken))
            ?? throw new AssertionException("Matching actual request was not published.");

        Assert.That(WorkerProtocolJson.SerializeRequest(request), Is.EqualTo(originalRequestJson));
        Assert.That(
            WorkerProtocolJson
                .ValidateForRequest(
                    published,
                    WorkerProtocolJson.ComputeRequestHash(publishedRequest),
                    snapshot.InputHash,
                    snapshot.CompilerManifest.Manifest,
                    publishedRequest,
                    versions
                )
                .IsValid,
            Is.True
        );

        var aliasing = Arguments("aliasing");

        Assert.That(
            Launcher.LauncherArguments.TryParse(
                [
                    "verify",
                    "--request",
                    aliasing.PublishRequestPath!,
                    "--result",
                    privateResult,
                    "--compiler-manifest",
                    originalManifestPath,
                    "--verify-policy",
                    "advisory",
                    "--assumption-policy",
                    "allow",
                    "--cache-enabled",
                    "false",
                    "--publish-request",
                    aliasing.PublishRequestPath!,
                    "--publish-result",
                    aliasing.PublishResultPath!,
                    "--publish-compiler-manifest",
                    aliasing.PublishCompilerManifestPath!,
                ],
                out var aliased
            ),
            Is.True
        );
        await Assert.ThatAsync(
            () =>
                Launcher.Program.PublishOutputsAsync(
                    aliased!,
                    request,
                    snapshot.CompilerManifest,
                    artifactBytes,
                    snapshot.InputHash,
                    versions,
                    actual,
                    TestContext.CurrentContext.CancellationToken
                ),
            Throws.TypeOf<ArgumentException>()
        );

        var negativeRequest = WorkerProtocolJson.DeserializeRequest(originalRequestJson)
            ?? throw new AssertionException("The original actual request did not deserialize.");
        var negative = Arguments("rejected");
        Func<Task> reject = () =>
            Launcher.Program.PublishOutputsAsync(
                negative,
                negativeRequest,
                snapshot.CompilerManifest,
                artifactBytes,
                snapshot.InputHash,
                versions,
                foreign,
                TestContext.CurrentContext.CancellationToken
            );

        await Assert.ThatAsync(reject, Throws.TypeOf<IOException>());
        Assert.That(File.Exists(negative.PublishRequestPath!), Is.False);
        Assert.That(File.Exists(negative.PublishResultPath!), Is.False);
        Assert.That(File.Exists(negative.PublishCompilerManifestPath!), Is.False);
        Assert.That(await File.ReadAllBytesAsync(originalManifestPath, TestContext.CurrentContext.CancellationToken), Is.EqualTo(artifactBytes));
        Assert.That(await File.ReadAllTextAsync(privateRequest, TestContext.CurrentContext.CancellationToken), Is.EqualTo(originalRequestJson));
        Assert.That(await File.ReadAllBytesAsync(privateResult, TestContext.CurrentContext.CancellationToken), Is.EqualTo(privateResultBytes));

        Launcher.LauncherArguments Arguments(string prefix)
        {
            ArgumentNullException.ThrowIfNull(prefix);
            Assert.That(
                Launcher.LauncherArguments.TryParse(
                    [
                        "verify",
                        "--request",
                        privateRequest,
                        "--result",
                        privateResult,
                        "--compiler-manifest",
                        originalManifestPath,
                        "--verify-policy",
                        "advisory",
                        "--assumption-policy",
                        "allow",
                        "--cache-enabled",
                        "false",
                        "--publish-request",
                        Path.Combine(first.DirectoryPath, prefix + "-request.json"),
                        "--publish-result",
                        Path.Combine(first.DirectoryPath, prefix + "-result.json"),
                        "--publish-compiler-manifest",
                        Path.Combine(first.DirectoryPath, prefix + "-manifest.json"),
                    ],
                    out var arguments
                ),
                Is.True
            );
            return arguments ?? throw new AssertionException("Owned publication arguments did not parse.");
        }
    }
}
