using System.Collections.Immutable;
using NUnit.Framework;

namespace SharpProof.Worker.Test;

[TestFixture]
[NonParallelizable]
public sealed class GoldenHarnessTests
{
    [TestCase("")]
    [TestCase("true")]
    public async Task NormalComparisonNeverWritesOriginalFiles(string updateFlag)
    {
        ArgumentNullException.ThrowIfNull(updateFlag);

        using var copy = await CreateRepositoryAsync();
        using var original = await CreateRepositoryAsync();
        var fixture = await GoldenTest.LoadAsync("worker", "sample", TestContext.CurrentContext.CancellationToken, copy.FullName);
        using var environment = new GoldenEnvironment(updateFlag, original.FullName);

        await Assert.ThatAsync(() => GoldenTest.CompareAsync(fixture, "changed", TestContext.CurrentContext.CancellationToken), Throws.TypeOf<AssertionException>());
        Assert.That(await File.ReadAllTextAsync(Expected(original), TestContext.CurrentContext.CancellationToken), Is.EqualTo("old\n"));
        Assert.That(await File.ReadAllTextAsync(Expected(copy), TestContext.CurrentContext.CancellationToken), Is.EqualTo("old\n"));
    }

    [Test]
    public async Task ExplicitUpdatePersistsOnlyPairedExpectationInOriginalSource()
    {
        using var copy = await CreateRepositoryAsync();
        using var original = await CreateRepositoryAsync();
        var fixture = await GoldenTest.LoadAsync("worker", "sample", TestContext.CurrentContext.CancellationToken, copy.FullName);
        using var environment = new GoldenEnvironment("1", original.FullName);
        await GoldenTest.CompareAsync(fixture, "changed\r\n", TestContext.CurrentContext.CancellationToken);

        Assert.That(
            await File.ReadAllBytesAsync(Expected(original), TestContext.CurrentContext.CancellationToken),
            Is.EqualTo("changed\n"u8.ToImmutableArray())
        );
        Assert.That(await File.ReadAllTextAsync(Expected(copy), TestContext.CurrentContext.CancellationToken), Is.EqualTo("old\n"));
        Assert.That(
            await File.ReadAllTextAsync(Source(original), TestContext.CurrentContext.CancellationToken),
            Is.EqualTo("class Subject { }\n")
        );
        Assert.That(Directory.GetFiles(Path.GetDirectoryName(Expected(original))!), Has.Length.EqualTo(2));
    }

    [TestCase("source")]
    [TestCase("expected")]
    public async Task OriginalFilesMustMatchTheTestedCopyBeforeUpdating(string changed)
    {
        ArgumentNullException.ThrowIfNull(changed);

        using var copy = await CreateRepositoryAsync();
        using var original = await CreateRepositoryAsync();
        var fixture = await GoldenTest.LoadAsync("worker", "sample", TestContext.CurrentContext.CancellationToken, copy.FullName);
        await File.WriteAllTextAsync(
            changed == "source" ? Source(original) : Expected(original),
            "different\n",
            TestContext.CurrentContext.CancellationToken
        );
        using var environment = new GoldenEnvironment("1", original.FullName);

        await Assert.ThatAsync(
            () => GoldenTest.CompareAsync(fixture, "changed", TestContext.CurrentContext.CancellationToken),
            Throws.TypeOf<InvalidDataException>().With.Message.Contains("differs from the tested copy")
        );
    }

