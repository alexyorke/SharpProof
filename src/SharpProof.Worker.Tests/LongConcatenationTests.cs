using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using NUnit.Framework;
using SharpProof.CompilerArtifact;
using SharpProof.Smt;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

// A concatenation of five or more operands, or one built from an interpolation
// of more than four parts, creates a new string from an array, a span or an
// interpolated string handler. It lowers as an unknown string: its content, its
// identity and the absence of allocation are not provable.
[TestFixture]
public sealed class LongConcatenationTests
{
    private const string Letter = "string a = x == 0 ? \"a\" : \"b\"; string e = x == 0 ? \"\" : \"\"; ";
    private const string Padded = "$\"{a}{\"\"}{\"\"}{\"\"}{\"\"}\"";

    private static readonly ImmutableArray<string> s_allocating =
    [
        "return (a + e + e + e + e).Length;",
        "return " + Padded + ".Length;",
        "return (" + Padded + " + \"\").Length;",
        "return ((string)(" + Padded + ") + e).Length;",
        "return ((" + Padded + " + e) + (x == 5 ? e : e)).Length;",
        "return $\"{" + Padded + "}\".Length;",
        // A later hole with control flow captures the earlier chain, which the
        // compiler still splices into the outer one.
        "return $\"{a + e}{e}{e}{(x == 5 ? e : e)}\".Length;",
        "return $\"{a + e + e}{e}{(x == 5 ? e : e)}\".Length;",
        "return $\"{$\"{a}{e}{e}\"}{e}{(x == 5 ? e : e)}\".Length;",
        "return ((a + e + e)! + (x == 5 ? e : e) + e + e).Length;",
        "return (unchecked(a + e + e) + (x == 5 ? e : e) + e + e).Length;",
        "return (unchecked($\"{a}{e}{e}\") + (x == 5 ? e : e) + e + e).Length;",
        "return $\"{(string)(a + e + e)}{e}{(x == 5 ? e : e)}\".Length;",
        "return $\"{string.Concat(a, e)}{e}{e}{(x == 5 ? e : e)}\".Length;",
    ];

    [TestCase(0)]
    [TestCase(1)]
    [TestCase(2)]
    [TestCase(3)]
    [TestCase(4)]
    [TestCase(5)]
    [TestCase(6)]
    [TestCase(7)]
    [TestCase(8)]
    [TestCase(9)]
    [TestCase(10)]
    [TestCase(11)]
    [TestCase(12)]
    [TestCase(13)]
    public async Task HandlerAndArrayStringsCannotProveZeroAllocations(int index)
    {
        if (index < 0)
        {
            throw new System.ArgumentException("Value must be initialized.", nameof(index));
        }

        var source = ZeroAllocations(s_allocating[index]);

        Assert.That(AllocatedBytes(source), Is.GreaterThan(0));

        var native = await VerifyAllocationsAsync(source);

        Assert.That(native.Outcome, Is.Not.TypeOf<ProvenOutcome>(), native.Reason.ToString());
    }

    // Four operands or fewer keep the sole nonempty one, however the chain is
    // split by a later operand with control flow.
    [TestCase("return $\"{a + e}{(x == 5 ? e : e)}\".Length;")]
    [TestCase("return (unchecked(a + e) + (x == 5 ? e : e)).Length;")]
    [TestCase("return ((a + e)! + (x == 5 ? e : e) + e).Length;")]
    [TestCase("return $\"{a}{\"\"}{\"\"}{\"\"}\".Length;")]
    public async Task ShortSplicedChainsStillProveZeroAllocations(string body)
    {
        System.ArgumentNullException.ThrowIfNull(body);

        var source = ZeroAllocations(body);

        Assert.That(AllocatedBytes(source), Is.Zero);

        var native = await VerifyAllocationsAsync(source);

        Assert.That(native.Outcome, Is.TypeOf<ProvenOutcome>(), native.Reason.ToString());
    }

    private static string ZeroAllocations(string body)
    {
        System.ArgumentNullException.ThrowIfNull(body);
        return "using SharpProof.Attributes; public static class C { [ZeroAllocations] public static int Target(int x) { "
            + Letter
            + body
            + " } }";
    }

