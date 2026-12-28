using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using NUnit.Framework;
using SharpProof.Gates.Corpus;

namespace SharpProof.Gates.Test;

[TestFixture]
[Platform("Linux")]
public sealed class OrdinaryGitBlobWorkflowTests
{
    [TestCase("valid")]
    [TestCase("missing")]
    [TestCase("cancelled")]
    public async Task ActualCommittedBlobPreservesBytesAndCleansUpGitAfterCancellation(string scenario)
    {
        System.ArgumentNullException.ThrowIfNull(scenario);

        using var repository = new TempDirectory("SharpProof-ordinary-git-blob-");
        await GitAsync(repository.FullName, ["init", "--quiet"]);
        await GitAsync(repository.FullName, ["config", "user.name", "SharpProof Test"]);
        await GitAsync(repository.FullName, ["config", "user.email", "test@example.invalid"]);
        var pipeMaximum = int.Parse(await File.ReadAllTextAsync("/proc/sys/fs/pipe-max-size"), CultureInfo.InvariantCulture);
        var source =
            "public static class OrdinaryBlob { public static int Value() => 37; }\n/*"
            + new string('a', checked(pipeMaximum + 4096))
            + "*/\n";
        var expected = Encoding.UTF8.GetBytes(source).ToImmutableArray();
        await File.WriteAllBytesAsync(Path.Combine(repository.FullName, "ordinary.cs"), expected.AsMemory());
        await GitAsync(repository.FullName, ["add", "ordinary.cs"]);
        await GitAsync(repository.FullName, ["commit", "--quiet", "-m", "ordinary source blob"]);
        var commit = await GitAsync(repository.FullName, ["rev-parse", "HEAD"]);

        Assert.That(GitProcessesIn(repository.FullName), Is.Empty);

        if (scenario == "cancelled")
        {
            using var cancellation = new CancellationTokenSource();
            await cancellation.CancelAsync();
            await Assert.ThatAsync(
                async () => await OpenSourceCorpusImporter.ReadGitBlobAsync(repository.FullName, commit, "ordinary.cs", cancellation.Token),
                Throws.InstanceOf<OperationCanceledException>()
            );
        }
        else if (scenario == "missing")
        {
            await Assert.ThatAsync(
                async () =>
                    await OpenSourceCorpusImporter.ReadGitBlobAsync(
                        repository.FullName,
                        commit,
                        "missing.cs",
                        TestContext.CurrentContext.CancellationToken
                    ),
                Throws.TypeOf<InvalidOperationException>().With.Message.StartsWith("git cat-file blob " + commit + ":missing.cs failed: ")
            );
        }
        else
        {
            var actual = await OpenSourceCorpusImporter.ReadGitBlobAsync(
                repository.FullName,
                commit,
                "ordinary.cs",
                TestContext.CurrentContext.CancellationToken
            );
            Assert.That(actual, Has.Length.EqualTo(expected.Length));
            Assert.That(
                Convert.ToHexString(SHA256.HashData(actual.AsSpan())),
                Is.EqualTo(Convert.ToHexString(SHA256.HashData(expected.AsSpan())))
            );
        }

        Assert.That(GitProcessesIn(repository.FullName), Is.Empty);
        Assert.That(await GitAsync(repository.FullName, ["status", "--porcelain"]), Is.Empty);
    }

    private static Task<string> GitAsync(string path, ImmutableArray<string> arguments)
    {
        if (arguments.IsDefault)
        {
            throw new System.ArgumentNullException(nameof(arguments));
        }
        System.ArgumentNullException.ThrowIfNull(path);
        return OpenSourceCorpusImporter.ReadGitAsync(path, arguments, TestContext.CurrentContext.CancellationToken);
    }

    private static ImmutableArray<int> GitProcessesIn(string directory)
    {
        System.ArgumentNullException.ThrowIfNull(directory);
        var ids = ImmutableArray.CreateBuilder<int>();
        foreach (var process in Process.GetProcessesByName("git"))
        {
            using (process)
            {
                try
                {
                    var target = new DirectoryInfo("/proc/" + process.Id.ToString(CultureInfo.InvariantCulture) + "/cwd").ResolveLinkTarget(
                        returnFinalTarget: true
                    );
                    if (target?.FullName == directory)
                    {
                        ids.Add(process.Id);
                    }
                }
                catch (IOException)
                {
                    // Unrelated Git processes can exit while the inventory is read.
                }
            }
        }
        return ids.ToImmutable();
    }
}
