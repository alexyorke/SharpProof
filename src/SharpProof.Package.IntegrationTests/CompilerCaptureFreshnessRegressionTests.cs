using System.Collections.Immutable;
using NUnit.Framework;
using SharpProof.Worker.Protocol;
using ConsumerProject = SharpProof.Package.Test.WorkerMsBuildIntegrationTests.ConsumerProject;

namespace SharpProof.Package.Test;

[TestFixture]
public sealed class CompilerCaptureFreshnessRegressionTests
{
    private const string PureSource =
        "using SharpProof.Attributes; public static class Subject { public static int State; [EnforcePure] public static int Target() => 0; }";
    private const string ImpureSource =
        "using SharpProof.Attributes; public static class Subject { public static int State; [EnforcePure] public static int Target() { State++; return State; } }";

    [Test]
    public async Task DisabledCollectorCannotPublishPriorProofForEditedImpureSource()
    {
        using var consumer = await ConsumerProject.CreateAsync(PureSource);
        var first = await consumer.BuildWithAnalyzersAsync([]);
        await TestContext.Out.WriteLineAsync("FIRST BUILD\n" + first.Output);

        Assert.That(first.ExitCode, Is.Zero, first.Output);

        var firstResult = await consumer.ReadResultAsync();

        Assert.That(firstResult.ClaimResults.Single().Outcome, Is.EqualTo(WorkerClaimOutcome.Proven));

        var firstManifest = (await File.ReadAllBytesAsync(consumer.CompilerManifestPath, TestContext.CurrentContext.CancellationToken)).ToImmutableArray();
        string Digest(ImmutableArray<byte> bytes)
        {
            if (bytes.IsDefault)
            {
                throw new ArgumentNullException(nameof(bytes));
            }
            return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes.AsSpan()));
        }
        await TestContext.Out.WriteLineAsync(
            "First source SHA256: "
                + Digest((await File.ReadAllBytesAsync(consumer.SourcePath, TestContext.CurrentContext.CancellationToken)).ToImmutableArray())
        );
        await TestContext.Out.WriteLineAsync("First manifest SHA256: " + Digest(firstManifest));
        await TestContext.Out.WriteLineAsync(
            "First result SHA256: " + Digest((await File.ReadAllBytesAsync(consumer.ResultPath, TestContext.CurrentContext.CancellationToken)).ToImmutableArray())
        );
        await TestContext.Out.WriteLineAsync(
            "First assembly SHA256: "
                + Digest(
                    (
                        await File.ReadAllBytesAsync(consumer.CompilerOutputPath("target"), TestContext.CurrentContext.CancellationToken)
                    ).ToImmutableArray()
                )
        );
        await File.WriteAllTextAsync(consumer.SourcePath, ImpureSource, new System.Text.UTF8Encoding(false), TestContext.CurrentContext.CancellationToken);
        var second = await consumer.BuildWithAnalyzersAsync([("RunAnalyzersDuringBuild", "false")]);
        await TestContext.Out.WriteLineAsync("SECOND BUILD\n" + second.Output);
        var assemblyPath = consumer.CompilerOutputPath("intermediate");
        var runtime = new System.Runtime.Loader.AssemblyLoadContext("IncrementalPackageAuditRuntime", isCollectible: true);
        try
        {
            using var stream = File.OpenRead(assemblyPath);
            var subject = runtime.LoadFromStream(stream).GetType("Subject")!;
            Assert.That(
                subject.GetMethod("Target")!.Invoke(null, null),
                Is.EqualTo(1),
                "Compiled second-build CLR body must be the edited impure source."
            );
            Assert.That(subject.GetField("State")!.GetValue(null), Is.EqualTo(1));
        }
        finally
        {
            runtime.Unload();
        }
        var secondResult = File.Exists(consumer.ResultPath)
            ? WorkerProtocolJson.DeserializeResponse(await File.ReadAllTextAsync(consumer.ResultPath, TestContext.CurrentContext.CancellationToken))
            : null;
        await TestContext.Out.WriteLineAsync(
            "Manifest unchanged: "
                + firstManifest.SequenceEqual((await File.ReadAllBytesAsync(consumer.CompilerManifestPath, TestContext.CurrentContext.CancellationToken)).ToImmutableArray())
        );
        await TestContext.Out.WriteLineAsync("Second outcome: " + secondResult?.ClaimResults.Single().Outcome);
        await TestContext.Out.WriteLineAsync(
            "Second source SHA256: "
                + Digest((await File.ReadAllBytesAsync(consumer.SourcePath, TestContext.CurrentContext.CancellationToken)).ToImmutableArray())
        );
        await TestContext.Out.WriteLineAsync(
            "Second manifest SHA256: " + Digest((await File.ReadAllBytesAsync(consumer.CompilerManifestPath, TestContext.CurrentContext.CancellationToken)).ToImmutableArray())
        );
        if (secondResult != null)
        {
            await TestContext.Out.WriteLineAsync(
                "Second result SHA256: " + Digest((await File.ReadAllBytesAsync(consumer.ResultPath, TestContext.CurrentContext.CancellationToken)).ToImmutableArray())
            );
        }
        await TestContext.Out.WriteLineAsync(
            "Second assembly SHA256: " + Digest((await File.ReadAllBytesAsync(assemblyPath, TestContext.CurrentContext.CancellationToken)).ToImmutableArray())
        );

        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                second.ExitCode,
                Is.Not.Zero,
                "Verification must fail closed when the compiler collector is disabled after editing source."
            );
            Assert.That(
                secondResult?.ClaimResults.Single().Outcome,
                Is.Not.EqualTo(WorkerClaimOutcome.Proven),
                "The edited method writes static state and cannot retain its earlier pure proof."
            );
        }
    }
}
