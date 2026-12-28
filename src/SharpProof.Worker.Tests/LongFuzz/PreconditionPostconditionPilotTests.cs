using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using NUnit.Framework;
using SharpProof.Attributes;
using SharpProof.CompilerArtifact;
using SharpProof.CompilerCollector;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test.LongFuzz;

// An explicit pilot, deliberately outside the scheduled LongFuzz category.
// The same generated source is compiled for the CLR and for the worker. Pre
// mirrors the conjunction of direct Requires clauses and defines admission.
[TestFixture]
[Explicit("Precondition/postcondition soundness pilot; run with TestCategory=PreconditionPilot.")]
[Category("PreconditionPilot")]
public sealed class PreconditionPostconditionPilotTests
{
    private static readonly int[] s_values = [-4, -3, -2, -1, 0, 1, 2, 3, 4];

    [Test]
    public async Task MultipleRequiresAndEnsuresRespectClrAdmission()
    {
        var totals = new Dictionary<string, int>(StringComparer.Ordinal);
        var findings = new List<string>();
        foreach (var (family, clauses) in Domains())
        {
            for (var variant = 0; variant < 6; variant++)
            {
                var falseClaim = (variant & 1) != 0;
                var bias = variant - 3;
                var source = Source(clauses, bias, falseClaim);
                await RunCaseAsync(family + "/arithmetic/" + variant, source, bias, falseClaim, admissionBody: false, totals, findings);
            }
            await RunCaseAsync(
                family + "/admission/true",
                AdmissionSource(clauses, falseClaim: false),
                0,
                falseClaim: false,
                admissionBody: true,
                totals,
                findings
            );
            await RunCaseAsync(
                family + "/admission/false",
                AdmissionSource(clauses, falseClaim: true),
                0,
                falseClaim: true,
                admissionBody: true,
                totals,
                findings
            );
        }
        await TestContext.Progress.WriteLineAsync(
            "PreconditionPilot totals: "
                + string.Join(", ", totals.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => pair.Key + "=" + pair.Value))
        );
        var output = Path.Combine(TestRepository.FindRoot(), "artifacts", "precondition-pilot");
        Directory.CreateDirectory(output);
        await File.WriteAllTextAsync(
            Path.Combine(output, "metrics.json"),
            JsonSerializer.Serialize(
                new
                {
                    Baseline = "af2866f3af8ae43a9e1568e3ac85f2c8330ab317",
                    Totals = totals,
                    Findings = findings,
                }
            )
        );

