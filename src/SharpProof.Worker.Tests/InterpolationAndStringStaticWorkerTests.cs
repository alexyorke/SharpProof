using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using NUnit.Framework;
using SharpProof.Attributes;
using SharpProof.CompilerCollector;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class InterpolationAndStringStaticWorkerTests
{
    private const string Types =
        "using System;\nusing System.Globalization;\nusing SharpProof.Attributes;\n"
        + "public struct Tracker { public override string ToString() { C.Count++; return \"t\"; } }\n";

    [TestCase(
        "public static int M(string a) { Contract.Ensures(Contract.Result<int>() == 2); int i = 0; _ = string.Join(\",\", (i++ == 0 ? a : \"\"), (i++ == 1 ? a : \"\")); return i; }"
    )]
    [TestCase(
        "public static bool M(char sep, string a, string b) { Contract.Ensures(Contract.Result<bool>()); _ = string.Join(sep, a, (sep = ':') == ':' ? b : a); return sep == ':'; }"
    )]
    [TestCase(
        "public static int M() { Contract.Ensures(Contract.Result<int>() == 2); int i = 0; _ = string.Join(value: [Step(ref i)], separator: Step(ref i)); return i; } static string Step(ref int n) { n++; return \"x\"; }"
    )]
    [TestCase(
        "public static int M() { Contract.Ensures(Contract.Result<int>() == 4); int i = 0; _ = string.Format(\"{0}{1}{2}{3}\", i++, i++, i++, i++); return i; }"
    )]
    [TestCase(
        "public static string M(Span<char> s) { Contract.Ensures(Contract.Result<string>() != null); return $\"{s}\"; }"
    )]
    [TestCase(
        "public static string M(string a, string b, bool f) { Contract.Requires(a == null || a.Length < 100); Contract.Requires(b == null || b.Length < 100); Contract.Ensures(Contract.Result<string>() != null); return $\"{a}:{(f ? a : b)}:{a + b}\"; }"
    )]
    [TestCase(
        "[DoesNotThrow] public static string M(string a, string b, bool f) { Contract.Requires(a == null || a.Length < 100); Contract.Requires(b == null || b.Length < 100); return $\"prefix {a} \" + $\"middle {b} {(f ? a : b)} end {a}\"; }"
    )]
    [TestCase(
        "[DoesNotThrow] public static string M(string a, string b, bool f) { Contract.Requires(a == null || a.Length < 100); Contract.Requires(b == null || b.Length < 100); return (a + b) + $\"middle {b} {(f ? a : b)} end {a}\"; }"
    )]
    public async Task EvaluationOrderAndSafeBoundsAreProven(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase("[DoesNotThrow] public static string M(int x) { Contract.Requires(x == 0); return string.Join(\",\", \"a\", (1 / x).ToString()); }")]
    [TestCase("[DoesNotThrow] public static string M(int x) { Contract.Requires(x == 0); return string.Format(\"{0}{1}{2}{3}\", 1, 2, 3, 1 / x); }")]
    public async Task ArgumentFaultsAreRefuted(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Refuted), result.Reason.ToString());
    }

    [TestCase("[DoesNotThrow] public static string M(string a, string b) => string.Join(\",\", a, b);")]
    [TestCase("[ZeroAllocations] public static string M(int a, int b) => string.Join(\",\", a, b);")]
    [TestCase("[DoesNotThrow] public static string M(int a, int b, int c, int d) => string.Format(\"{0}{1}{2}{3}\", a, b, c, d);")]
    [TestCase("[DoesNotThrow] public static string M(string a, string b, string c, string d, string e) => string.Concat(a, b, c, d, e);")]
    [TestCase(
        "public static int M(Tracker t) { Contract.Ensures(Contract.Result<int>() == 0); var before = Count; _ = string.Join(\",\", t, t); return Count - before; }"
    )]
    [TestCase(
        "[DoesNotThrow] public static string M(string s, string a, string b, bool f) { s += $\"{a}:{(f ? a : b)}:{b}\"; return s; }"
    )]
    [TestCase(
        "[DoesNotThrow] public static string M(string a, string b, bool f) { int z = 0; try { return $\"prefix {a} \" + $\"middle {b} {(f ? (1 / z).ToString() : (2 / z).ToString())} end {a}\"; } catch (DivideByZeroException) { return \"\"; } }"
    )]
    [TestCase("[ZeroAllocations] public static string M(Span<char> s) => $\"{s}\";")]
    public async Task EffectsAllocationsAndPrefixFaultsAreNotProvenAway(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    private static async Task<WorkerClaimResult> ResultAsync(string member)
    {
        ArgumentNullException.ThrowIfNull(member);
        var source = Types + "public static class C { public static int Count; " + member + " }\n";
        var token = TestContext.CurrentContext.CancellationToken;
        var parseOptions = new CSharpParseOptions(LanguageVersion.CSharp13, preprocessorSymbols: [Contract.ConditionalSymbol]);
        var compilation = CSharpCompilation.Create(
            "TotalArtifact",
            [CSharpSyntaxTree.ParseText(source, parseOptions, "Subject.cs", cancellationToken: token)],
            TestMetadataReferences.ReferencePackWithSharpProof,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable)
        );
        CompilationAssert.NoErrors(compilation);
        var discovery = new ClaimManifestBuilder(compilation).Build();
        var artifact = CompilerManifestArtifactProducer.Create(
            compilation,
            "/project",
            "net10.0",
            WorkerFeatureSet.All,
            discovery,
            WorkerBudgets.DefaultMaximumExpressionDepth,
            token
        );
        using var project = await ShadowTestProject.CreateAsync(artifact);
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, token);
        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete), string.Join("; ", response.Errors));
        var claim = response.Manifest.Claims.Single(static claim =>
            claim.CallableId.Contains("C.M", StringComparison.Ordinal)
            && claim.Kind is WorkerClaimKind.Postcondition or WorkerClaimKind.Effect
        );
        return response.ClaimResults.Single(result => result.ClaimId == claim.ClaimId);
    }
}