    [Test]
    public async Task UpdateWithoutEntrypointSourceRootFailsClearly()
    {
        using var copy = await CreateRepositoryAsync();
        var fixture = await GoldenTest.LoadAsync("worker", "sample", TestContext.CurrentContext.CancellationToken, copy.FullName);
        using var environment = new GoldenEnvironment("1", null);

        await Assert.ThatAsync(
            () => GoldenTest.CompareAsync(fixture, "changed", TestContext.CurrentContext.CancellationToken),
            Throws.TypeOf<InvalidOperationException>().With.Message.Contains("SHARPPROOF_GOLDEN_SOURCE_ROOT")
        );
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task SymlinkedExpectedFileCannotRedirectAnUpdate(bool dangling)
    {
        using var copy = await CreateRepositoryAsync();
        using var original = await CreateRepositoryAsync();
        var fixture = await GoldenTest.LoadAsync("worker", "sample", TestContext.CurrentContext.CancellationToken, copy.FullName);
        var redirected = Path.Combine(original.FullName, "unrelated.txt");
        if (!dangling)
        {
            await File.WriteAllTextAsync(redirected, "old\n", TestContext.CurrentContext.CancellationToken);
        }
        File.Delete(Expected(original));
        File.CreateSymbolicLink(Expected(original), redirected);
        using var environment = new GoldenEnvironment("1", original.FullName);

        await Assert.ThatAsync(() => GoldenTest.CompareAsync(fixture, "changed", TestContext.CurrentContext.CancellationToken), Throws.TypeOf<InvalidDataException>());
        Assert.That(File.Exists(redirected), Is.EqualTo(!dangling));
        if (!dangling)
        {
            Assert.That(await File.ReadAllTextAsync(redirected, TestContext.CurrentContext.CancellationToken), Is.EqualTo("old\n"));
        }
    }

    [Test]
    public async Task OrphanExpectationIsRejectedDuringDiscovery()
    {
        using var copy = await CreateRepositoryAsync();
        await File.WriteAllTextAsync(
            Path.Combine(Path.GetDirectoryName(Expected(copy))!, "orphan.expected"),
            "old\n",
            TestContext.CurrentContext.CancellationToken
        );

        Assert.Throws<InvalidDataException>(() => GoldenTest.Cases("worker", copy.FullName).ToImmutableArray());
    }

    [Test]
    public async Task MissingExpectationRequiresExplicitUpdateAndPersistsAtOriginalRoot()
    {
        using var copy = await CreateRepositoryAsync();
        using var original = await CreateRepositoryAsync();
        File.Delete(Expected(copy));
        File.Delete(Expected(original));
        using (var normal = new GoldenEnvironment("", original.FullName))
        {
            await Assert.ThatAsync(() => GoldenTest.LoadAsync("worker", "sample", TestContext.CurrentContext.CancellationToken, copy.FullName), Throws.TypeOf<InvalidDataException>());
        }
        using var update = new GoldenEnvironment("1", original.FullName);
        await GoldenTest.CompareAsync(await GoldenTest.LoadAsync("worker", "sample", TestContext.CurrentContext.CancellationToken, copy.FullName), "new", TestContext.CurrentContext.CancellationToken);

        Assert.That(await File.ReadAllTextAsync(Expected(original), TestContext.CurrentContext.CancellationToken), Is.EqualTo("new\n"));
        Assert.That(File.Exists(Expected(copy)), Is.False);
    }

    private static async Task<TempDirectory> CreateRepositoryAsync()
    {
        var directory = new TempDirectory("sharpproof-golden-helper-");
        await File.WriteAllTextAsync(Path.Combine(directory.FullName, "SharpProof.slnx"), "", TestContext.CurrentContext.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(directory.FullName, "global.json"), "", TestContext.CurrentContext.CancellationToken);
        Directory.CreateDirectory(Path.GetDirectoryName(Source(directory))!);
        await File.WriteAllTextAsync(Source(directory), "class Subject { }\n", TestContext.CurrentContext.CancellationToken);
        await File.WriteAllTextAsync(Expected(directory), "old\n", TestContext.CurrentContext.CancellationToken);
        return directory;
    }

    private static string Source(TempDirectory directory)
    {
        ArgumentNullException.ThrowIfNull(directory);
        return Path.Combine(directory.FullName, "tests", "golden", "worker", "sample.cs");
    }

    private static string Expected(TempDirectory directory)
    {
        ArgumentNullException.ThrowIfNull(directory);
        return Path.ChangeExtension(Source(directory), ".expected");
    }

    private sealed class GoldenEnvironment : IDisposable
    {
        private readonly string? _update = Environment.GetEnvironmentVariable("SHARPPROOF_UPDATE_GOLDEN");
        private readonly string? _root = Environment.GetEnvironmentVariable("SHARPPROOF_GOLDEN_SOURCE_ROOT");

        internal GoldenEnvironment(string update, string? root)
        {
            ArgumentNullException.ThrowIfNull(update);
            Environment.SetEnvironmentVariable("SHARPPROOF_UPDATE_GOLDEN", update);
            Environment.SetEnvironmentVariable("SHARPPROOF_GOLDEN_SOURCE_ROOT", root);
        }

        public void Dispose()
        {
            Environment.SetEnvironmentVariable("SHARPPROOF_UPDATE_GOLDEN", _update);
            Environment.SetEnvironmentVariable("SHARPPROOF_GOLDEN_SOURCE_ROOT", _root);
        }
    }
}
