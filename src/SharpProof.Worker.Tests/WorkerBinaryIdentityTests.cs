using System.Collections.Immutable;
using NUnit.Framework;
using SharpProof.CompilerArtifact;
using SharpProof.Host;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class WorkerBinaryIdentityTests
{
    [Test]
    public async Task WorkerIdentityChangesWhenTheLifetimeInterpreterModuleChanges()
    {
        using var workspace = new TempDirectory("SharpProof.InterpreterIdentity.");
        var worker = Path.Combine(workspace.FullName, "SharpProof.Worker.dll");
        var interpreter = Path.Combine(workspace.FullName, "SharpProof.Ir.dll");
        await File.WriteAllBytesAsync(worker, [1, 2, 3], TestContext.CurrentContext.CancellationToken);
        await File.WriteAllBytesAsync(interpreter, [4, 5, 6], TestContext.CurrentContext.CancellationToken);
        var original = await WorkerBinaryIdentity.ComputeSha256Async(worker, TestContext.CurrentContext.CancellationToken);
        await File.WriteAllBytesAsync(Path.Combine(workspace.FullName, "Unrelated.dll"), [7], TestContext.CurrentContext.CancellationToken);

        Assert.That(await WorkerBinaryIdentity.ComputeSha256Async(worker, TestContext.CurrentContext.CancellationToken), Is.EqualTo(original));
        await File.WriteAllBytesAsync(interpreter, [4, 5, 7], TestContext.CurrentContext.CancellationToken);

        Assert.That(await WorkerBinaryIdentity.ComputeSha256Async(worker, TestContext.CurrentContext.CancellationToken), Is.Not.EqualTo(original));
    }

    [Test]
    public async Task WorkerIdentityMatchesBetweenFlatAndDeduplicatedPackageLayouts()
    {
        using var flatRoot = new TempDirectory("SharpProof.FlatIdentity.");
        using var dedupRoot = new TempDirectory("SharpProof.DedupIdentity.");

        var flatNet10 = Path.Combine(flatRoot.FullName, "tools", "net10");
        var dedupNet10 = Path.Combine(dedupRoot.FullName, "tools", "net10");
        var dedupSharedWorker = Path.Combine(dedupRoot.FullName, "tools", "shared", "worker");
        var dedupSharedNetStandard = Path.Combine(dedupRoot.FullName, "tools", "shared", "netstandard2.0");
        Directory.CreateDirectory(flatNet10);
        Directory.CreateDirectory(dedupNet10);
        Directory.CreateDirectory(dedupSharedWorker);
        Directory.CreateDirectory(dedupSharedNetStandard);

        var assemblies = new (string Name, byte[] Bytes, string DedupDir)[]
        {
            ("SharpProof.Worker.dll", [1, 2, 3], dedupNet10),
            ("SharpProof.Host.dll", [4, 5, 6], dedupNet10),
            ("SharpProof.BuildTasks.dll", [7, 8, 9], dedupNet10),
            ("Microsoft.Z3.dll", [10, 11, 12], dedupSharedWorker),
            ("SharpProof.Smt.dll", [13, 14, 15], dedupSharedWorker),
            ("SharpProof.CompilerArtifact.dll", [16, 17, 18], dedupSharedNetStandard),
            ("SharpProof.Ir.dll", [19, 20, 21], dedupSharedNetStandard),
            ("SharpProof.Specs.dll", [22, 23, 24], dedupSharedNetStandard),
            ("SharpProof.Worker.Protocol.dll", [25, 26, 27], dedupSharedNetStandard),
        };
        foreach (var (name, bytes, dedupDir) in assemblies)
        {
            await File.WriteAllBytesAsync(Path.Combine(flatNet10, name), bytes, TestContext.CurrentContext.CancellationToken);
            await File.WriteAllBytesAsync(Path.Combine(dedupDir, name), bytes, TestContext.CurrentContext.CancellationToken);
        }
        await File.WriteAllBytesAsync(
            Path.Combine(dedupSharedNetStandard, "SharpProof.Frontend.dll"),
            [99, 98, 97],
            TestContext.CurrentContext.CancellationToken
        );

        var flatDigest = await WorkerBinaryIdentity.ComputeSha256Async(Path.Combine(flatNet10, "SharpProof.Worker.dll"), TestContext.CurrentContext.CancellationToken, "z3-sha");
        var dedupDigest = await WorkerBinaryIdentity.ComputeSha256Async(Path.Combine(dedupNet10, "SharpProof.Worker.dll"), TestContext.CurrentContext.CancellationToken, "z3-sha");

        Assert.That(dedupDigest, Is.EqualTo(flatDigest));
    }

    [Test]
    public async Task WorkerIdentityIncludesThePinnedNativeLibraryDigest()
    {
        var worker = typeof(SharpProofWorker).Assembly.Location;
        var pinnedZ3 = await ContainerContract.GetZ3LibrarySha256RequiredAsync(TestContext.CurrentContext.CancellationToken);
        var withoutZ3 = await WorkerBinaryIdentity.ComputeSha256Async(worker, TestContext.CurrentContext.CancellationToken);
        var withZ3 = await WorkerBinaryIdentity.ComputeSha256Async(worker, TestContext.CurrentContext.CancellationToken, pinnedZ3);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(withZ3, Is.Not.EqualTo(withoutZ3));
            Assert.That(await WorkerBinaryIdentity.ComputeSha256Async(worker, TestContext.CurrentContext.CancellationToken, new string('0', 64)), Is.Not.EqualTo(withZ3));
        }
    }

    [Test]
    public async Task WorkerIdentityRejectsMissingOrNonDllBinaries()
    {
        using var temporaryWorkspace = new TempDirectory("SharpProof.InvalidWorkerBinary.");
        var missing = Path.Combine(temporaryWorkspace.FullName, "missing.dll");
        var wrongExtension = Path.Combine(temporaryWorkspace.FullName, "worker.exe");
        await File.WriteAllBytesAsync(wrongExtension, [1, 2, 3], TestContext.CurrentContext.CancellationToken);

        foreach (var path in ImmutableArray.Create(missing, wrongExtension))
        {
            await Assert.ThatAsync(
                async () => await WorkerBinaryIdentity.ComputeSha256Async(path, TestContext.CurrentContext.CancellationToken),
                Throws.TypeOf<FileNotFoundException>().With.Property("FileName").EqualTo(Path.GetFullPath(path))
            );
        }
    }

    [Test]
    public async Task CompilerManifestReaderRejectsEmptyOpenedFile()
    {
        using var temporaryWorkspace = new TempDirectory("SharpProof.EmptyManifest.");
        var path = Path.Combine(temporaryWorkspace.FullName, "manifest.json");
        await File.WriteAllBytesAsync(path, [], TestContext.CurrentContext.CancellationToken);

        await Assert.ThatAsync(
            async () =>
                await CompilerManifestArtifactFile.ReadAllBytesAsync(
                    path,
                    CompilerManifestArtifactFile.MaximumBytes,
                    TestContext.CurrentContext.CancellationToken
                ),
            Throws.TypeOf<InvalidDataException>()
        );
    }

    [Test]
    public async Task CompilerManifestReaderRejectsChangedLengths()
    {
        using var temporaryWorkspace = new TempDirectory("SharpProof.ChangedManifest.");
        var path = Path.Combine(temporaryWorkspace.FullName, "manifest.json");
        await File.WriteAllBytesAsync(path, [1, 2, 3], TestContext.CurrentContext.CancellationToken);
        const string changedMessage = "The compiler manifest changed while it was read.";

        using (var exact = File.OpenRead(path))
        {
            Assert.That(
                await CompilerManifestArtifactFile.ReadExactAsync(
                    exact,
                    3,
                    changedMessage,
                    cancellationToken: TestContext.CurrentContext.CancellationToken
                ),
                Is.EqualTo(ImmutableArray.Create<byte>(1, 2, 3))
            );
        }
        using (var shortened = File.OpenRead(path))
        {
            await Assert.ThatAsync(
                async () =>
                    await CompilerManifestArtifactFile.ReadExactAsync(
                        shortened,
                        4,
                        changedMessage,
                        cancellationToken: TestContext.CurrentContext.CancellationToken
                    ),
                Throws.TypeOf<InvalidDataException>().With.Message.EqualTo(changedMessage)
            );
        }
        using (var lengthened = File.OpenRead(path))
        {
            await Assert.ThatAsync(
                async () =>
                    await CompilerManifestArtifactFile.ReadExactAsync(
                        lengthened,
                        2,
                        changedMessage,
                        cancellationToken: TestContext.CurrentContext.CancellationToken
                    ),
                Throws.TypeOf<InvalidDataException>().With.Message.EqualTo(changedMessage)
            );
        }
    }

    [TestCase(1)]
    [TestCase(5)]
    public async Task CompilerManifestReaderRejectsChangedDirectoryEntryLength(int replacementLength)
    {
        using var temporaryWorkspace = new TempDirectory("SharpProof.ManifestSnapshot.");
        var path = Path.Combine(temporaryWorkspace.FullName, "manifest.json");
        await File.WriteAllBytesAsync(path, [1, 2, 3], TestContext.CurrentContext.CancellationToken);
        var observed = new FileInfo(path);
        observed.Refresh();

        Assert.That(observed.Length, Is.EqualTo(3));
        await File.WriteAllBytesAsync(path, new byte[replacementLength], TestContext.CurrentContext.CancellationToken);

        await Assert.ThatAsync(
            async () =>
                await CompilerManifestArtifactFile.ReadAllBytesAsync(
                    observed,
                    CompilerManifestArtifactFile.MaximumBytes,
                    TestContext.CurrentContext.CancellationToken
                ),
            Throws.TypeOf<InvalidDataException>().With.Message.EqualTo("The compiler manifest changed while it was opened.")
        );

        using var reopened = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        Assert.That(reopened.Length, Is.EqualTo(replacementLength));
    }

    [Test]
    public async Task CompilerManifestReaderRetainsUnchangedDirectoryEntry()
    {
        using var temporaryWorkspace = new TempDirectory("SharpProof.ManifestSnapshot.");
        var path = Path.Combine(temporaryWorkspace.FullName, "manifest.json");
        await File.WriteAllBytesAsync(path, [1, 2, 3], TestContext.CurrentContext.CancellationToken);
        var observed = new FileInfo(path);
        observed.Refresh();

        Assert.That(
            await CompilerManifestArtifactFile.ReadAllBytesAsync(
                observed,
                CompilerManifestArtifactFile.MaximumBytes,
                TestContext.CurrentContext.CancellationToken
            ),
            Is.EqualTo(ImmutableArray.Create<byte>(1, 2, 3))
        );
    }

    [Test]
    public async Task ExactZeroLengthReadReturnsInitializedEmptyBytes()
    {
        using var temporaryWorkspace = new TempDirectory("SharpProof.ManifestEmpty.");
        var path = Path.Combine(temporaryWorkspace.FullName, "manifest.json");
        await File.WriteAllBytesAsync(path, [], TestContext.CurrentContext.CancellationToken);
        using var stream = File.OpenRead(path);
        var bytes = await CompilerManifestArtifactFile.ReadExactAsync(stream, 0, "changed", TestContext.CurrentContext.CancellationToken);

        Assert.That(bytes.IsDefault, Is.False);
        Assert.That(bytes.IsEmpty, Is.True);
        Assert.That(stream.Position, Is.Zero);
    }
}
