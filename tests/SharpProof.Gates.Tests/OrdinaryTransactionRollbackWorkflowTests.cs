using NUnit.Framework;
using SharpProof.Gates.Corpus;

namespace SharpProof.Gates.Test;

[TestFixture]
public sealed class OrdinaryTransactionRollbackWorkflowTests
{
    [Test]
    public async Task InterruptedSecondPublicationRemovesBothNewDestinationsAndStaging()
    {
        using var temporary = new TempDirectory("SharpProof-new-corpus-rollback-");
        var first = Path.Combine(temporary.FullName, "first.txt");
        var second = Path.Combine(temporary.FullName, "second.txt");

        await Assert.ThatAsync(
            async () =>
                await CorpusFileTransaction.WriteAllAsync(
                    temporary.FullName,
                    [new CorpusFileUpdate(first, "first\n"), new CorpusFileUpdate(second, "second\n")],
                    TestContext.CurrentContext.CancellationToken,
                    beforePublish: index =>
                    {
                        if (index == 1)
                        {
                            Assert.That(File.ReadAllText(first), Is.EqualTo("first\n"));
                            throw new IOException("Ordinary interrupted publication.");
                        }
                    }
                ),
            Throws.TypeOf<IOException>().With.Message.EqualTo("Ordinary interrupted publication.")
        );

        using (Assert.EnterMultipleScope())
        {
            Assert.That(File.Exists(first), Is.False);
            Assert.That(File.Exists(second), Is.False);
            Assert.That(Directory.EnumerateFiles(temporary.FullName), Is.Empty);
        }
    }

    [Test]
    public async Task UnavailableActualBackupPreservesDestinationAndRecoveryMarker()
    {
        using var temporary = new TempDirectory("SharpProof-unavailable-corpus-backup-");
        var destination = Path.Combine(temporary.FullName, "snapshot.txt");
        await File.WriteAllTextAsync(destination, "reviewed snapshot\n", TestContext.CurrentContext.CancellationToken);
        var markerPath = Path.Combine(temporary.FullName, ".sharpproof-corpus-transaction.json");

        await Assert.ThatAsync(
            async () =>
                await CorpusFileTransaction.WriteAllAsync(
                    temporary.FullName,
                    [new CorpusFileUpdate(destination, "replacement\n")],
                    TestContext.CurrentContext.CancellationToken,
                    beforePublish: index =>
                    {
                        Assert.That(index, Is.Zero);
                        var backup = Directory.EnumerateFiles(temporary.FullName, "*.old").Single();
                        Assert.That(File.ReadAllText(backup), Is.EqualTo("reviewed snapshot\n"));
                        Assert.That(File.Exists(markerPath), Is.True);
                        File.Delete(backup);
                        throw new IOException("Ordinary interrupted publication.");
                    }
                ),
            Throws.TypeOf<InvalidDataException>().With.Message.EqualTo("A corpus transaction backup is unavailable.")
        );

        var marker = await File.ReadAllTextAsync(markerPath, TestContext.CurrentContext.CancellationToken);

        var recoveryError = await Assert.ThrowsAsync<InvalidDataException>(
            async () => await CorpusFileTransaction.RecoverAsync(temporary.FullName, TestContext.CurrentContext.CancellationToken)
        );

        using (Assert.EnterMultipleScope())
        {
            Assert.That(recoveryError!.Message, Is.EqualTo("A corpus transaction backup is unavailable."));
            Assert.That(
                await File.ReadAllTextAsync(destination, TestContext.CurrentContext.CancellationToken),
                Is.EqualTo("reviewed snapshot\n")
            );
            Assert.That(await File.ReadAllTextAsync(markerPath, TestContext.CurrentContext.CancellationToken), Is.EqualTo(marker));
            Assert.That(Directory.EnumerateFiles(temporary.FullName, "*.new").Count(), Is.EqualTo(1));
            Assert.That(Directory.EnumerateFiles(temporary.FullName, "*.restore"), Is.Empty);
        }
    }
}
