using System.Text.Json;
using NUnit.Framework;
using SharpProof.Gates.Corpus;

namespace SharpProof.Gates.Test;

[TestFixture]
public sealed class CorpusRequiredEntryTests
{
    [TestCase("source", "OSS corpus sources must not be null.")]
    [TestCase("file", "OSS corpus source files must not be null.")]
    [TestCase("method", "OSS corpus method at index 0 must not be null.")]
    public async Task RequiredCorpusEntriesCannotBeNull(string entry, string message)
    {
        ArgumentNullException.ThrowIfNull(message);

        var repository = RepositoryLayout.FindRoot();
        var original = await OpenSourceCorpusCatalog.LoadAsync(repository, TestContext.CurrentContext.CancellationToken);
        using var temporary = new TempDirectory("SharpProof.Gates.Test-pr275-required-entry-");
        var corpus = Path.Combine(temporary.FullName, "tests/SharpProof.Gates", "Corpus");
        Directory.CreateDirectory(corpus);
        foreach (
            var copied in original.Sources.SelectMany(static source =>
                source.NoticeFiles.Select(static notice => notice.File).Prepend(source.LicenseFile)
            )
        )
        {
            var destination = Path.Combine(corpus, copied);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(Path.Combine(repository, "tests/SharpProof.Gates", "Corpus", copied), destination);
        }
        var manifestPath = Path.Combine(corpus, "oss-methods.json");
        await File.WriteAllTextAsync(manifestPath, JsonSerializer.Serialize(original), TestContext.CurrentContext.CancellationToken);

        Assert.That(
            JsonSerializer.Serialize(await OpenSourceCorpusCatalog.LoadAsync(temporary.FullName, TestContext.CurrentContext.CancellationToken)),
            Is.EqualTo(JsonSerializer.Serialize(original))
        );

        var incomplete = entry switch
        {
            "source" => original with { Sources = original.Sources.SetItem(0, null!) },
            "file" => original with { Files = original.Files.SetItem(0, null!) },
            "method" => original with { Methods = original.Methods.SetItem(0, null!) },
            _ => throw new ArgumentOutOfRangeException(nameof(entry)),
        };
        await File.WriteAllTextAsync(manifestPath, JsonSerializer.Serialize(incomplete), TestContext.CurrentContext.CancellationToken);

        var error = await Assert.ThrowsAsync<InvalidDataException>(
            async () => await OpenSourceCorpusCatalog.LoadAsync(temporary.FullName, TestContext.CurrentContext.CancellationToken)
        );
        Assert.That(error!.Message, Is.EqualTo(message));
    }
}
