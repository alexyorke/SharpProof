using System.Collections.Immutable;
using System.Text.Json;
using NUnit.Framework;
using SharpProof.Gates.Corpus;

namespace SharpProof.Gates.Test;

[TestFixture]
[Platform("Linux")]
[Parallelizable(ParallelScope.Children)]
public sealed class GatesCommandWorkflowTests : IDisposable
{
    private TempDirectory? repository;
    private string? runtimeDirectory;

    [OneTimeSetUp]
    public void CopyOrdinaryBuiltExecutableIntoAnIsolatedRepository()
    {
        repository = CreateIsolatedRepository(out runtimeDirectory);
    }

    private static TempDirectory CreateIsolatedRepository(out string runtimeDir)
    {
        var temp = new TempDirectory("SharpProof-gates-command-");
        try
        {
            runtimeDir = CopyRuntime(temp.FullName);
            var root = RepositoryLayout.FindRoot();
            CopyDirectory(
                Path.Combine(root, "tests/SharpProof.Gates", "Corpus"),
                Path.Combine(temp.FullName, "tests/SharpProof.Gates", "Corpus")
            );
            return temp;
        }
        catch
        {
            temp.Dispose();
            throw;
        }
    }

    private static string CopyRuntime(string targetRoot)
    {
        ArgumentNullException.ThrowIfNull(targetRoot);
        // Outside the CI container, SharpProof only loads Z3 from its package layout.
        var runtimeDir = Path.Combine(targetRoot, "tools", "net10");
        var builtDirectory = Path.GetDirectoryName(typeof(CorpusGate).Assembly.Location)!;
        CopyDirectory(builtDirectory, runtimeDir);
        foreach (var folder in (string[])["native", "shared"])
        {
            var source = Path.Combine(Path.GetDirectoryName(builtDirectory)!, folder);
            if (Directory.Exists(source))
            {
                CopyDirectory(source, Path.Combine(targetRoot, "tools", folder));
            }
        }
        var root = RepositoryLayout.FindRoot();
        File.Copy(Path.Combine(root, "SharpProof.slnx"), Path.Combine(targetRoot, "SharpProof.slnx"));
        File.Copy(Path.Combine(root, "global.json"), Path.Combine(targetRoot, "global.json"));
        return runtimeDir;
    }

    [OneTimeTearDown]
    public void Dispose()
    {
        repository?.Dispose();
        repository = null;
        GC.SuppressFinalize(this);
    }

    [Test]
    public async Task UnknownCommandReturnsTheDocumentedUsageStatus()
    {
        var result = await RunAsync(["ordinary-unknown-command"]);

        Assert.That(result.ExitCode, Is.EqualTo(2));
        Assert.That(result.Output, Is.Empty);
        Assert.That(result.Error, Does.StartWith("Usage: SharpProof.Gates [corpus|corpus-update|"));
    }

    [Test]
    public async Task UnsupportedOracleArgumentsReturnAnActionableError()
    {
        var result = await RunAsync(["exception-oracle", "--unknown", "1"]);

        Assert.That(result.ExitCode, Is.EqualTo(1));
        Assert.That(result.Output, Is.Empty);
        Assert.That(result.Error, Does.Contain("Use exception-oracle, allocation-oracle, purity-oracle, capability-oracle or"));
    }

    [Test]
    public async Task NonNumericOracleLimitReturnsAConversionError()
    {
        var result = await RunAsync(["exception-oracle", "--limit", "ordinary-text"]);

        Assert.That(result.ExitCode, Is.EqualTo(1));
        Assert.That(result.Output, Is.Empty);
        Assert.That(result.Error, Does.StartWith("System.FormatException:"));
        Assert.That(result.Error, Does.Contain("ordinary-text"));
    }

    [TestCase("exception-oracle", "DoesNotThrow")]
    [TestCase("allocation-oracle", "ZeroAllocations")]
    [TestCase("purity-oracle", "EnforcePure")]
    [TestCase("capability-oracle", "AllowedCapabilities")]
    [TestCase("effectcontract-oracle", "EffectContract")]
    public async Task LimitedOrdinaryOracleCommandReportsItsActualSelectedUniverse(string command, string contract)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(contract);

