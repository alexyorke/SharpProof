using System.Collections.Immutable;
using System.Text;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Ir.Test;

[TestFixture]
public sealed class AtomicFileTests : IDisposable
{
    private TempDirectory? _temporary;
    private string _root = null!;

    [SetUp]
    public void SetUp()
    {
        _temporary = new TempDirectory("SharpProof.AtomicFile.");
        _root = _temporary.FullName;
    }

    [TearDown]
    public void TearDown()
    {
        Dispose();
    }

    public void Dispose()
    {
        _temporary?.Dispose();
        _temporary = null;
    }

    [Test]
    public void StagedBytesRejectDefaultBeforeCreatingTheFileAndAcceptEmpty()
    {
        var temporary = Path.Combine(_root, "staged-empty.tmp");

        var invalidPath = Assert.Throws<ArgumentNullException>((Action)(() => AtomicFile.WriteStagedBytes(null!, default)));
        Assert.That(invalidPath!.ParamName, Is.EqualTo("temporary"));
        var invalidContent = Assert.Throws<ArgumentNullException>((Action)(() => AtomicFile.WriteStagedBytes(temporary, default)));
        Assert.That(invalidContent!.ParamName, Is.EqualTo("content"));
        Assert.That(File.Exists(temporary), Is.False);
        AtomicFile.WriteStagedBytes(temporary, ImmutableArray<byte>.Empty);

        Assert.That(new FileInfo(temporary).Length, Is.Zero);
    }

    [Test]
    public async Task WriteUtf8CreatesParentsWithoutPreambleAndReplacesDestination()
    {
        await AssertWriteUtf8ReplacementAsync(
            static (path, content) =>
            {
                System.ArgumentNullException.ThrowIfNull(content);
                System.ArgumentNullException.ThrowIfNull(path);
                AtomicFile.WriteUtf8(path, content);
                return Task.CompletedTask;
            }
        );
    }

    [Test]
    public async Task WriteUtf8AsyncCreatesParentsWithoutPreambleAndReplacesDestination()
    {
        await AssertWriteUtf8ReplacementAsync(
            static (path, content) =>
                content is null ? throw new System.ArgumentNullException(nameof(content))
                : path is null ? throw new System.ArgumentNullException(nameof(path))
                : (AtomicFile.WriteUtf8Async(path, content, TestContext.CurrentContext.CancellationToken))
        );
    }

    [Test]
    public async Task WriteUtf8SupportsValidLongDestinationBasename()
    {
        await AssertWriteUtf8LongDestinationAsync(
            static (path, content) =>
            {
                System.ArgumentNullException.ThrowIfNull(content);
                System.ArgumentNullException.ThrowIfNull(path);
                AtomicFile.WriteUtf8(path, content);
                return Task.CompletedTask;
            }
        );
    }

    [Test]
    public async Task WriteUtf8AsyncSupportsValidLongDestinationBasename()
    {
        await AssertWriteUtf8LongDestinationAsync(
            static (path, content) =>
                content is null ? throw new System.ArgumentNullException(nameof(content))
                : path is null ? throw new System.ArgumentNullException(nameof(path))
                : (AtomicFile.WriteUtf8Async(path, content, TestContext.CurrentContext.CancellationToken))
        );
    }

