using System.Collections.Immutable;
using NUnit.Framework;
using SharpProof.Host;

namespace SharpProof.Worker.Test;

internal sealed partial class WorkerTests
{
    [Test]
    [NonParallelizable]
    public async Task CanonicalDirectoryAliasCannotPublishOverActualPrivateRequest()
    {
        using var project = await TestProject.CreateAsync(TautologySource);
        var compilation = await project.CreateCompilationAsync();
        CompilationAssert.NoErrors(compilation);
        using var image = new MemoryStream();
        var emitted = compilation.Emit(image);

        Assert.That(emitted.Success, Is.True, string.Join("\n", emitted.Diagnostics));

        var sourceRequest = await project.CreateRequestAsync(cacheEnabled: false);
        var privateDirectory = Path.Combine(project.DirectoryPath, "private-inputs");
        var aliasDirectory = Path.Combine(project.DirectoryPath, "private-alias");
        Directory.CreateDirectory(privateDirectory);
        Directory.CreateSymbolicLink(aliasDirectory, privateDirectory);
        try
        {
            var privateRequest = Path.Combine(privateDirectory, "request.json");
            var privateResult = Path.Combine(privateDirectory, "result.json");
            var aliasRequest = Path.Combine(aliasDirectory, "request.json");
            var publishedResult = Path.Combine(project.DirectoryPath, "published-result.json");
            var publishedManifest = Path.Combine(project.DirectoryPath, "published-manifest.json");
            var originalManifest = (await File.ReadAllBytesAsync(sourceRequest.CompilerManifest.Path, TestContext.CurrentContext.CancellationToken)).ToImmutableArray();
            Assert.That(Path.GetFullPath(aliasRequest), Is.Not.EqualTo(Path.GetFullPath(privateRequest)));
            Assert.That(PublicationLease.CanonicalMember(aliasRequest), Is.EqualTo(PublicationLease.CanonicalMember(privateRequest)));
            var originalError = Console.Error;
            using var diagnostic = new StringWriter();
            int exitCode;
            try
            {
                Console.SetError(diagnostic);
                exitCode = await Launcher.Program.RunMain(
                    [
                        "verify",
                        "--worker",
                        typeof(SharpProofWorker).Assembly.Location,
                        "--request",
                        privateRequest,
                        "--result",
                        privateResult,
                        "--compiler-manifest",
                        sourceRequest.CompilerManifest.Path,
                        "--verify-policy",
                        "advisory",
                        "--assumption-policy",
                        "allow",
                        "--cache-enabled",
                        "false",
                        "--publish-request",
                        aliasRequest,
                        "--publish-result",
                        publishedResult,
                        "--publish-compiler-manifest",
                        publishedManifest,
                    ],
                    verify: null,
                    validatePreflight: null,
                    cancellationToken: TestContext.CurrentContext.CancellationToken
                );
            }
            finally
            {
                Console.SetError(originalError);
            }
            Assert.That(exitCode, Is.EqualTo(2));
            Assert.That(diagnostic.ToString(), Does.Contain("SharpProof I/O paths must be distinct."));
            Assert.That(await File.ReadAllBytesAsync(sourceRequest.CompilerManifest.Path, TestContext.CurrentContext.CancellationToken), Is.EqualTo(originalManifest));
            Assert.That(File.Exists(privateRequest), Is.False);
            Assert.That(File.Exists(privateResult), Is.False);
            Assert.That(File.Exists(publishedResult), Is.False);
            Assert.That(File.Exists(publishedManifest), Is.False);
        }
        finally
        {
            Directory.Delete(aliasDirectory);
        }
    }

