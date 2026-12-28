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

// Explicit bounded pilot: 4 deterministic precondition domains x 4 call paths.
// CallerPre and CalleePre mirror the source Requires clauses for CLR admission.
[TestFixture]
[Explicit("Call-precondition soundness pilot; select TestCategory=CallPreconditionPilot.")]
[Category("CallPreconditionPilot")]
public sealed class CallPreconditionPilotTests
{
    private static readonly int[] s_values = [-4, -3, -2, -1, 0, 1, 2, 3, 4];

    [Test]
    public async Task CallerAndCalleeAdmissionAgreeWithClr()
    {
        var totals = new Dictionary<string, int>(StringComparer.Ordinal);
        var findings = new List<string>();
        var cases = new List<object>();
        var domains = Domains().ToArray();
        for (var domainIndex = 0; domainIndex < domains.Length; domainIndex++)
        {
            var domain = domains[domainIndex];
            foreach (var variant in Enum.GetValues<CallVariant>())
            {
                var seed = 4000000 + domainIndex * 4 + (int)variant;
                var source = Source(domain, variant);
                var observed = ObserveClr(source, variant);
                Count(totals, "compiled");
                Count(totals, "caller-admitted", observed.CallerAdmitted);
                Count(totals, "caller-excluded", observed.CallerExcluded);
                Count(totals, "callee-rejected-on-admitted-call-path", observed.CalleeRejectedOnAdmittedCallPath);
                Count(totals, "callee-admitted-on-admitted-call-path", observed.CalleeAdmittedOnAdmittedCallPath);
                Count(totals, "caller-admitted-violations", observed.CallerAdmittedViolations);
                Count(totals, "caller-excluded-violations", observed.CallerExcludedViolations);
                Assert.That(observed.CallerAdmitted, Is.GreaterThan(0), "seed " + seed);
                Assert.That(observed.CallerExcluded, Is.GreaterThan(0), "seed " + seed);
                Assert.That(observed.CalleeAdmittedOnAdmittedCallPath, Is.GreaterThan(0), "seed " + seed);
                Assert.That(observed.BodyMismatch, Is.False, "seed " + seed + " CLR body differs from expected path");
                Assert.That(
                    observed.CallerAdmittedViolations > 0,
                    Is.EqualTo(variant is CallVariant.AlignedFalse or CallVariant.WiderTrue),
                    "seed " + seed
                );
                if (variant == CallVariant.WiderTrue)
                {
                    Assert.That(observed.CalleeRejectedOnAdmittedCallPath, Is.GreaterThan(0), "seed " + seed);
                }
                if (variant == CallVariant.GuardedTrue)
                {
                    Assert.That(observed.GuardedSkippedCalls, Is.GreaterThan(0), "seed " + seed);
                    Assert.That(observed.CalleeRejectedOnAdmittedCallPath, Is.Zero, "seed " + seed);
                }
                var claim = await VerifyAsync(source);
                Count(totals, "worker:" + variant + ":" + claim.Outcome);
                if (claim.Outcome == WorkerClaimOutcome.Unknown)
                {
                    Count(totals, "unknown:" + claim.Reason);
                }
                if (claim.Outcome == WorkerClaimOutcome.Proven && observed.CallerAdmittedViolations > 0)
                {
                    findings.Add("FalseProven seed=" + seed + " witness=" + observed.Witness + "\n" + source);
                }
                if (claim.Outcome == WorkerClaimOutcome.Refuted && observed.CallerAdmittedViolations == 0)
                {
                    findings.Add("RefutedNotObserved seed=" + seed + " on " + observed.CallerAdmitted + " admitted CLR inputs\n" + source);
                }
                cases.Add(
                    new
                    {
                        Seed = seed,
                        Domain = domain.Name,
                        Variant = variant.ToString(),
                        observed.CallerAdmitted,
                        observed.CallerExcluded,
                        observed.CalleeRejectedOnAdmittedCallPath,
                        observed.CalleeAdmittedOnAdmittedCallPath,
                        observed.GuardedSkippedCalls,
                        observed.CallerAdmittedViolations,
                        observed.CallerExcludedViolations,
                        observed.Witness,
                        Outcome = claim.Outcome.ToString(),
                        Reason = claim.Reason.ToString(),
                        Vacuity = claim.Vacuity.ToString(),
                    }
                );
                await TestContext.Progress.WriteLineAsync(
                    "seed="
                        + seed
                        + " "
                        + domain.Name
                        + "/"
                        + variant
                        + " admitted="
                        + observed.CallerAdmitted
                        + " callee-rejected="
                        + observed.CalleeRejectedOnAdmittedCallPath
                        + " violation="
                        + (observed.Witness ?? "none")
                        + " worker="
                        + claim.Outcome
                        + "/"
                        + claim.Reason
                );
            }
        }
        var output = Path.Combine(TestRepository.FindRoot(), "artifacts", "precondition-pilot");
        Directory.CreateDirectory(output);
        await File.WriteAllTextAsync(
            Path.Combine(output, "call-metrics.json"),
            JsonSerializer.Serialize(
                new
                {
                    Baseline = "dbe2f7ad1a6c33320a7d534217f52485372f46db",
                    Inputs = s_values,
                    Totals = totals,
                    Cases = cases,
                    Findings = findings,
                }
            )
        );

        Assert.That(totals["compiled"], Is.EqualTo(16));
        Assert.That(findings, Is.Empty, string.Join("\n\n", findings));
    }

