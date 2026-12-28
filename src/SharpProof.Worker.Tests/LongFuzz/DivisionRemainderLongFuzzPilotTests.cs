using System.Globalization;
using System.Reflection;
using System.Runtime.Loader;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using NUnit.Framework;
using SharpProof.Attributes;
using SharpProof.CompilerArtifact;
using SharpProof.CompilerCollector;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test.LongFuzz;

// Bounded div/rem edge pilot, deliberately outside the nightly category.
// The CLR executes the same body before and after claim insertion, including
// operand conversions, and is the oracle for value or exception behavior.
[TestFixture]
[Explicit("Div/rem edge pilot; select with TestCategory=LongFuzzDivRemPilot.")]
[Category("LongFuzzDivRemPilot")]
public sealed class DivisionRemainderLongFuzzPilotTests
{
    private const string Baseline = "ee8a035936d06a5ff628046b9bc2dd255c7135af";
    private static readonly string[] s_families =
    [
        "int-div-checked",
        "int-div-unchecked",
        "int-rem-checked",
        "int-rem-unchecked",
        "long-div-checked",
        "long-div-unchecked",
        "long-rem-checked",
        "long-rem-unchecked",
        "uint-div",
        "uint-rem",
        "ulong-div",
        "ulong-rem",
        "sbyte-div",
        "ushort-rem",
    ];
    private static readonly (int X, int Y)[] s_inputs =
    [
        (int.MinValue, -1),
        (int.MinValue, 0),
        (-128, -1),
        (0, 0),
        (0, 1),
        (1, -1),
        (int.MaxValue, 2),
        (65535, 255),
        (-7, 3),
        (7, -3),
        (-7, -3),
        (7, 3),
        (int.MinValue, 2),
        (int.MaxValue, -2),
    ];

    [Test]
    public async Task GeneratedDivisionRemainderClaimsAgreeWithClr()
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        var cases = 0;
        foreach (var family in s_families)
        {
            foreach (var (x, y) in s_inputs)
            {
                foreach (var falseClaim in new[] { false, true })
                {
                    if (await RunCaseAsync(family, x, y, falseClaim, counts))
                    {
                        cases++;
                    }
                }
            }
        }

