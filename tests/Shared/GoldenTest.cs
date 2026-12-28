using System.Collections.Immutable;
using System.Text;
using NUnit.Framework;

internal static class GoldenTest
{
    private static readonly UTF8Encoding Utf8 = new(false, true);

    internal static IEnumerable<string> Cases(string stage, string? repositoryRoot = null)
    {
        System.ArgumentNullException.ThrowIfNull(stage);
        var directory = StageDirectory(repositoryRoot ?? TestRepository.FindRoot(), stage);
        var sources = Directory.EnumerateFiles(directory, "*.cs", SearchOption.TopDirectoryOnly).ToImmutableArray();
        foreach (var expected in Directory.EnumerateFiles(directory, "*.expected", SearchOption.TopDirectoryOnly))
        {
            if (!File.Exists(Path.ChangeExtension(expected, ".cs")))
            {
                throw new InvalidDataException("Orphan golden expectation: " + Path.GetFileName(expected));
            }
        }
        return sources.Select(Path.GetFileNameWithoutExtension).Order(StringComparer.Ordinal).Select(name => name!);
    }

    internal static async Task<GoldenCase> LoadAsync(string stage, string name, string? repositoryRoot = null, CancellationToken cancellationToken = default)
    {
        System.ArgumentNullException.ThrowIfNull(stage);
        if (string.IsNullOrWhiteSpace(name) || name != Path.GetFileName(name) || name is "." or "..")
        {
            throw new ArgumentException("A golden case must be a file name.", nameof(name));
        }
        var ct = cancellationToken == default ? TestContext.CurrentContext.CancellationToken : cancellationToken;
        var root = Path.GetFullPath(repositoryRoot ?? TestRepository.FindRoot());
        var directory = StageDirectory(root, stage);
        var relative = Path.GetRelativePath(root, Path.Combine(directory, name + ".cs"));
        var source = await ReadPlainFileAsync(root, relative, ct);
        var expected = await ReadExpectationAsync(root, Path.ChangeExtension(relative, ".expected"), ct);
        if (expected is null && Environment.GetEnvironmentVariable("SHARPPROOF_UPDATE_GOLDEN") != "1")
        {
            throw new InvalidDataException("Missing paired golden expectation: " + relative.Replace('\\', '/'));
        }
        return new GoldenCase(root, relative, source, expected, Decode(source), expected is null ? "" : Decode(expected.Value));
    }

    internal static async Task CompareAsync(GoldenCase fixture, string actual, CancellationToken cancellationToken = default)
    {
        actual = actual.Replace("\r\n", "\n", StringComparison.Ordinal).TrimEnd('\n') + "\n";
        if (actual.Contains('\r', StringComparison.Ordinal))
        {
            throw new InvalidDataException("Golden output contains a bare carriage return.");
        }
        if (string.Equals(actual, fixture.Expected, StringComparison.Ordinal))
        {
            return;
        }
        if (Environment.GetEnvironmentVariable("SHARPPROOF_UPDATE_GOLDEN") != "1")
        {
            Assert.That(actual, Is.EqualTo(fixture.Expected), fixture.RelativePath.Replace('\\', '/'));
            return;
        }
        var ct = cancellationToken == default ? TestContext.CurrentContext.CancellationToken : cancellationToken;
        await UpdateAsync(fixture, Utf8.GetBytes(actual).ToImmutableArray(), ct);
    }

