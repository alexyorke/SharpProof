using System.Collections.Immutable;
using System.Runtime.Loader;
using System.Text;
using NUnit.Framework;
using SharpProof.CompilerArtifact;
using SharpProof.CompilerCollector;
using SharpProof.Smt;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class FloatingPredicateApproximationControlAuditTests
{
    [TestCase("double", false)]
    [TestCase("double", true)]
    [TestCase("float", false)]
    [TestCase("float", true)]
    public async Task IndependentResultTautologyRemainsProven(string valueType, bool inequality)
    {
        ArgumentNullException.ThrowIfNull(valueType);

        var comparison = inequality ? "!=" : "==";
        var source = CreateSource(valueType + " value", "", "var copy = value; var ignored = value " + comparison + " copy; return true;");
        object witness = valueType == "double" ? (object)double.NaN : float.NaN;
        await ObserveAndVerifyAsync(valueType + "-independent-" + (inequality ? "neq" : "eq"), source, [witness]);
    }

    [TestCase("double", false)]
    [TestCase("double", true)]
    [TestCase("float", false)]
    [TestCase("float", true)]
    public async Task UnreachableFloatingComparisonRemainsProven(string valueType, bool inequality)
    {
        ArgumentNullException.ThrowIfNull(valueType);

        var comparison = inequality ? "!=" : "==";
        var source = CreateSource(
            valueType + " value, bool compare",
            "!compare",
            "var copy = value; if (compare) return value " + comparison + " copy; return true;"
        );
        object witness = valueType == "double" ? (object)double.NaN : float.NaN;
        await ObserveAndVerifyAsync(valueType + "-unreachable-" + (inequality ? "neq" : "eq"), source, [witness, false]);
    }

    [Test]
    public async Task SupportedReferenceCopyEqualityRemainsProven()
    {
        var source = CreateSource("object value", "", "var copy = value; return value == copy;");
        await ObserveAndVerifyAsync("object-copy-eq", source, [new object()]);
    }

    private static string CreateSource(string parameters, string requires, string body)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(parameters);
        ArgumentNullException.ThrowIfNull(requires);
        return "#undef SHARPPROOF_CONTRACTS\nusing SharpProof.Attributes;\npublic static class Subject {\n"
            + "    public static bool Target("
            + parameters
            + ") {\n"
            + (requires.Length == 0 ? "" : "        Contract.Requires(" + requires + ");\n")
            + "        Contract.Ensures(Contract.Result<bool>());\n"
            + "        "
            + body
            + "\n    }\n}\n";
    }

    private static async Task ObserveAndVerifyAsync(string scenario, string source, ImmutableArray<object?> witnesses)
    {
        if (witnesses.IsDefault)
        {
            throw new ArgumentNullException(nameof(witnesses));
        }
        ArgumentNullException.ThrowIfNull(scenario);
        ArgumentNullException.ThrowIfNull(source);
        var repository = Environment.GetEnvironmentVariable("SHARPPROOF_REPO_ROOT")
            ?? throw new AssertionException("Canonical container repository root is missing.");
        var evidence = Path.Combine(repository, "artifacts", "correctness", "floating-predicates-audit", "approximation-controls");
        Directory.CreateDirectory(evidence);
        await File.WriteAllTextAsync(Path.Combine(evidence, scenario + ".observed.cs"), source, TestContext.CurrentContext.CancellationToken);
        var compilation = TestCompilation.CreateExact("FloatingPredicateApproximationControl_" + scenario, [("Subject.cs", source)]);
        CompilationAssert.NoErrors(compilation);
        using var image = new MemoryStream();
        var emission = compilation.Emit(image);
        Assert.That(emission.Success, Is.True, string.Join("\n", emission.Diagnostics));
        var imageBytes = ImmutableArray.Create<byte>(image.GetBuffer().AsSpan(0, checked((int)image.Length)));
        await File.WriteAllBytesAsync(Path.Combine(evidence, scenario + ".oracle.dll"), imageBytes.AsMemory(), TestContext.CurrentContext.CancellationToken);
        image.Position = 0;
        var runtime = new AssemblyLoadContext("FloatingPredicateApproximationControl_" + scenario, isCollectible: true);
        string runtimeObservation;
        try
        {
            var method = runtime.LoadFromStream(image).GetType("Subject")!.GetMethod("Target")!;
            var actual = (bool)method.Invoke(null, witnesses.ToArray())!;
            runtimeObservation =
                $"scenario={scenario}; CLR={actual}; "
                + $"IL={Convert.ToHexString(method.GetMethodBody()!.GetILAsByteArray()!)}; "
                + $"sourceSHA256={WorkerProtocolJson.ComputeSha256((Encoding.UTF8.GetBytes(source)).ToImmutableArray())}; "
                + $"PE_SHA256={WorkerProtocolJson.ComputeSha256(imageBytes)}";
            TestContext.Out.WriteLine(runtimeObservation);
            await File.WriteAllTextAsync(Path.Combine(evidence, scenario + ".clr.txt"), runtimeObservation + "\n", TestContext.CurrentContext.CancellationToken);
            Assert.That(actual, Is.True, runtimeObservation);
        }
        finally
        {
            runtime.Unload();
        }

        var discovery = new ClaimManifestBuilder(compilation).Build();
        var artifact = CompilerManifestArtifactProducer.Create(
            compilation,
            "/project",
            "net9.0",
            WorkerFeatureSet.All,
            discovery,
            WorkerBudgets.DefaultMaximumExpressionDepth,
            TestContext.CurrentContext.CancellationToken
        );
        Assert.That(artifact.Manifest.Claims, Has.Length.EqualTo(1));
        await File.WriteAllTextAsync(
            Path.Combine(evidence, scenario + ".compiler-artifact.json"),
            CompilerManifestArtifactJson.SerializeProducerValidated(
                artifact,
                cancellationToken: TestContext.CurrentContext.CancellationToken
            )
        );
        var hasTotal = artifact.Callables.Single().Total != null;
        Assert.That(hasTotal, Is.True, "The control requires an admitted compiler-captured total body.");
        using var project = await ShadowTestProject.CreateAsync(artifact, cacheEnabled: false);
        artifact = project.Artifact;
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        await File.WriteAllTextAsync(
            Path.Combine(evidence, scenario + ".worker-response.json"),
            WorkerProtocolJson.SerializeResponse(response)
, TestContext.CurrentContext.CancellationToken        );
        Assert.That(response.Errors, Is.Empty);
        Assert.That(WorkerProtocolJson.Validate(response, project.Bind().InputHash, response.Manifest).IsValid, Is.True);
        var claim = response.ClaimResults.Single();
        var observation =
            runtimeObservation + $"; capturedTotal={hasTotal}; native={claim.Outcome}; reason={claim.Reason}; vacuity={claim.Vacuity}";
        TestContext.Out.WriteLine(observation);
        await File.WriteAllTextAsync(Path.Combine(evidence, scenario + ".observation.txt"), observation + "\n", TestContext.CurrentContext.CancellationToken);
        Assert.That(claim.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), observation);
        Assert.That(claim.Vacuity, Is.EqualTo(WorkerVacuityKind.None), observation);
    }
}
