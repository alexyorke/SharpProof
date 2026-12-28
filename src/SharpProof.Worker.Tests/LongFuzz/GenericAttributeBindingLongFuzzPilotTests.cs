using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using NUnit.Framework;
using SharpProof.Attributes;
using SharpProof.CompilerCollector;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test.LongFuzz;

// Bounded pilot for binding an attribute claim to a generic method. The
// construction and CLR executions are deterministic and intentionally outside
// the nightly LongFuzz category until concrete Worker yield is measured.
[TestFixture]
[Explicit("Bounded generic attribute-binding pilot; select TestCategory=LongFuzzGenericsPilot.")]
[Category("LongFuzzGenericsPilot")]
public sealed class GenericAttributeBindingLongFuzzPilotTests
{
    private sealed record Shape(string Name, string Parameters, string Constraint, bool HasMarker, Type[] Instantiations);

    private sealed record Observation(int Input, int Value, string? Exception);

    private static readonly int[] s_inputs = [-2, 0, 7];
    private static readonly int[] s_throwingInput = [7];
    private static readonly Shape[] s_shapes =
    [
        new("unconstrained", "int x", "", false, [typeof(int), typeof(string)]),
        new("value-parameter", "T marker, int x", "", true, [typeof(int), typeof(string)]),
        new("struct-constrained", "int x", "where T : struct", false, [typeof(int), typeof(long)]),
        new("class-constrained", "int x", "where T : class", false, [typeof(string), typeof(object)]),
    ];

    [Test]
    public async Task GenericMethodAttributeBindingMatchesClr()
    {
        var outcomes = new List<string>();
        for (var shapeIndex = 0; shapeIndex < s_shapes.Length; shapeIndex++)
        {
            var shape = s_shapes[shapeIndex];
            foreach (var throws in new[] { false, true })
            {
                var caseId = "GAB-" + (shapeIndex * 2 + (throws ? 2 : 1)).ToString("D4", System.Globalization.CultureInfo.InvariantCulture);
                var body = throws ? "if (x == 7) throw new InvalidOperationException(); return x;" : "return unchecked(x + 2);";
                var source =
                    "using System; using SharpProof.Attributes; public static class C { "
                    + "[DoesNotThrow] public static int Target<T>("
                    + shape.Parameters
                    + ") "
                    + shape.Constraint
                    + " { "
                    + body
                    + " } }";
                var compilation = Compile(source);
                Assert.That(
                    compilation.GetDiagnostics().Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error),
                    Is.Empty,
                    caseId + " compilation\n" + source
                );

                foreach (var type in shape.Instantiations)
                {
                    var observations = RunClr(compilation, type, shape.HasMarker);
                    Assert.That(observations, Has.Length.EqualTo(s_inputs.Length), caseId + " CLR executions\n" + source);
                    Assert.That(
                        observations.Where(item => item.Exception is not null).Select(item => item.Input),
                        Is.EquivalentTo(throws ? s_throwingInput : Array.Empty<int>()),
                        caseId + " CLR throwing behavior for " + type + "\n" + source
                    );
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
                var manifestClaims = artifact
                    .Manifest.Claims.Where(claim => claim.CallableId.Contains("Target", StringComparison.Ordinal))
                    .ToArray();
                Assert.That(manifestClaims, Has.Length.EqualTo(1), caseId + " attribute binding\n" + source);
                using var project = await ShadowTestProject.CreateAsync(artifact);
                using var worker = SharpProofWorker.Create(project.Request.Budgets);
                var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
                Assert.That(response.Errors, Is.Empty, caseId + " Worker errors\n" + source);
                Assert.That(WorkerProtocolJson.Validate(response).IsValid, Is.True, caseId + " Worker protocol");
                var result = response.ClaimResults.Single(claim => claim.ClaimId == manifestClaims[0].ClaimId);
                Assert.That(
                    result.Outcome,
                    Is.EqualTo(throws ? WorkerClaimOutcome.Refuted : WorkerClaimOutcome.Proven),
                    caseId + " CLR-backed verdict\n" + source
                );
                outcomes.Add(
                    caseId
                        + " "
                        + shape.Name
                        + " "
                        + (throws ? "throw" : "safe")
                        + " outcome="
                        + result.Outcome
                        + " reason="
                        + result.Reason
                );
            }
        }

        var output = Path.Combine(TestRepository.FindRoot(), "artifacts", "generics-binding-pilot.json");
        Directory.CreateDirectory(Path.GetDirectoryName(output)!);
        await File.WriteAllTextAsync(
            output,
            JsonSerializer.Serialize(
                new
                {
                    Baseline = "dbe2f7ad1a6c33320a7d534217f52485372f46db",
                    Cases = outcomes.Count,
                    Outcomes = outcomes,
                }
            ) + "\n"
        );
        await TestContext.Progress.WriteLineAsync(string.Join("\n", outcomes));
    }

    private static CSharpCompilation Compile(string source)
    {
        var tree = CSharpSyntaxTree.ParseText(
            source,
            new CSharpParseOptions(LanguageVersion.CSharp12, preprocessorSymbols: [Contract.ConditionalSymbol]),
            "/project/Subject.cs"
        );
        return CSharpCompilation.Create(
            "GenericBindingPilot_" + Guid.NewGuid().ToString("N"),
            [tree],
            TestMetadataReferences.WithSharpProof,
            new CSharpCompilationOptions(
                OutputKind.DynamicallyLinkedLibrary,
                optimizationLevel: OptimizationLevel.Release,
                nullableContextOptions: NullableContextOptions.Enable
            )
        );
    }

    private static Observation[] RunClr(CSharpCompilation compilation, Type type, bool hasMarker)
    {
        using var image = new MemoryStream();
        var emit = compilation.Emit(image);
        Assert.That(emit.Success, Is.True, string.Join(" | ", emit.Diagnostics));
        var context = new AssemblyLoadContext("generic-binding-longfuzz-pilot", isCollectible: true);
        try
        {
            image.Position = 0;
            var method = context
                .LoadFromStream(image)
                .GetType("C")!
                .GetMethod("Target", BindingFlags.Public | BindingFlags.Static)!
                .MakeGenericMethod(type);
            return s_inputs
                .Select(input =>
                {
                    var args = hasMarker ? new object?[] { type.IsValueType ? Activator.CreateInstance(type) : null, input } : [input];
                    try
                    {
                        return new Observation(input, (int)method.Invoke(null, args)!, null);
                    }
                    catch (TargetInvocationException exception)
                    {
                        return new Observation(input, 0, exception.InnerException!.GetType().FullName);
                    }
                })
                .ToArray();
        }
        finally
        {
            context.Unload();
        }
    }
}
