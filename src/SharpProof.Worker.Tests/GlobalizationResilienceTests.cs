using System.Collections.Immutable;
using System.Globalization;
using System.Reflection;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using NUnit.Framework;
using SharpProof.CompilerArtifact;
using SharpProof.CompilerCollector;
using SharpProof.Host;
using SharpProof.Worker.Launcher;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
[NonParallelizable]
public sealed class GlobalizationResilienceTests
{
    private const string UnicodeDirectorySuffix = "JÃ¶rg å±±ç”°/my project";

    private static readonly ImmutableArray<string> TestedCultures = [string.Empty, "tr-TR", "de-DE", "ar-SA", "th-TH"];

    private const string VerificationSource = """
        using SharpProof.Attributes;

        public static class Subject
        {
            public static int ProvenShift(int value)
            {
                Contract.Requires(value >= -100 && value <= 100);
                Contract.Ensures(Contract.Result<int>() == value + 1);
                return value + 1;
            }

            public static int RefutedShift(int value)
            {
                Contract.Requires(value >= -100 && value <= 100);
                Contract.Ensures(Contract.Result<int>() == value + 2);
                return value + 1;
            }

            public static double ScalePositive(double factor)
            {
                Contract.Requires(factor >= 1.5 && factor <= 10.5);
                Contract.Ensures(Contract.Result<double>() >= 1.5);
                return factor;
            }
        }
        """;

    [Test]
    public async Task WorkerVerificationAndSarifOutputRemainInvariantAcrossCulturesAndUnicodePaths()
    {
        var baseline = await RunUnderCultureAsync(CultureInfo.InvariantCulture, () =>
            VerifyWithUnicodePathAsync(TestContext.CurrentContext.CancellationToken)
        );

        Assert.That(baseline.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));
        Assert.That(baseline.Outcomes.Count(static o => o == WorkerClaimOutcome.Proven), Is.EqualTo(1));
        Assert.That(baseline.Outcomes.Count(static o => o == WorkerClaimOutcome.Refuted), Is.EqualTo(1));
        Assert.That(baseline.Outcomes.Length, Is.EqualTo(3));
        Assert.That(baseline.SarifUri, Does.Contain("J%C3%B6rg%20%E5%B1%B1%E7%94%B0/my%20project/Program.cs"));