    private enum CallVariant
    {
        AlignedTrue,
        AlignedFalse,
        WiderTrue,
        GuardedTrue,
    }

    private sealed record Domain(string Name, string[] Callee, string[] WiderCaller);

    private static IEnumerable<Domain> Domains()
    {
        yield return new("interval", ["x >= -2", "x <= 2"], ["x >= -3", "x <= 3"]);
        yield return new("implication", ["x >= -2", "x < 1 || y >= 1"], ["x >= -2"]);
        yield return new("excluded-point", ["x >= -3", "x <= 3", "x != 0"], ["x >= -3", "x <= 3"]);
        yield return new("dependent-boundary", ["x >= -2", "x <= 2", "x < 0 || y >= 0"], ["x >= -2", "x <= 2"]);
    }

    private static string Source(Domain domain, CallVariant variant)
    {
        var callerClauses = variant is CallVariant.AlignedTrue or CallVariant.AlignedFalse ? domain.Callee : domain.WiderCaller;
        var callerRequires = string.Join(" ", callerClauses.Select(clause => "Contract.Requires(" + clause + ");"));
        var calleeRequires = string.Join(" ", domain.Callee.Select(clause => "Contract.Requires(" + clause + ");"));
        var callerPre = Conjunction(callerClauses);
        var calleePre = Conjunction(domain.Callee);
        var body = variant == CallVariant.GuardedTrue ? "if (!(" + calleePre + ")) return 1; return Callee(x, y);" : "return Callee(x, y);";
        return "using SharpProof.Attributes; public static class C { "
            + "public static bool CallerPre(int x, int y) => "
            + callerPre
            + "; "
            + "public static bool CalleePre(int x, int y) => "
            + calleePre
            + "; "
            + "private static int Callee(int x, int y) { "
            + calleeRequires
            + " return ("
            + calleePre
            + ") ? 1 : 0; } "
            + "public static int Target(int x, int y) { "
            + callerRequires
            + " Contract.Ensures(Contract.Result<int>() == "
            + (variant == CallVariant.AlignedFalse ? 0 : 1)
            + "); "
            + body
            + " } }";
    }

