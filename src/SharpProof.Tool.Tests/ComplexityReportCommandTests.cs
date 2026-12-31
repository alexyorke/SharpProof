using NUnit.Framework;

namespace SharpProof.Tool.Test;

[TestFixture]
public sealed class ComplexityReportCommandTests
{
    [Test]
    public async Task ReportBuildsWithComplexityPropertyAndSucceedsWhenReportExists()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var root = Directory.CreateTempSubdirectory("sharpproof-report-");
        try
        {
            var project = Path.Combine(root.FullName, "App.csproj");
            await File.WriteAllTextAsync(project, "<Project />", ct);
            var report = Path.Combine(root.FullName, "complexity.html");
            string[]? captured = null;
            var result = await ReportCommand.RunAsync(
                project, "Release", "net10.0", report, true,
                async (_, _, _, token, args) =>
                {
                    captured = args;
                    await File.WriteAllTextAsync(report, "<html />", token);
                    return (0, "ok");
                },
                ct);
            Assert.That(result.ExitCode, Is.Zero, result.Message);
            Assert.That(captured, Does.Contain("-p:SharpProofComplexityReportFile=" + Path.GetFullPath(report)));
            Assert.That(captured, Does.Contain("--no-restore"));
            Assert.That(result.Message, Does.Contain("Complexity report written to"));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Test]
    public async Task ReportFailsWhenBuildProducesNoReport()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var root = Directory.CreateTempSubdirectory("sharpproof-report-missing-");
        try
        {
            var project = Path.Combine(root.FullName, "App.csproj");
            await File.WriteAllTextAsync(project, "<Project />", ct);
            var report = Path.Combine(root.FullName, "complexity.html");
            var result = await ReportCommand.RunAsync(
                project, null, null, report, false,
                static (_, _, _, _, _) => Task.FromResult((0, "ok")),
                ct);
            Assert.That(result.ExitCode, Is.EqualTo(1));
            Assert.That(result.Message, Does.Contain("No complexity report was produced"));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }
}
