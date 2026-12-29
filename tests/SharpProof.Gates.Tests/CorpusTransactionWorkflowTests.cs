using System.Collections.Immutable;
using NUnit.Framework;
using SharpProof.Gates.Corpus;

namespace SharpProof.Gates.Test;

[TestFixture]
public sealed class CorpusTransactionWorkflowTests
{
    [Test]
    public async Task DefaultUpdatesRejectBeforeCreatingTheTransactionDirectory()
    {
        using var temporary = new TempDirectory("SharpProof-corpus-default-update-");
        var transactionRoot = Path.Combine(temporary.FullName, "not-created");

        await Assert.ThatAsync(
            () => CorpusFileTransaction.WriteAllAsync(transactionRoot, default, TestContext.CurrentContext.CancellationToken),
            Throws.TypeOf<ArgumentNullException>().With.Property("ParamName").EqualTo("updates")
        );
        Assert.That(Directory.Exists(transactionRoot), Is.False);
        Assert.That(Directory.EnumerateFileSystemEntries(temporary.FullName), Is.Empty);
    }

    private static readonly ImmutableArray<string> ExpectedFiles = ["snapshot.txt"];

    [Test]
    public async Task EmptyUpdateLeavesExistingCorpusFilesUnchanged()
    {
        using var temporary = new TempDirectory("SharpProof-corpus-empty-update-");
        var path = Path.Combine(temporary.FullName, "snapshot.txt");
        await File.WriteAllTextAsync(path, "reviewed snapshot\n", TestContext.CurrentContext.CancellationToken);
        await CorpusFileTransaction.WriteAllAsync(temporary.FullName, [], TestContext.CurrentContext.CancellationToken);

        Assert.That(await File.ReadAllTextAsync(path, TestContext.CurrentContext.CancellationToken), Is.EqualTo("reviewed snapshot\n"));
        Assert.That(Directory.EnumerateFiles(temporary.FullName).Select(Path.GetFileName), Is.EquivalentTo(ExpectedFiles));
    }

    [Test]
    public async Task DuplicateDestinationsRejectTheBatchBeforeAnyOutputChanges()
    {
        using var temporary = new TempDirectory("SharpProof-corpus-duplicate-update-");
        var path = Path.Combine(temporary.FullName, "snapshot.txt");
        await File.WriteAllTextAsync(path, "reviewed snapshot\n", TestContext.CurrentContext.CancellationToken);

        await Assert.ThatAsync(
            async () =>
                await CorpusFileTransaction.WriteAllAsync(
                    temporary.FullName,
                    [new CorpusFileUpdate(path, "first\n"), new CorpusFileUpdate(path, "second\n")],
                    TestContext.CurrentContext.CancellationToken
                ),
            Throws
                .TypeOf<ArgumentException>()
                .With.Property("ParamName")
                .EqualTo("updates")
                .And.Message.StartsWith("Corpus transaction destinations must be unique.")
        );
        Assert.That(await File.ReadAllTextAsync(path, TestContext.CurrentContext.CancellationToken), Is.EqualTo("reviewed snapshot\n"));
        Assert.That(Directory.EnumerateFiles(temporary.FullName).Select(Path.GetFileName), Is.EquivalentTo(ExpectedFiles));
    }

    [Test]
    public async Task CanceledUpdateLeavesExistingCorpusFilesUnchanged()
    {
        using var temporary = new TempDirectory("SharpProof-corpus-canceled-update-");
        var path = Path.Combine(temporary.FullName, "snapshot.txt");
        await File.WriteAllTextAsync(path, "reviewed snapshot\n", TestContext.CurrentContext.CancellationToken);
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();

        await Assert.ThatAsync(
            async () =>
                await CorpusFileTransaction.WriteAllAsync(
                    temporary.FullName,
                    [new CorpusFileUpdate(path, "replacement\n")],
                    cancellation.Token
                ),
            Throws.TypeOf<OperationCanceledException>()
        );
        Assert.That(await File.ReadAllTextAsync(path, TestContext.CurrentContext.CancellationToken), Is.EqualTo("reviewed snapshot\n"));
        Assert.That(Directory.EnumerateFiles(temporary.FullName).Select(Path.GetFileName), Is.EquivalentTo(ExpectedFiles));
    }

    [TestCase("null", "The corpus transaction marker is empty.")]
    [TestCase("{\"SchemaVersion\":2,\"Entries\":[]}", "The corpus transaction marker is invalid.")]
    [TestCase("{\"SchemaVersion\":1,\"Entries\":[]}", "The corpus transaction marker is invalid.")]
    public async Task IncompleteTransactionMetadataFailsRecoveryBeforeChangingOutput(string marker, string message)
    {
        ArgumentNullException.ThrowIfNull(marker);
        ArgumentNullException.ThrowIfNull(message);

        using var temporary = new TempDirectory("SharpProof-corpus-recovery-metadata-");
        var path = Path.Combine(temporary.FullName, "snapshot.txt");
        await File.WriteAllTextAsync(path, "reviewed snapshot\n", TestContext.CurrentContext.CancellationToken);
        var markerPath = Path.Combine(temporary.FullName, ".sharpproof-corpus-transaction.json");
        await File.WriteAllTextAsync(markerPath, marker, TestContext.CurrentContext.CancellationToken);

        var error = await Assert.ThrowsAsync<InvalidDataException>(
            async () => await CorpusFileTransaction.RecoverAsync(temporary.FullName, TestContext.CurrentContext.CancellationToken)
        );
        Assert.That(error!.Message, Is.EqualTo(message));
        Assert.That(await File.ReadAllTextAsync(path, TestContext.CurrentContext.CancellationToken), Is.EqualTo("reviewed snapshot\n"));
        Assert.That(await File.ReadAllTextAsync(markerPath, TestContext.CurrentContext.CancellationToken), Is.EqualTo(marker));
    }
}
