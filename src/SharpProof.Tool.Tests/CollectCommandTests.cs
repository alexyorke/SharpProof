using System.Text;
using NUnit.Framework;
using SharpProof.Tool;

namespace SharpProof.Tool.Tests;

[TestFixture]
public sealed class CollectCommandTests
{
    [Test]
    public async Task CollectEmitsValidatedManifestExportAndCaptureSealFromResponseFile()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var root = Path.Combine(Path.GetTempPath(), "sharpproof-collect-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var sourcePath = Path.Combine(root, "Subject.cs");
            await File.WriteAllTextAsync(
                sourcePath,
                """
                #if ENABLE_CONTRACT
                using SharpProof.Attributes;
                public static class Subject
                {
                    public static long Identity(long x)
                    {
                        Contract.Ensures(Contract.Result<long>() == x);
                        return x;
                    }
                }
                #endif
                """,
                new UTF8Encoding(false),
                ct);

            var manifestPath = Path.Combine(root, "out", "compiler-manifest.json");
            var exportPath = Path.Combine(root, "out", "contracts-export.json");
            var captureRequestPath = Path.Combine(root, "capture.request");
            var nonce = Guid.NewGuid().ToString("N");
            await File.WriteAllTextAsync(captureRequestPath, nonce, new UTF8Encoding(false), ct);

            var rspPath = Path.Combine(root, "collect.rsp");
            var references = new[]
            {
                typeof(object).Assembly.Location,
                Path.Combine(Path.GetDirectoryName(typeof(CollectCommand).Assembly.Location)!, "SharpProof.Attributes.dll"),
                Path.Combine(Path.GetDirectoryName(typeof(object).Assembly.Location)!, "System.Runtime.dll")
            }.Where(File.Exists).Distinct(StringComparer.Ordinal).ToArray();

            var rspLines = new List<string>
            {
                "# Out-of-process Roslyn 4.14 collector response file",
                "--output", manifestPath,
                "--assembly-name", "LegacySubject",
                "--target-framework", "net472",
                "--project-directory", root,
                "--capture-request", captureRequestPath,
                "--contracts-export", exportPath,
                "--max-expression-depth", "32",
                "--trust-exception-messages",
                "--define", "ENABLE_CONTRACT;DEBUG",
                "--source", sourcePath
            };
            foreach (var reference in references)
            {
                rspLines.Add("--reference");
                rspLines.Add(reference);
            }
            await File.WriteAllLinesAsync(rspPath, rspLines, new UTF8Encoding(false), ct);

            using var stdout = new StringWriter();
            using var stderr = new StringWriter();
            var exitCode = await DeveloperCommands.RunAsync(["collect", "@" + rspPath], stdout, stderr, ct);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(exitCode, Is.Zero, stderr.ToString());
                Assert.That(File.Exists(manifestPath), Is.True);
                Assert.That(File.Exists(exportPath), Is.True);
                Assert.That(File.Exists(captureRequestPath + ".completed"), Is.True);
                Assert.That(await File.ReadAllTextAsync(captureRequestPath + ".completed", ct), Is.EqualTo(nonce));
                Assert.That(stdout.ToString(), Does.Contain("out-of-process Roslyn 4.14"));
                Assert.That(await File.ReadAllTextAsync(manifestPath, ct), Does.Contain("LegacySubject"));
            }
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Test]
    public async Task CollectRejectsMixedLanguagesAndMalformedVisualBasicOptions()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        string[] common = ["collect", "--output", "invalid.json", "--assembly-name", "Bad", "--source"];
        Assert.That(await DeveloperCommands.RunAsync([.. common, "First.vb", "--source", "Second.cs"], stdout, stderr, ct), Is.EqualTo(2));
        Assert.That(await DeveloperCommands.RunAsync([.. common, "First.cs", "--root-namespace", "App"], stdout, stderr, ct), Is.EqualTo(2));
        Assert.That(await DeveloperCommands.RunAsync([.. common, "First.vb", "--define", "X=)"], stdout, stderr, ct), Is.EqualTo(2));
    }

    [Test]
    public async Task CollectRejectsInvalidOptionsMissingRequiredArgsAndBadNonce()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();

        Assert.That(await DeveloperCommands.RunAsync(["collect"], stdout, stderr, ct), Is.EqualTo(2));
        Assert.That(await DeveloperCommands.RunAsync(["collect", "--unknown"], stdout, stderr, ct), Is.EqualTo(2));
        Assert.That(await DeveloperCommands.RunAsync(["collect", "--output"], stdout, stderr, ct), Is.EqualTo(2));
        Assert.That(await DeveloperCommands.RunAsync(["collect", "--max-expression-depth", "0"], stdout, stderr, ct), Is.EqualTo(2));

        var root = Path.Combine(Path.GetTempPath(), "sharpproof-collect-bad-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var sourcePath = Path.Combine(root, "Empty.cs");
            await File.WriteAllTextAsync(sourcePath, "public class C {}", ct);
            var badCapture = Path.Combine(root, "bad.request");
            await File.WriteAllTextAsync(badCapture, "not-a-guid", ct);
            var outPath = Path.Combine(root, "manifest.json");

            var exitCode = await DeveloperCommands.RunAsync(
                ["collect", "--output", outPath, "--assembly-name", "Bad", "--source", sourcePath, "--capture-request", badCapture],
                stdout,
                stderr,
                ct);
            Assert.That(exitCode, Is.EqualTo(2));
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }
}