        var summary =
            "DivRemPilot baseline="
            + Baseline
            + " cases="
            + cases
            + " "
            + string.Join(" ", counts.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => pair.Key + "=" + pair.Value));
        await TestContext.Progress.WriteLineAsync(summary);
        await File.WriteAllTextAsync(Path.Combine(TestRepository.FindRoot(), "artifacts", "divrem-pilot.stats.txt"), summary + "\n");

        Assert.That(cases, Is.GreaterThan(0));
    }

    private static async Task<bool> RunCaseAsync(string family, int x, int y, bool falseClaim, Dictionary<string, int> counts)
    {
        var body = Body(family);
        var returnType = ReturnType(family);
        var probeSource = Source("", body, returnType);
        var probe = RunClr(probeSource, x, y);
        Assert.That(probe.Error, Is.Null, family + " CLR probe: " + probe.Error + "\n" + probeSource);
        if (probe.Exception is not null && !falseClaim)
        {
            return false;
        }
        Count(counts, family + ":compiled");
        if (probe.Exception is not null)
        {
            Count(counts, family + ":throws:" + probe.Exception);
        }

        var attribute = probe.Exception is not null ? "[DoesNotThrow]" : "";
        var claim = probe.Exception is null
            ? "Contract.Ensures(Contract.Old(x) != "
                + IntLiteral(x)
                + " || Contract.Old(y) != "
                + IntLiteral(y)
                + " || Contract.Result<"
                + returnType
                + ">() "
                + (falseClaim ? "!= " : "== ")
                + ValueLiteral(probe.Value!)
                + ");"
            : "";
        var source = Source(claim, body, returnType, attribute);
        var runtime = RunClr(source, x, y);
        Assert.That(runtime.Error, Is.Null, family + " claim CLR: " + runtime.Error + "\n" + source);
        Assert.That(
            (runtime.Value, runtime.Exception),
            Is.EqualTo((probe.Value, probe.Exception)),
            family + " inserting the claim changed CLR behavior\n" + source
        );
        var violation = probe.Exception is not null || falseClaim;
        if (violation)
        {
            Count(counts, family + ":clr-witness");
        }

        var compilation = Compile(source, contractsEnabled: true);
        var errors = compilation.GetDiagnostics().Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).ToArray();
        Assert.That(errors, Is.Empty, family + " claim compile: " + string.Join(" | ", errors.Select(d => d.ToString())) + "\n" + source);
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
        Assert.That(
            response.Errors,
            Is.Empty,
            family
                + " Worker errors: "
                + string.Join(" | ", response.Errors.Select(error => error.Code + ":" + error.Message))
                + "\n"
                + source
        );
        Assert.That(WorkerProtocolJson.Validate(response).IsValid, Is.True, family + " invalid Worker response\n" + source);
        var claims = response
            .ClaimResults.Where(result =>
                artifact.Manifest.Claims.Any(item =>
                    item.ClaimId == result.ClaimId && item.CallableId.Contains("Target", StringComparison.Ordinal)
                )
            )
            .ToArray();
        Assert.That(claims, Has.Length.EqualTo(1), family + " target claim selection\n" + source);
        var result = claims[0];
        Count(counts, family + ":" + result.Outcome);
        if (result.Outcome == WorkerClaimOutcome.Unknown)
        {
            Count(counts, family + ":unknown:" + result.Reason);
        }
        Assert.That(
            result.Outcome == WorkerClaimOutcome.Proven && violation,
            Is.False,
            family
                + " false proof: x="
                + IntLiteral(x)
                + " y="
                + IntLiteral(y)
                + " value="
                + probe.Value
                + " exception="
                + probe.Exception
                + " reason="
                + result.Reason
                + "\n"
                + source
        );
        if (result.Outcome == WorkerClaimOutcome.Refuted && !violation)
        {
            Count(counts, family + ":refuted-without-witness");
        }
        Assert.That(
            result.Outcome,
            Is.EqualTo(violation ? WorkerClaimOutcome.Refuted : WorkerClaimOutcome.Proven),
            family
                + " concrete verdict regressed: x="
                + IntLiteral(x)
                + " y="
                + IntLiteral(y)
                + " value="
                + probe.Value
                + " exception="
                + probe.Exception
                + " reason="
                + result.Reason
                + "\n"
                + source
        );
        return true;
    }

    private static string Body(string family)
    {
        var pieces = family.Split('-');
        var mode = pieces.Length == 3 ? pieces[2] : "checked";
        var op = pieces[1] == "div" ? "/" : "%";
        var expression = "left " + op + " right";
        var arithmetic = (mode == "unchecked" ? "unchecked(" : "checked(") + expression + ")";
        return pieces[0] switch
        {
            "int" => "int left = x; int right = y; return " + arithmetic + ";",
            "long" => "long left = ((long)x << 32); long right = y; return " + arithmetic + ";",
            "uint" => "uint left = unchecked((uint)x); uint right = unchecked((uint)y); return left " + op + " right;",
            "ulong" => "ulong left = ((ulong)(uint)x << 32) | (uint)x; ulong right = (uint)y; return left " + op + " right;",
            "sbyte" => "sbyte left = unchecked((sbyte)x); sbyte right = unchecked((sbyte)y); return " + arithmetic + ";",
            "ushort" => "ushort left = unchecked((ushort)x); ushort right = unchecked((ushort)y); return " + arithmetic + ";",
            _ => throw new ArgumentOutOfRangeException(nameof(family)),
        };
    }

    private static string ReturnType(string family)
    {
        return family.Split('-')[0] switch
        {
            "long" => "long",
            "uint" => "uint",
            "ulong" => "ulong",
            _ => "int",
        };
    }

    private static string Source(string claim, string body, string returnType, string attribute = "")
    {
        return """
            using System;
            using SharpProof.Attributes;
            public static class C
            {
                ATTRIBUTE public static RETURN_TYPE Target(int x, int y) { CLAIM BODY }
            }
            """.Replace("ATTRIBUTE", attribute, StringComparison.Ordinal).Replace(
            "RETURN_TYPE",
            returnType,
            StringComparison.Ordinal
        ).Replace("CLAIM", claim, StringComparison.Ordinal).Replace("BODY", body, StringComparison.Ordinal);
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
            "DivRemPilot_" + Guid.NewGuid().ToString("N"),
            [tree],
            TestMetadataReferences.WithSharpProof,
            new CSharpCompilationOptions(
                OutputKind.DynamicallyLinkedLibrary,
                optimizationLevel: OptimizationLevel.Release,
                nullableContextOptions: NullableContextOptions.Enable
            )
        );
    }

    private sealed record ClrRun(object? Value, string? Exception, string? Error);

    private static ClrRun RunClr(string source, int x, int y)
    {
        var compilation = Compile(source, contractsEnabled: false);
        var errors = compilation.GetDiagnostics().Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).ToArray();
        if (errors.Length != 0)
        {
            return new(null, null, "generated program did not compile: " + string.Join(" | ", errors.Select(d => d.ToString())));
        }
        using var image = new MemoryStream();
        var emit = compilation.Emit(image);
        if (!emit.Success)
        {
            return new(null, null, "generated program did not emit: " + string.Join(" | ", emit.Diagnostics));
        }
        var context = new AssemblyLoadContext("divrem-pilot", isCollectible: true);
        try
        {
            image.Position = 0;
            var method = context.LoadFromStream(image).GetType("C")!.GetMethod("Target", BindingFlags.Public | BindingFlags.Static)!;
            try
            {
                return new(method.Invoke(null, [x, y]), null, null);
            }
            catch (TargetInvocationException exception)
            {
                return new(null, exception.InnerException!.GetType().FullName, null);
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return new(null, null, exception.ToString());
        }
        finally
        {
            context.Unload();
        }
    }

    private static string IntLiteral(int value)
    {
        return value == int.MinValue ? "int.MinValue"
            : value == int.MaxValue ? "int.MaxValue"
            : value.ToString(CultureInfo.InvariantCulture);
    }

    private static string ValueLiteral(object value)
    {
        return value switch
        {
            int number => IntLiteral(number),
            long number => number == long.MinValue ? "long.MinValue" : number.ToString(CultureInfo.InvariantCulture) + "L",
            uint number => number.ToString(CultureInfo.InvariantCulture) + "U",
            ulong number => number.ToString(CultureInfo.InvariantCulture) + "UL",
            _ => throw new ArgumentOutOfRangeException(nameof(value)),
        };
    }

    private static void Count(Dictionary<string, int> counts, string key)
    {
        counts[key] = counts.GetValueOrDefault(key) + 1;
    }
}