    [Test]
    [NonParallelizable]
    public async Task ChainedDirectoryAliasCannotPublishOverActualPrivateRequest()
    {
        using var project = await TestProject.CreateAsync(TautologySource);
        var compilation = await project.CreateCompilationAsync();
        CompilationAssert.NoErrors(compilation);
        using var image = new MemoryStream();
        var emitted = compilation.Emit(image);

        Assert.That(emitted.Success, Is.True, string.Join("\n", emitted.Diagnostics));

        var sourceRequest = await project.CreateRequestAsync(cacheEnabled: false);
        var realRoot = Path.Combine(project.DirectoryPath, "real-root");
        var privateDirectory = Path.Combine(realRoot, "private-inputs");
        var firstAlias = Path.Combine(project.DirectoryPath, "first-alias");
        var chainedAlias = Path.Combine(project.DirectoryPath, "chained-alias");
        Directory.CreateDirectory(privateDirectory);
        Directory.CreateSymbolicLink(firstAlias, realRoot);
        Directory.CreateSymbolicLink(chainedAlias, Path.Combine(firstAlias, "private-inputs"));
        try
        {
            var privateRequest = Path.Combine(privateDirectory, "request.json");
            var privateResult = Path.Combine(privateDirectory, "result.json");
            var aliasRequest = Path.Combine(chainedAlias, "request.json");
            var publishedResult = Path.Combine(project.DirectoryPath, "published-result.json");
            var publishedManifest = Path.Combine(project.DirectoryPath, "published-manifest.json");
            Assert.That(Path.GetFullPath(aliasRequest), Is.Not.EqualTo(Path.GetFullPath(privateRequest)));

            var originalError = Console.Error;
            using var diagnostic = new StringWriter();
            int exitCode;
            try
            {
                Console.SetError(diagnostic);
                exitCode = await Launcher.Program.RunMain(
                    [
                        "verify",
                        "--worker",
                        typeof(SharpProofWorker).Assembly.Location,
                        "--request",
                        privateRequest,
                        "--result",
                        privateResult,
                        "--compiler-manifest",
                        sourceRequest.CompilerManifest.Path,
                        "--verify-policy",
                        "advisory",
                        "--assumption-policy",
                        "allow",
                        "--cache-enabled",
                        "false",
                        "--publish-request",
                        aliasRequest,
                        "--publish-result",
                        publishedResult,
                        "--publish-compiler-manifest",
                        publishedManifest,
                    ],
                    verify: null,
                    validatePreflight: null,
                    cancellationToken: TestContext.CurrentContext.CancellationToken
                );
            }
            finally
            {
                Console.SetError(originalError);
            }
            Assert.That(exitCode, Is.EqualTo(2));
            Assert.That(diagnostic.ToString(), Does.Contain("SharpProof I/O paths must be distinct."));
            Assert.That(PublicationLease.CanonicalMember(aliasRequest), Is.EqualTo(PublicationLease.CanonicalMember(privateRequest)));
            Assert.Throws<ArgumentException>(() => PublicationLease.ValidateMembers([privateRequest, aliasRequest]));
            Assert.That(File.Exists(privateRequest), Is.False);
            Assert.That(File.Exists(privateResult), Is.False);
            Assert.That(File.Exists(publishedResult), Is.False);
            Assert.That(File.Exists(publishedManifest), Is.False);
        }
        finally
        {
            Directory.Delete(chainedAlias);
            Directory.Delete(firstAlias);
        }
    }

    [Test]
    [Platform("Linux")]
    public void CanonicalMemberResolvesDanglingRelativeParentAndRejectsLoops()
    {
        using var directory = new TempDirectory("sharpproof-canonical-member-");
        var missingTarget = Path.Combine(directory.FullName, "missing", "sub");
        var danglingAlias = Path.Combine(directory.FullName, "dangling");
        Directory.CreateSymbolicLink(danglingAlias, missingTarget);

        var deepNested = Path.Combine(directory.FullName, "deep", "nested");
        var deepOther = Path.Combine(directory.FullName, "deep", "other");
        Directory.CreateDirectory(deepNested);
        Directory.CreateDirectory(deepOther);
        var nestedAlias = Path.Combine(directory.FullName, "nested-alias");
        Directory.CreateSymbolicLink(nestedAlias, deepNested);

        var relativeAlias = Path.Combine(directory.FullName, "deep", "rel-alias");
        Directory.CreateSymbolicLink(relativeAlias, Path.Combine("..", "deep", "nested"));

        var loopA = Path.Combine(directory.FullName, "loop-a");
        var loopB = Path.Combine(directory.FullName, "loop-b");
        Directory.CreateSymbolicLink(loopA, Path.Combine(loopB, "sub"));
        Directory.CreateSymbolicLink(loopB, Path.Combine(loopA, "sub"));

        try
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(
                    PublicationLease.CanonicalMember(Path.Combine(danglingAlias, "result.json")),
                    Is.EqualTo(PublicationLease.CanonicalMember(Path.Combine(missingTarget, "result.json")))
                );
                Assert.That(
                    PublicationLease.CanonicalMember(Path.Combine(nestedAlias, "..", "other", "result.json")),
                    Is.EqualTo(PublicationLease.CanonicalMember(Path.Combine(deepOther, "result.json")))
                );
                Assert.That(
                    PublicationLease.CanonicalMember(Path.Combine(relativeAlias, "result.json")),
                    Is.EqualTo(PublicationLease.CanonicalMember(Path.Combine(deepNested, "result.json")))
                );
                Assert.Throws<IOException>(() => PublicationLease.CanonicalMember(Path.Combine(loopA, "result.json")));

                // Positive control: distinct non-aliased directories stay distinct and are admitted.
                var distinct = PublicationLease.ValidateMembers([
                    Path.Combine(deepNested, "result.json"),
                    Path.Combine(deepOther, "result.json"),
                ]);
                Assert.That(distinct, Has.Length.EqualTo(2));
            }
        }
        finally
        {
            File.Delete(loopB);
            File.Delete(loopA);
            Directory.Delete(relativeAlias);
            Directory.Delete(nestedAlias);
            File.Delete(danglingAlias);
        }
    }
}
