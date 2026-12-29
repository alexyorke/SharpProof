using NUnit.Framework;
using SharpProof.Gates.Corpus;

namespace SharpProof.Gates.Test;

[TestFixture]
[Platform("Linux")]
public sealed class OrdinaryDirectoryAccessWorkflowTests
{
    [Test]
    [System.Runtime.Versioning.SupportedOSPlatform("linux")]
    public async Task UnavailableOwnedDirectoryLookupKeepsTheContainedLexicalPath()
    {
        using var temporary = new TempDirectory("SharpProof-directory-access-");
        var directory = Path.Combine(temporary.FullName, "ordinary-source");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "ordinary.cs");
        const string source = "public static class OrdinarySource { public static int Value() => 37; }\n";
        await File.WriteAllTextAsync(path, source, TestContext.CurrentContext.CancellationToken);
        var fullPath = Path.GetFullPath(path);

        Assert.That(OpenSourceCorpusCatalog.ResolvePath(path), Is.EqualTo(fullPath));

        var originalMode = File.GetUnixFileMode(directory);
        try
        {
            File.SetUnixFileMode(
                directory,
                originalMode & ~(UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)
            );
            await Assert.ThrowsAsync<UnauthorizedAccessException>(async () => await File.ReadAllTextAsync(path, TestContext.CurrentContext.CancellationToken));

            Assert.That(OpenSourceCorpusCatalog.ResolvePath(path), Is.EqualTo(fullPath));
            Assert.DoesNotThrow(() => OpenSourceCorpusCatalog.EnsureContained(temporary.FullName, path));
        }
        finally
        {
            File.SetUnixFileMode(directory, originalMode);
        }

        Assert.That(await File.ReadAllTextAsync(path, TestContext.CurrentContext.CancellationToken), Is.EqualTo(source));
        Assert.That(OpenSourceCorpusCatalog.ResolvePath(path), Is.EqualTo(fullPath));
    }
}