    [Test]
    public async Task ConcurrentPublicationsToAnInitiallyMissingDestinationDoNotFail()
    {
        var path = Path.Combine(_root, "concurrent", "result.txt");
        const int publicationCount = 32;
        var stagedBuilder = ImmutableArray.CreateBuilder<string>(publicationCount);
        for (var index = 0; index < publicationCount; index++)
        {
            var temporary = AtomicFile.PrepareStaged(path);
            stagedBuilder.Add(temporary);
            AtomicFile.WriteStagedBytes(temporary, Encoding.UTF8.GetBytes($"content-{index}\n").ToImmutableArray());
        }
        var staged = stagedBuilder.ToImmutable();

        var publications = staged
            .Select(temporary =>
                Task.Run(
                    () =>
                    {
                        try
                        {
                            AtomicFile.PublishStaged(temporary, path);
                        }
                        finally
                        {
                            AtomicFile.TryDeleteStaged(temporary);
                        }
                    },
                    TestContext.CurrentContext.CancellationToken
                )
            )
            .ToImmutableArray();
        await Task.WhenAll(publications);

        Assert.That(await File.ReadAllTextAsync(path, TestContext.CurrentContext.CancellationToken), Does.Match("^content-[0-9]+\\n$"));
        Assert.That(TemporaryFiles(path), Is.Empty);
    }

    [Test]
    public async Task CanceledWritePreservesDestinationAndCleansTemporaryFile()
    {
        var path = Path.Combine(_root, "result.txt");
        await File.WriteAllTextAsync(path, "original", TestContext.CurrentContext.CancellationToken);

        Func<Task> action = async () => await AtomicFile.WriteUtf8Async(path, "replacement", new CancellationToken(canceled: true));

        Assert.That(action, Throws.InstanceOf<OperationCanceledException>());
        Assert.That(await File.ReadAllTextAsync(path, TestContext.CurrentContext.CancellationToken), Is.EqualTo("original"));
        Assert.That(TemporaryFiles(path), Is.Empty);
    }

    [Test]
    public void FailedPublicationCleansTemporaryFile()
    {
        var path = Path.Combine(_root, "destination");
        Directory.CreateDirectory(path);

        Action action = () => AtomicFile.WriteUtf8(path, "content");

        Assert.That(action, Throws.Exception);
        Assert.That(TemporaryFiles(path), Is.Empty);
    }

    [Test]
    public async Task PublicationStagingUsesAStableShortTemporaryName()
    {
        var path = Path.Combine(_root, new string('s', 220) + ".sarif");
        var temporary = AtomicFile.PrepareStaged(path);
        try
        {
            Assert.That(Path.GetFileName(temporary).Length, Is.LessThan(255));
            AtomicFile.WriteStagedBytes(temporary, Encoding.UTF8.GetBytes("content").ToImmutableArray());
            AtomicFile.PublishStaged(temporary, path);
            Assert.That(await File.ReadAllTextAsync(path, TestContext.CurrentContext.CancellationToken), Is.EqualTo("content"));
        }
        finally
        {
            AtomicFile.TryDeleteStaged(temporary);
        }
    }

    private static ImmutableArray<string> TemporaryFiles(string path)
    {
        System.ArgumentNullException.ThrowIfNull(path);
        return Directory.GetFiles(Path.GetDirectoryName(path)!, "*.tmp").ToImmutableArray();
    }

    private async Task AssertWriteUtf8ReplacementAsync(Func<string, string, Task> write)
    {
        System.ArgumentNullException.ThrowIfNull(write);
        var path = Path.Combine(_root, "nested", "result.txt");
        await write(path, "first\n");
        await write(path, "second\n");

        await AssertPublishedAsync(path, "second\n");
    }

    private async Task AssertWriteUtf8LongDestinationAsync(Func<string, string, Task> write)
    {
        System.ArgumentNullException.ThrowIfNull(write);
        var path = Path.Combine(_root, new string('s', 220) + ".sarif");
        await write(path, "content\n");

        await AssertPublishedAsync(path, "content\n");
    }

    private static async Task AssertPublishedAsync(string path, string expected)
    {
        System.ArgumentNullException.ThrowIfNull(expected);
        System.ArgumentNullException.ThrowIfNull(path);
        Assert.That(
            await File.ReadAllBytesAsync(path, TestContext.CurrentContext.CancellationToken),
            Is.EqualTo(Encoding.UTF8.GetBytes(expected))
        );
        Assert.That(TemporaryFiles(path), Is.Empty);
    }
}