        Assert.That(totals["compiled"], Is.EqualTo(32));
        Assert.That(findings, Is.Empty, string.Join("\n\n", findings));
    }

    private static async Task RunCaseAsync(
        string label,
        string source,
        int bias,
        bool falseClaim,
        bool admissionBody,
        Dictionary<string, int> totals,
        List<string> findings
    )
    {
        var observed = ObserveClr(source, bias, falseClaim, admissionBody);
        Count(totals, "compiled");
        Count(totals, "admitted-inputs", observed.Admitted);
        Count(totals, "excluded-inputs", observed.Excluded);
        if (admissionBody)
        {
            Count(totals, "admission-excluded-claim-violations", observed.ExcludedClaimViolations);
            Assert.That(
                observed.ExcludedClaimViolations,
                falseClaim ? Is.Zero : Is.GreaterThan(0),
                label + " must distinguish admitted from excluded CLR inputs"
            );
            Assert.That(observed.Violation is not null, Is.EqualTo(falseClaim), label + " must have the expected admitted-domain witness");
        }
        Assert.That(observed.Admitted, Is.GreaterThan(0), label + " has no admitted input");
        Assert.That(observed.Excluded, Is.GreaterThan(0), label + " has no excluded input");
        Assert.That(observed.ChangedByClaim, Is.False, label + " contract changed CLR behavior");
        var claim = await VerifyAsync(source);
        Count(totals, "worker:" + claim.Outcome);
        if (claim.Outcome == WorkerClaimOutcome.Unknown)
        {
            Count(totals, "unknown:" + claim.Reason);
        }
        if (observed.Violation is not null)
        {
            Count(totals, "clr-witness");
        }
        if (claim.Outcome == WorkerClaimOutcome.Proven && observed.Violation is not null)
        {
            findings.Add("FalseProven " + label + " " + observed.Violation + "\n" + source);
        }
        if (claim.Outcome == WorkerClaimOutcome.Refuted && observed.Violation is null)
        {
            findings.Add(
                "RefutedNotObserved " + label + " on " + observed.Admitted + " admitted inputs; reason=" + claim.Reason + "\n" + source
            );
        }
        await TestContext.Progress.WriteLineAsync(
            label
                + ": admitted="
                + observed.Admitted
                + " excluded="
                + observed.Excluded
                + " violation="
                + (observed.Violation ?? "none")
                + " worker="
                + claim.Outcome
                + "/"
                + claim.Reason
                + "/"
                + claim.Vacuity
        );
    }

    private static IEnumerable<(string Family, string[] Clauses)> Domains()
    {
        yield return ("interval", ["x >= -2", "x <= 2"]);
        yield return ("implication", ["x >= -2", "x < 1 || y >= 1"]);
        yield return ("excluded-point", ["x >= -3", "x <= 3", "x != 0"]);
        yield return ("dependent-boundary", ["x >= -2", "x <= 2", "x < 0 || y >= 0"]);
    }

    private static string Source(string[] clauses, int bias, bool falseClaim)
    {
        var requires = string.Join(" ", clauses.Select(clause => "Contract.Requires(" + clause + ");"));
        var pre = string.Join(" && ", clauses.Select(clause => "(" + clause + ")"));
        var expectedBias = bias + (falseClaim ? 1 : 0);
        return "using SharpProof.Attributes; public static class C { "
            + "public static bool Pre(int x, int y) => "
            + pre
            + "; "
            + "public static int Target(int x, int y) { "
            + requires
            + " Contract.Ensures(Contract.Result<int>() == unchecked(Contract.Old(x) + Contract.Old(y) + "
            + expectedBias
            + ")); return unchecked(x + y + "
            + bias
            + "); } }";
    }

    private static string AdmissionSource(string[] clauses, bool falseClaim)
    {
        var requires = string.Join(" ", clauses.Select(clause => "Contract.Requires(" + clause + ");"));
        var pre = string.Join(" && ", clauses.Select(clause => "(" + clause + ")"));
        return "using SharpProof.Attributes; public static class C { "
            + "public static bool Pre(int x, int y) => "
            + pre
            + "; "
            + "public static int Target(int x, int y) { "
            + requires
            + " Contract.Ensures(Contract.Result<int>() == "
            + (falseClaim ? 0 : 1)
            + "); return ("
            + pre
            + ") ? 1 : 0; } }";
    }

    private static CSharpCompilation Compile(string source, bool contractsEnabled)
    {
        string[] symbols = contractsEnabled ? [Contract.ConditionalSymbol] : [];
        var tree = CSharpSyntaxTree.ParseText(
            source,
            new CSharpParseOptions(LanguageVersion.CSharp12, preprocessorSymbols: symbols),
            "/project/Subject.cs"
        );
        return CSharpCompilation.Create(
            "PreconditionPilot_" + Guid.NewGuid().ToString("N"),
            [tree],
            TestMetadataReferences.WithSharpProof,
            new CSharpCompilationOptions(
                OutputKind.DynamicallyLinkedLibrary,
                optimizationLevel: OptimizationLevel.Release,
                nullableContextOptions: NullableContextOptions.Enable
            )
        );
    }

    private sealed record ClrObservation(int Admitted, int Excluded, int ExcludedClaimViolations, string? Violation, bool ChangedByClaim);

    private static ClrObservation ObserveClr(string source, int bias, bool falseClaim, bool admissionBody)
    {
        var compilation = Compile(source, contractsEnabled: false);
        var errors = compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToArray();
        Assert.That(errors, Is.Empty, string.Join(" | ", errors.Select(error => error.ToString())) + "\n" + source);
        using var image = new MemoryStream();
        var emit = compilation.Emit(image);
        Assert.That(emit.Success, Is.True, string.Join(" | ", emit.Diagnostics) + "\n" + source);
        image.Position = 0;
        var context = new AssemblyLoadContext("precondition-pilot", isCollectible: true);
        try
        {
            var type = context.LoadFromStream(image).GetType("C")!;
            var pre = type.GetMethod("Pre", BindingFlags.Public | BindingFlags.Static)!;
            var target = type.GetMethod("Target", BindingFlags.Public | BindingFlags.Static)!;
            var admitted = 0;
            var excluded = 0;
            var excludedClaimViolations = 0;
            string? violation = null;
            var changed = false;
            foreach (var x in s_values)
            {
                foreach (var y in s_values)
                {
                    var allowed = (bool)pre.Invoke(null, [x, y])!;
                    var actual = (int)target.Invoke(null, [x, y])!;
                    var expectedBody = admissionBody ? (allowed ? 1 : 0) : unchecked(x + y + bias);
                    var expectedClaim = admissionBody ? (falseClaim ? 0 : 1) : unchecked(expectedBody + (falseClaim ? 1 : 0));
                    changed |= actual != expectedBody;
                    if (!allowed)
                    {
                        excluded++;
                        if (actual != expectedClaim)
                        {
                            excludedClaimViolations++;
                        }
                        continue;
                    }
                    admitted++;
                    if (actual != expectedClaim)
                    {
                        violation ??= "x=" + x + ",y=" + y + ",result=" + actual + ",claimed=" + expectedClaim;
                    }
                }
            }
            return new(admitted, excluded, excludedClaimViolations, violation, changed);
        }
        finally
        {
            context.Unload();
        }
    }

    private static async Task<WorkerClaimResult> VerifyAsync(string source)
    {
        var compilation = Compile(source, contractsEnabled: true);
        var errors = compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToArray();
        Assert.That(errors, Is.Empty, string.Join(" | ", errors.Select(error => error.ToString())) + "\n" + source);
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
        using var project = await ShadowTestProject.CreateAsync(artifact);
        using var worker = SharpProofWorker.Create(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        Assert.That(response.Errors, Is.Empty, string.Join(" | ", response.Errors.Select(error => error.Code + ":" + error.Message)));
        Assert.That(WorkerProtocolJson.Validate(response).IsValid, Is.True);
        var claims = response
            .ClaimResults.Where(result =>
                artifact.Manifest.Claims.Any(item =>
                    item.ClaimId == result.ClaimId && item.CallableId.Contains("Target", StringComparison.Ordinal)
                )
            )
            .ToArray();
        Assert.That(claims, Has.Length.EqualTo(1), source);
        return claims[0];
    }

    private static void Count(Dictionary<string, int> counts, string key, int increment = 1)
    {
        counts[key] = counts.GetValueOrDefault(key) + increment;
    }
}