    private static string Conjunction(string[] clauses)
    {
        return string.Join(" && ", clauses.Select(clause => "(" + clause + ")"));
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
            "CallPreconditionPilot_" + Guid.NewGuid().ToString("N"),
            [tree],
            TestMetadataReferences.WithSharpProof,
            new CSharpCompilationOptions(
                OutputKind.DynamicallyLinkedLibrary,
                optimizationLevel: OptimizationLevel.Release,
                nullableContextOptions: NullableContextOptions.Enable
            )
        );
    }

    private sealed record ClrObservation(
        int CallerAdmitted,
        int CallerExcluded,
        int CalleeRejectedOnAdmittedCallPath,
        int CalleeAdmittedOnAdmittedCallPath,
        int GuardedSkippedCalls,
        int CallerAdmittedViolations,
        int CallerExcludedViolations,
        string? Witness,
        bool BodyMismatch
    );

    private static ClrObservation ObserveClr(string source, CallVariant variant)
    {
        var compilation = Compile(source, contractsEnabled: false);
        var errors = compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToArray();
        Assert.That(errors, Is.Empty, string.Join(" | ", errors.Select(error => error.ToString())) + "\n" + source);
        using var image = new MemoryStream();
        var emit = compilation.Emit(image);
        Assert.That(emit.Success, Is.True, string.Join(" | ", emit.Diagnostics) + "\n" + source);
        image.Position = 0;
        var context = new AssemblyLoadContext("call-precondition-pilot", isCollectible: true);
        try
        {
            var type = context.LoadFromStream(image).GetType("C")!;
            var callerPre = type.GetMethod("CallerPre", BindingFlags.Public | BindingFlags.Static)!;
            var calleePre = type.GetMethod("CalleePre", BindingFlags.Public | BindingFlags.Static)!;
            var target = type.GetMethod("Target", BindingFlags.Public | BindingFlags.Static)!;
            var admitted = 0;
            var excluded = 0;
            var calleeRejected = 0;
            var calleeAdmitted = 0;
            var skipped = 0;
            var admittedViolations = 0;
            var excludedViolations = 0;
            var bodyMismatch = false;
            string? witness = null;
            foreach (var x in s_values)
            {
                foreach (var y in s_values)
                {
                    var callerAllowed = (bool)callerPre.Invoke(null, [x, y])!;
                    var calleeAllowed = (bool)calleePre.Invoke(null, [x, y])!;
                    var result = (int)target.Invoke(null, [x, y])!;
                    var shouldCall = variant != CallVariant.GuardedTrue || calleeAllowed;
                    var expectedBody = shouldCall ? (calleeAllowed ? 1 : 0) : 1;
                    bodyMismatch |= result != expectedBody;
                    var claimed = variant == CallVariant.AlignedFalse ? 0 : 1;
                    if (callerAllowed)
                    {
                        admitted++;
                        if (!shouldCall)
                        {
                            skipped++;
                        }
                        else if (calleeAllowed)
                        {
                            calleeAdmitted++;
                        }
                        else
                        {
                            calleeRejected++;
                        }
                        if (result != claimed)
                        {
                            admittedViolations++;
                            witness ??= "x=" + x + ",y=" + y + ",result=" + result + ",claim=" + claimed;
                        }
                    }
                    else
                    {
                        excluded++;
                        if (result != claimed)
                        {
                            excludedViolations++;
                        }
                    }
                }
            }
            return new(
                admitted,
                excluded,
                calleeRejected,
                calleeAdmitted,
                skipped,
                admittedViolations,
                excludedViolations,
                witness,
                bodyMismatch
            );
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
        // Calls also produce call-precondition claims for Target. Select the
        // generated Ensures by kind, then join its response by claim ID.
        var claims = response
            .ClaimResults.Where(result =>
                artifact.Manifest.Claims.Any(item =>
                    item.ClaimId == result.ClaimId
                    && item.CallableId.Contains("Target", StringComparison.Ordinal)
                    && item.Kind == WorkerClaimKind.Postcondition
                )
            )
            .ToArray();
        Assert.That(claims, Has.Length.EqualTo(1), source);
        return claims[0];
    }

    private static void Count(Dictionary<string, int> totals, string key, int increment = 1)
    {
        totals[key] = totals.GetValueOrDefault(key) + increment;
    }
}