        var result = await RunAsync([command, "--limit", "1"]);

        Assert.That(result.ExitCode, Is.Zero, result.Error);
        Assert.That(result.Error, Is.Empty);

        using var document = JsonDocument.Parse(result.Output);
        var report = document.RootElement;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(report.GetProperty("ContractKind").GetString(), Is.EqualTo(contract));
            Assert.That(report.GetProperty("UniverseMethodCount").GetInt32(), Is.EqualTo(500));
            Assert.That(report.GetProperty("CheckedMethodCount").GetInt32(), Is.EqualTo(1));
            Assert.That(report.GetProperty("Exhaustive").GetBoolean(), Is.False);
            Assert.That(report.GetProperty("Passed").GetBoolean(), Is.True);
            Assert.That(report.GetProperty("Rows").GetArrayLength(), Is.EqualTo(1));
            Assert.That(report.GetProperty("Rows")[0].GetProperty("MethodId").GetString(), Is.EqualTo("OSS0001"));
        }
    }

    internal static async Task<CorpusGateResult> RunDefaultCorpusCommandAsync()
    {
        using var isolatedRepository = CreateIsolatedRepository(out var runtimeDir);
        var result = await RunAsync([], isolatedRepository.FullName, runtimeDir);

        Assert.That(result.ExitCode, Is.Zero, result.Error);
        Assert.That(result.Error, Does.StartWith("Corpus gate wall time: "));
        Assert.That(result.Error, Does.Contain("Corpus source nodatime: 100 methods, "));

        using var document = JsonDocument.Parse(result.Output);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(document.RootElement.GetProperty("Passed").GetBoolean(), Is.True);
            Assert.That(document.RootElement.GetProperty("CaseCount").GetInt32(), Is.EqualTo(762));
        }

        return document.RootElement.Deserialize<CorpusGateResult>()!;
    }

    internal static async Task RunCorpusUpdateCommandAsync(string targetRoot)
    {
        ArgumentNullException.ThrowIfNull(targetRoot);
        var result = await RunAsync(["corpus-update"], targetRoot, CopyRuntime(targetRoot));

        Assert.That(result.ExitCode, Is.Zero, result.Error);
        Assert.That(result.Error, Is.Empty);
        Assert.That(result.Output, Is.EqualTo("Updated the canonical corpus snapshot." + Environment.NewLine));
    }

    private Task<GateProcessResult> RunAsync(ImmutableArray<string> arguments)
    {
        return RunAsync(arguments, repository!.FullName, runtimeDirectory!);
    }

    private static Task<GateProcessResult> RunAsync(ImmutableArray<string> arguments, string workingDirectory, string runtimeDir)
    {
        if (arguments.IsDefault)
        {
            throw new System.ArgumentNullException(nameof(arguments));
        }
        var start = GateProcess.CreateCaptured("dotnet", workingDirectory);
        start.ArgumentList.Add("exec");
        start.ArgumentList.Add("--runtimeconfig");
        start.ArgumentList.Add(Path.Combine(runtimeDir, "SharpProof.Gates.Tests.runtimeconfig.json"));
        start.ArgumentList.Add("--depsfile");
        start.ArgumentList.Add(Path.Combine(runtimeDir, "SharpProof.Gates.Tests.deps.json"));
        start.ArgumentList.Add(Path.Combine(runtimeDir, "SharpProof.Gates.dll"));
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }
        start.Environment.Remove(OpenSourceCorpusImporter.SourceEnvironmentVariable);
        return GateProcess.RunCapturedAsync(start, TestContext.CurrentContext.CancellationToken);
    }

    private static void CopyDirectory(string source, string destination)
    {
        ArgumentNullException.ThrowIfNull(destination);
        ArgumentNullException.ThrowIfNull(source);
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(destination, Path.GetRelativePath(source, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target);
        }
    }
}