    private static async Task UpdateAsync(GoldenCase fixture, ImmutableArray<byte> actual, CancellationToken cancellationToken = default)
    {
        if (actual.IsDefault)
        {
            throw new ArgumentException("Array must be initialized.", nameof(actual));
        }
        var sourceRoot = Environment.GetEnvironmentVariable("SHARPPROOF_GOLDEN_SOURCE_ROOT");
        if (string.IsNullOrWhiteSpace(sourceRoot) || !Path.IsPathFullyQualified(sourceRoot))
        {
            throw new InvalidOperationException("Golden updates require SHARPPROOF_GOLDEN_SOURCE_ROOT to point to the original checkout.");
        }
        sourceRoot = Path.GetFullPath(sourceRoot);
        RequireRepository(sourceRoot);
        var expectedRelative = Path.ChangeExtension(fixture.RelativePath, ".expected");
        RequireSame(await ReadPlainFileAsync(fixture.Root, fixture.RelativePath, cancellationToken), fixture.SourceBytes, "Private golden source changed.");
        RequireSame(
            await ReadExpectationAsync(fixture.Root, expectedRelative, cancellationToken),
            fixture.ExpectedBytes,
            "Private golden expectation changed."
        );
        RequireSame(
            await ReadPlainFileAsync(sourceRoot, fixture.RelativePath, cancellationToken),
            fixture.SourceBytes,
            "Original golden source differs from the tested copy."
        );
        RequireSame(
            await ReadExpectationAsync(sourceRoot, expectedRelative, cancellationToken),
            fixture.ExpectedBytes,
            "Original golden expectation differs from the tested copy."
        );
        var expectedPath = PlainPath(sourceRoot, expectedRelative, allowMissingLeaf: true);
        var temporary = expectedPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (
                var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.Asynchronous)
            )
            {
                await stream.WriteAsync(actual.AsMemory(), cancellationToken);
                stream.Flush(flushToDisk: true);
            }
            RequireSame(
                await ReadPlainFileAsync(sourceRoot, fixture.RelativePath, cancellationToken),
                fixture.SourceBytes,
                "Original golden source changed during update."
            );
            RequireSame(
                await ReadExpectationAsync(sourceRoot, expectedRelative, cancellationToken),
                fixture.ExpectedBytes,
                "Original golden expectation changed during update."
            );
            File.Move(temporary, expectedPath, overwrite: true);
            RequireSame(
                await ReadPlainFileAsync(sourceRoot, fixture.RelativePath, cancellationToken),
                fixture.SourceBytes,
                "Original golden source changed during update."
            );
            RequireSame(
                await ReadPlainFileAsync(sourceRoot, expectedRelative, cancellationToken),
                actual,
                "Golden expectation did not persist at the original source root."
            );
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException(
                "Cannot update the paired golden expectation at the original source; it may be read-only: "
                    + expectedRelative.Replace('\\', '/'),
                exception
            );
        }
        finally
        {
            if (File.Exists(temporary))
            {
                File.Delete(temporary);
            }
        }
    }

    private static string StageDirectory(string root, string stage)
    {
        if (stage is not ("lowering" or "worker" or "vc" or "analyzer" or "build-task"))
        {
            throw new ArgumentException("Unknown golden stage.", nameof(stage));
        }
        RequireRepository(root);
        return PlainPath(root, Path.Combine("tests", "golden", stage));
    }

    private static void RequireRepository(string root)
    {
        if (!File.Exists(Path.Combine(root, "SharpProof.slnx")) || !File.Exists(Path.Combine(root, "global.json")))
        {
            throw new DirectoryNotFoundException("The original golden source is not a SharpProof repository.");
        }
    }

    private static async Task<ImmutableArray<byte>> ReadPlainFileAsync(string root, string relative, CancellationToken cancellationToken = default)
    {
        System.ArgumentNullException.ThrowIfNull(relative);
        System.ArgumentNullException.ThrowIfNull(root);
        return (await File.ReadAllBytesAsync(PlainPath(root, relative), cancellationToken)).ToImmutableArray();
    }

    private static async Task<ImmutableArray<byte>?> ReadExpectationAsync(string root, string relative, CancellationToken cancellationToken = default)
    {
        System.ArgumentNullException.ThrowIfNull(relative);
        System.ArgumentNullException.ThrowIfNull(root);
        var path = PlainPath(root, relative, allowMissingLeaf: true);
        if (Directory.Exists(path))
        {
            throw new InvalidDataException("Golden expectation is a directory.");
        }
        return File.Exists(path)
            ? (await File.ReadAllBytesAsync(path, cancellationToken)).ToImmutableArray()
            : null;
    }

    private static string PlainPath(string root, string relative, bool allowMissingLeaf = false)
    {
        System.ArgumentNullException.ThrowIfNull(relative);
        root = Path.GetFullPath(root);
        var path = Path.GetFullPath(Path.Combine(root, relative));
        if (!path.StartsWith(root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.Ordinal))
        {
            throw new InvalidDataException("Golden path escapes its source root.");
        }
        var current = path;
        while (true)
        {
            if (new FileInfo(current).LinkTarget != null)
            {
                throw new InvalidDataException("Golden paths must not contain symbolic links.");
            }
            if (
                !(allowMissingLeaf && current == path && !File.Exists(current) && !Directory.Exists(current))
                && (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0
            )
            {
                throw new InvalidDataException("Golden paths must not contain symbolic links.");
            }
            if (string.Equals(current, root, StringComparison.Ordinal))
            {
                return path;
            }
            current = Path.GetDirectoryName(current) ?? throw new InvalidDataException("Golden path escapes its source root.");
        }
    }

    private static void RequireSame(ImmutableArray<byte>? actual, ImmutableArray<byte>? expected, string message)
    {
        System.ArgumentNullException.ThrowIfNull(message);
        if (actual.HasValue && actual.Value.IsDefault)
        {
            throw new ArgumentException("Array must be initialized.", nameof(actual));
        }
        if (expected.HasValue && expected.Value.IsDefault)
        {
            throw new ArgumentException("Array must be initialized.", nameof(expected));
        }
        if (
            actual.HasValue != expected.HasValue
            || actual.HasValue && !actual.Value.AsSpan().SequenceEqual(expected.GetValueOrDefault().AsSpan())
        )
        {
            throw new InvalidDataException(message);
        }
    }

    private static string Decode(ImmutableArray<byte> bytes)
    {
        if (bytes.IsDefault)
        {
            throw new System.ArgumentNullException(nameof(bytes));
        }
        var text = Utf8.GetString(bytes.AsSpan());
        if (text.Contains('\r', StringComparison.Ordinal) || text.StartsWith('\uFEFF'))
        {
            throw new InvalidDataException("Golden files require UTF-8 without BOM and LF line endings.");
        }
        return text;
    }
}

internal sealed class GoldenCase(
    string root,
    string relativePath,
    ImmutableArray<byte> sourceBytes,
    ImmutableArray<byte>? expectedBytes,
    string source,
    string expected
)
{
    internal string Root { get; } = (root ?? throw new System.ArgumentNullException(nameof(root)));
    internal string RelativePath { get; } = (relativePath ?? throw new System.ArgumentNullException(nameof(relativePath)));
    internal ImmutableArray<byte> SourceBytes { get; } =
        sourceBytes.IsDefault ? throw new System.ArgumentNullException(nameof(sourceBytes)) : sourceBytes;
    internal ImmutableArray<byte>? ExpectedBytes { get; } =
        expectedBytes.HasValue && expectedBytes.Value.IsDefault
            ? throw new ArgumentException("Array must be initialized.", nameof(expectedBytes))
            : expectedBytes;
    internal string Source { get; } = (source ?? throw new System.ArgumentNullException(nameof(source)));
    internal string Expected { get; } = (expected ?? throw new System.ArgumentNullException(nameof(expected)));
}