        foreach (var cultureName in TestedCultures.Skip(1))
        {
            var culture = TryGetCulture(cultureName);
            if (culture is null)
            {
                continue;
            }

            var actual = await RunUnderCultureAsync(culture, () =>
                VerifyWithUnicodePathAsync(TestContext.CurrentContext.CancellationToken)
            );

            Assert.That(actual.RunStatus, Is.EqualTo(baseline.RunStatus), $"RunStatus differed under culture '{cultureName}'.");
            Assert.That(actual.Outcomes, Is.EqualTo(baseline.Outcomes), $"Claim outcomes differed under culture '{cultureName}'.");
            Assert.That(actual.SarifUri, Is.EqualTo(baseline.SarifUri), $"SARIF URI differed under culture '{cultureName}'.");
        }
    }

    [Test]
    public async Task WorkerChildProcessExecutesCleanlyUnderInvariantGlobalizationMode()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        using var temporary = new TempDirectory("sharp-worker-invariant-");
        var unicodeProjectDir = Path.Combine(temporary.FullName, "JÃ¶rg å±±ç”°", "my project");
        Directory.CreateDirectory(unicodeProjectDir);
        var sourceFile = Path.Combine(unicodeProjectDir, "Program.cs");

        const string source = """
            using SharpProof.Attributes;
            public static class InvariantSubject
            {
                public static int Next(int value)
                {
                    Contract.Requires(value >= 0 && value < 100);
                    Contract.Ensures(Contract.Result<int>() == value + 1);
                    return value + 1;
                }
            }
            """;

        var compilation = TestCompilation.CreateExact("InvariantWorkerTest", [(sourceFile, source)]);
        CompilationAssert.NoErrors(compilation);
        using var pe = new MemoryStream();

        Assert.That(compilation.Emit(pe).Success, Is.True);

        var artifact = CompilerManifestArtifactProducer.Create(
            compilation,
            unicodeProjectDir,
            "net10.0",
            WorkerFeatureSet.All,
            new ClaimManifestBuilder(compilation, WorkerFeatureSet.All, ct).Build(),
            WorkerBudgets.DefaultMaximumExpressionDepth,
            ct
        );

        var manifestPath = Path.Combine(unicodeProjectDir, "compiler-manifest.json");
        var requestPath = Path.Combine(unicodeProjectDir, "request.json");
        var resultPath = Path.Combine(unicodeProjectDir, "result.json");
        var sarifPath = Path.Combine(unicodeProjectDir, "result.sarif");
        await File.WriteAllTextAsync(manifestPath, CompilerManifestArtifactJson.Serialize(artifact, ct), ct).ConfigureAwait(false);

        var workerAssembly = ResolveRunnableWorkerAssembly();

        Assert.That(File.Exists(workerAssembly), Is.True, $"Missing runnable worker assembly: {workerAssembly}");

        var dotnetHost = Environment.ProcessPath ?? throw new InvalidOperationException("Current dotnet host path unavailable.");
        var startInfo = ProcessRunner.CreateStartInfo(
            unicodeProjectDir,
            dotnetHost,
            [
                workerAssembly,
                WorkerInvocationArguments.Command,
                WorkerInvocationArguments.RequestOption,
                requestPath,
                WorkerInvocationArguments.ResultOption,
                resultPath,
                "--compiler-manifest",
                manifestPath,
                "--verify-policy",
                "require-proven",
                "--assumption-policy",
                "error",
                "--publish-request",
                Path.Combine(unicodeProjectDir, "pub-request.json"),
                "--publish-result",
                Path.Combine(unicodeProjectDir, "pub-result.json"),
                "--publish-compiler-manifest",
                Path.Combine(unicodeProjectDir, "pub-manifest.json"),
                "--publish-sarif",
                sarifPath,
            ]
        );
        TrustedChildEnvironment.Apply(startInfo, dotnetHost, name =>
            string.Equals(name, "DOTNET_SYSTEM_GLOBALIZATION_INVARIANT", StringComparison.Ordinal)
                ? "1"
                : Environment.GetEnvironmentVariable(name)
        );

        Assert.That(startInfo.Environment["DOTNET_SYSTEM_GLOBALIZATION_INVARIANT"], Is.EqualTo("1"));

        var run = await ProcessRunner.RunCapturedAsync(startInfo, ct).ConfigureAwait(false);

        Assert.That(run.ExitCode, Is.Zero, run.CombinedOutput);
        Assert.That(File.Exists(resultPath), Is.True, "Worker must write result.json under invariant globalization.");
        Assert.That(File.Exists(sarifPath), Is.True, "Worker must write SARIF under invariant globalization.");

        var response = WorkerProtocolJson.DeserializeResponse(await File.ReadAllTextAsync(resultPath, ct).ConfigureAwait(false));

        Assert.That(response, Is.Not.Null);
        Assert.That(response!.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));
        Assert.That(response.ClaimResults.Single().Outcome, Is.EqualTo(WorkerClaimOutcome.Proven));
    }

    private static async Task<VerificationSnapshot> VerifyWithUnicodePathAsync(CancellationToken cancellationToken)
    {
        const string projectDir = "/workspace";
        var sourcePath = projectDir + "/" + UnicodeDirectorySuffix + "/Program.cs";
        var compilation = TestCompilation.CreateExact("GlobalizationWorkerFixture", [(sourcePath, VerificationSource)]);
        CompilationAssert.NoErrors(compilation);
        using var pe = new MemoryStream();
        Assert.That(compilation.Emit(pe, cancellationToken: cancellationToken).Success, Is.True);

        var artifact = CompilerManifestArtifactProducer.Create(
            compilation,
            projectDir,
            "net10.0",
            WorkerFeatureSet.All,
            new ClaimManifestBuilder(compilation, WorkerFeatureSet.All, cancellationToken).Build(),
            WorkerBudgets.DefaultMaximumExpressionDepth,
            cancellationToken
        );

        using var project = await ShadowTestProject.CreateAsync(artifact, cacheEnabled: false);
        var response = await WorkerHost.VerifyAsync(project.Request, cancellationToken, project.Snapshot).ConfigureAwait(false);
        var sarifText = SarifProjection.Serialize(project.Request, response, projectDir);
        using var sarifDocument = JsonDocument.Parse(sarifText);
        var uri = sarifDocument
            .RootElement.GetProperty("runs")[0]
            .GetProperty("results")[0]
            .GetProperty("locations")[0]
            .GetProperty("physicalLocation")
            .GetProperty("artifactLocation")
            .GetProperty("uri")
            .GetString()
            ?? string.Empty;

        var outcomes = response
            .ClaimResults.OrderBy(static c => c.ClaimId, StringComparer.Ordinal)
            .Select(static c => c.Outcome)
            .ToImmutableArray();

        return new VerificationSnapshot(response.RunStatus, outcomes, uri);
    }

    private static CultureInfo? TryGetCulture(string name)
    {
        try
        {
            return CultureInfo.GetCultureInfo(name);
        }
        catch (CultureNotFoundException)
        {
            return null;
        }
    }

    private static async Task<T> RunUnderCultureAsync<T>(CultureInfo culture, Func<Task<T>> action)
    {
        var previousCulture = CultureInfo.CurrentCulture;
        var previousUiCulture = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentCulture = culture;
            CultureInfo.CurrentUICulture = culture;
            return await action().ConfigureAwait(false);
        }
        finally
        {
            CultureInfo.CurrentCulture = previousCulture;
            CultureInfo.CurrentUICulture = previousUiCulture;
        }
    }

    private static string ResolveRunnableWorkerAssembly()
    {
        var configuration = typeof(SharpProofWorker).Assembly.GetCustomAttribute<AssemblyConfigurationAttribute>()?.Configuration
            ?? "Release";
        return Path.Combine(
            TestRepository.FindRoot(),
            "src",
            "SharpProof.Worker",
            "bin",
            configuration,
            "net10.0",
            "SharpProof.Worker.dll"
        );
    }

    private sealed record VerificationSnapshot(WorkerRunStatus RunStatus, ImmutableArray<WorkerClaimOutcome> Outcomes, string SarifUri);
}
