using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using NUnit.Framework;
using SharpProof.CompilerArtifact;
using SharpProof.Smt;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

// The compiler splices the arguments of a String.Concat(string, string) call
// that is an operand of `+` into the enclosing chain. With more than four
// spliced operands it calls the span or array overload, which allocates even
// when only one operand is nonempty.
[TestFixture]
public sealed class ConcatenationCallOperandAllocationTests
{
    private const string Empty = "(x == 0 ? \"\" : \"\")";
    private const string Letter = "(x == 0 ? \"a\" : \"b\")";

    private static readonly ImmutableArray<string> s_spliced =
    [
        "return (string.Concat(" + Letter + ", " + Empty + ") + " + Empty + " + " + Empty + " + " + Empty + ").Length;",
        "return (" + Empty + " + " + Empty + " + " + Empty + " + string.Concat(" + Letter + ", " + Empty + ")).Length;",
        "return ((string.Concat(" + Letter + ", " + Empty + ")) + " + Empty + " + " + Empty + " + " + Empty + ").Length;",
        "return (string.Concat(" + Letter + ", " + Empty + ") + string.Concat(" + Empty + ", " + Empty + ") + " + Empty + ").Length;",
        "return (string.Concat(string.Concat("
            + Letter
            + ", "
            + Empty
            + "), "
            + Empty
            + ") + "
            + Empty
            + " + "
            + Empty
            + " + "
            + Empty
            + ").Length;",
        "return (string.Concat(" + Letter + " + " + Empty + ", " + Empty + ") + " + Empty + " + " + Empty + " + " + Empty + ").Length;",
        "string a = " + Letter + "; string e = " + Empty + "; return (string.Concat(a, e) + e + e + e).Length;",
        "return ((string)string.Concat(" + Letter + ", " + Empty + ")! + " + Empty + " + " + Empty + " + " + Empty + ").Length;",
    ];

    private static readonly ImmutableArray<string> s_separate =
    [
        "return string.Concat(" + Letter + " + " + Empty + " + " + Empty + " + " + Empty + ", " + Empty + ").Length;",
        "return ((x == 0 ? string.Concat("
            + Letter
            + ", "
            + Empty
            + ") : "
            + Empty
            + ") + "
            + Empty
            + " + "
            + Empty
            + " + "
            + Empty
            + ").Length;",
        "return (" + Letter + " + " + Empty + " + " + Empty + " + " + Empty + ").Length;",
        "return string.Concat(" + Letter + ", " + Empty + ").Length;",
    ];

    [TestCase(0)]
    [TestCase(1)]
    [TestCase(2)]
    [TestCase(3)]
    [TestCase(4)]
    [TestCase(5)]
    [TestCase(6)]
    [TestCase(7)]
    public async Task SplicedConcatCallOperandCannotProveZeroAllocations(int index)
    {
        if (index < 0)
        {
            throw new System.ArgumentException("Value must be initialized.", nameof(index));
        }

        var source = Source(s_spliced[index]);
        foreach (var optimization in ImmutableArray.Create(OptimizationLevel.Debug, OptimizationLevel.Release))
        {
            foreach (var input in ImmutableArray.Create(0, 1))
            {
                Assert.That(AllocatedBytes(source, optimization, input), Is.GreaterThan(0), optimization + " x=" + input);
            }
        }
        var native = await NativeEffectSiteVerifier.VerifyAsync(
            Prepare(source),
            new WorkerBudgets(),
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );

        Assert.That(native.Outcome, Is.Not.TypeOf<ProvenOutcome>(), native.Reason.ToString());
    }

    [TestCase(0)]
    [TestCase(1)]
    [TestCase(2)]
    [TestCase(3)]
    public async Task SeparateConcatenationsStillProveZeroAllocations(int index)
    {
        if (index < 0)
        {
            throw new System.ArgumentException("Value must be initialized.", nameof(index));
        }

        var source = Source(s_separate[index]);
        foreach (var optimization in ImmutableArray.Create(OptimizationLevel.Debug, OptimizationLevel.Release))
        {
            foreach (var input in ImmutableArray.Create(0, 1))
            {
                Assert.That(AllocatedBytes(source, optimization, input), Is.Zero, optimization + " x=" + input);
            }
        }
        var native = await NativeEffectSiteVerifier.VerifyAsync(
            Prepare(source),
            new WorkerBudgets(),
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );

        Assert.That(native.Outcome, Is.TypeOf<ProvenOutcome>(), native.Reason.ToString());
    }

    [Test]
    public async Task NonemptyConcatCallStillRefutesZeroAllocations()
    {
        var source = Source("return string.Concat(" + Letter + ", " + Letter + ").Length;");

        Assert.That(AllocatedBytes(source, OptimizationLevel.Release, 0), Is.GreaterThan(0));

        var native = await NativeEffectSiteVerifier.VerifyAsync(
            Prepare(source),
            new WorkerBudgets(),
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );

        Assert.That(native.Outcome, Is.TypeOf<RefutedOutcome>(), native.Reason.ToString());
    }

    private static string Source(string body)
    {
        System.ArgumentNullException.ThrowIfNull(body);
        return "using SharpProof.Attributes; public static class C { [ZeroAllocations] public static int Target(int x) { " + body + " } }";
    }

    private static CompilerCallablePreparation Prepare(string source)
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
        return preparations.Single();
    }

    private static long AllocatedBytes(string source, OptimizationLevel optimization, int input)
    {
        System.ArgumentNullException.ThrowIfNull(source);
        var compilation = TestCompilation.Create("ConcatCallOperandRuntime", source);
        using var image = new MemoryStream();
        var emission = compilation.WithOptions(compilation.Options.WithOptimizationLevel(optimization)).Emit(image);
        Assert.That(emission.Success, Is.True, string.Join("\n", emission.Diagnostics));
        image.Position = 0;
        var context = new System.Runtime.Loader.AssemblyLoadContext("ConcatCallOperandRuntime", isCollectible: true);
        try
        {
            var run = context.LoadFromStream(image).GetType("C")!.GetMethod("Target")!.CreateDelegate<Func<int, int>>();
            for (var repeat = 0; repeat < 3; repeat++)
            {
                run(input);
            }
            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var repeat = 0; repeat < 32; repeat++)
            {
                run(input);
            }
            return GC.GetAllocatedBytesForCurrentThread() - before;
        }
        finally
        {
            context.Unload();
        }
    }
}