    private static async Task<PassiveCallableCheckResult> VerifyAllocationsAsync(string source)
    {
        System.ArgumentNullException.ThrowIfNull(source);
        var json = CompilerManifestArtifactJson.SerializeProducerValidated(
            CompilerTotalCallableArtifactTests.CreateArtifact(source),
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );
        CompilerManifestArtifactJson.DeserializePrepared(
            json,
            out var preparations,
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );
        return await NativeEffectSiteVerifier.VerifyAsync(
            preparations.Single(),
            new WorkerBudgets(),
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );
    }

    // The handler copies the one operand left into a new string.
    [TestCase("object r = $\"{a}{\"\"}{\"\"}{\"\"}{\"\"}\"; return a == null || a.Length == 0 || r == (object)a ? 1 : 0;")]
    [TestCase("object r = $\"{a}{\"\"}{\"\"}{\"\"}{\"\"}\" + \"\"; return a == null || a.Length == 0 || r == (object)a ? 1 : 0;")]
    public async Task HandlerStringIsNotItsOperand(string body)
    {
        System.ArgumentNullException.ThrowIfNull(body);

        Assert.That((await VerifyAsync("string a", body)).Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven));
    }

    [TestCase("string a, string b", "var s = \"x\" + a + \"y\" + b + \"z\"; return s != null ? 1 : 0;")]
    [TestCase("string a, string b", "var s = $\"a {a} b {b} c\"; return s != null ? 1 : 0;")]
    [TestCase("string a", "var s = $\"{a}{\"\"}{\"\"}{\"\"}{\"\"}\"; return s != null ? 1 : 0;")]
    [TestCase("string a", "object r = $\"{a}{\"\"}{\"\"}{\"\"}\"; return a == null || r == (object)a ? 1 : 0;")]
    [TestCase("string a, string b, string c", "var s = a + b + c + a + b + c; return 1;")]
    [TestCase("string a, string b", "var s = $\"{a + b}{(a == null ? a : b)}\"; return s != null ? 1 : 0;")]
    [TestCase("string a, string b", "if (a == null) { throw new System.ArgumentException($\"x {a} y {b} z\"); } return 1;")]
    public async Task LongChainsLower(string parameters, string body)
    {
        System.ArgumentNullException.ThrowIfNull(parameters);
        System.ArgumentNullException.ThrowIfNull(body);

        var result = await VerifyAsync(parameters, body);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [Test]
    public async Task LongChainContentIsNotClaimed()
    {
        var result = await VerifyAsync("string a", "var s = \"x\" + a + \"y\" + a + \"z\"; return s.Length >= 3 ? 1 : 0;");

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven));
    }

    [Test]
    public async Task AChainBeyondTheOperandBoundIsNotLowered()
    {
        var result = await VerifyAsync("string a", "var s = a" + string.Concat(Enumerable.Repeat(" + a", 64)) + "; return 1;");

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven));
    }

    private static async Task<WorkerClaimResult> VerifyAsync(string parameters, string body)
    {
        var source =
            "using SharpProof.Attributes; public static class C { public static int M("
            + parameters
            + ") { Contract.Ensures(Contract.Result<int>() == 1); "
            + body
            + " } }";
        using var project = await ShadowTestProject.CreateAsync(source);
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        var claim = response.Manifest.Claims.Single(static claim => claim.Kind == WorkerClaimKind.Postcondition);
        return response.ClaimResults.Single(result => result.ClaimId == claim.ClaimId);
    }

    private static long AllocatedBytes(string source)
    {
        System.ArgumentNullException.ThrowIfNull(source);
        var compilation = TestCompilation.Create("LongConcatenationRuntime", source);
        using var image = new MemoryStream();
        var emission = compilation.WithOptions(compilation.Options.WithOptimizationLevel(OptimizationLevel.Release)).Emit(image);
        Assert.That(emission.Success, Is.True, string.Join("\n", emission.Diagnostics));
        image.Position = 0;
        var context = new System.Runtime.Loader.AssemblyLoadContext("LongConcatenationRuntime", isCollectible: true);
        try
        {
            var run = context.LoadFromStream(image).GetType("C")!.GetMethod("Target")!.CreateDelegate<Func<int, int>>();
            for (var repeat = 0; repeat < 3; repeat++)
            {
                run(0);
            }
            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var repeat = 0; repeat < 32; repeat++)
            {
                run(0);
            }
            return GC.GetAllocatedBytesForCurrentThread() - before;
        }
        finally
        {
            context.Unload();
        }
    }
}
