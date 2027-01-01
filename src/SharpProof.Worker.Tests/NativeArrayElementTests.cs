using System.Collections.Immutable;
using NUnit.Framework;
using SharpProof.CompilerArtifact;
using SharpProof.Ir;
using SharpProof.Smt;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
internal sealed class NativeArrayElementTests
{
    private const string Guarded = "Contract.Requires(values != null && values.Length > 2); ";

    [TestCase("Contract.Requires(values == null); values[0] = 1;", IrExceptionKind.NullReference)]
    [TestCase("Contract.Requires(values != null); values[0] = 1;", IrExceptionKind.IndexOutOfRange)]
    [TestCase("Contract.Requires(values != null); values[0]++;", IrExceptionKind.IndexOutOfRange)]
    [TestCase("Contract.Requires(values == null); values[^1] += 1;", IrExceptionKind.NullReference)]
    [TestCase("Contract.Requires(values != null); values[^1] += 1;", IrExceptionKind.IndexOutOfRange)]
    public async Task StoresFaultOnNullAndBounds(string body, IrExceptionKind kind)
    {
        ArgumentNullException.ThrowIfNull(body);

        var result = await NativeExceptionEffectVerifier.VerifyAsync(
            Prepare("[DoesNotThrow] public static void Target(int[] values) { " + body + " }"),
            new WorkerBudgets(),
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );

        Assert.That(result.Outcome, Is.TypeOf<RefutedOutcome>(), result.Reason.ToString());
        Assert.That(result.ExceptionWitness!.Kind, Is.EqualTo(kind));
    }

    [Test]
    public async Task FromEndUpdatesKeepTheirHeapWrite()
    {
        var result = await NativeEffectSiteVerifier.VerifyPurityAsync(
            Prepare("[EnforcePure] public static void Target(int[] values) { " + Guarded + "values[^2]--; }"),
            new WorkerBudgets(),
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );
        Assert.That(result.Outcome, Is.TypeOf<RefutedOutcome>(), result.Reason.ToString());
        Assert.That(result.WriteWitness, Is.Not.Null);
    }

    [TestCase("offset > 0 && offset <= values.Length", "values[^offset]--;", true)]
    [TestCase("offset >= 0 && offset <= values.Length", "values[^offset]--;", false)]
    [TestCase("offset > 0 && offset <= values.Length", "values[^offset] ^= 7;", true)]
    [TestCase("offset > 0", "values[^offset] ^= 7;", false)]
    [TestCase("offset > 0 && offset <= values.Length", "checked { values[^offset]--; }", false)]
    public async Task FromEndUpdatesRequireValidOffsetsAndPreserveOverflow(string condition, string body, bool proven)
    {
        var preparation = Prepare(
            "[DoesNotThrow] public static void Target(int[] values, int offset) { " +
            "Contract.Requires(values != null && " + condition + "); " + body + " }");
        Assert.That(preparation.Total, Is.Not.Null);
        var result = await NativeExceptionEffectVerifier.VerifyAsync(
            preparation, new WorkerBudgets(), cancellationToken: TestContext.CurrentContext.CancellationToken);
        Assert.That(result.Outcome is ProvenOutcome, Is.EqualTo(proven), result.Reason.ToString());
    }

    [TestCase("flag ? 123 : 43", WorkerClaimOutcome.Proven)]
    [TestCase("flag ? 3 : 43", WorkerClaimOutcome.Refuted)]
    public async Task FromEndUpdatesReadBeforeTheRightHandSideWrites(string expected, WorkerClaimOutcome outcome)
    {
        var preparation = Prepare(
            "public static int Target(bool flag) { Contract.Ensures(Contract.Result<int>() == (" + expected + ")); " +
            "var a = new[] { 5, 7 }; int n = 2; a[^(n++)] ^= flag ? (a[0] = 9) : 1; return a[0] * 10 + n; }",
            effects: false);
        Assert.That(await PostconditionAsync(preparation), Is.EqualTo(outcome));
    }

    [Test]
    public async Task GuardedStoresNeitherThrowNorAllocate()
    {
        var preparation = Prepare(
            "[DoesNotThrow, ZeroAllocations] public static void Target(int[] values) { "
                + Guarded
                + "values[1] = 5; values[2]++; values[0] += values[1]; values[^1] += 1; }"
        );
        var exceptions = await NativeExceptionEffectVerifier.VerifyAsync(
            preparation,
            new WorkerBudgets(),
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );
        var allocations = await NativeEffectSiteVerifier.VerifyAsync(
            preparation,
            new WorkerBudgets(),
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exceptions.Outcome, Is.TypeOf<ProvenOutcome>(), exceptions.Reason.ToString());
            Assert.That(allocations.Outcome, Is.TypeOf<ProvenOutcome>(), allocations.Reason.ToString());
        }
    }

    [Test]
    public async Task StoresAreImpure()
    {
        var result = await NativeEffectSiteVerifier.VerifyPurityAsync(
            Prepare("[EnforcePure] public static void Target(int[] values) { " + Guarded + "values[0] = 1; }"),
            new WorkerBudgets(),
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );

        Assert.That(result.Outcome, Is.TypeOf<RefutedOutcome>(), result.Reason.ToString());
        Assert.That(result.WriteWitness, Is.Not.Null);
    }

    [Test]
    public async Task GuardedUnsignedStoresDoNotThrow()
    {
        var result = await NativeExceptionEffectVerifier.VerifyAsync(
            Prepare(
                "[DoesNotThrow] public static void Target(int[] values, uint index) { "
                    + "Contract.Requires(values != null && index < (uint)values.Length); values[index] = 1; values[index] &= 5; }"
            ),
            new WorkerBudgets(),
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );

        Assert.That(result.Outcome, Is.TypeOf<ProvenOutcome>(), result.Reason.ToString());
    }

    [TestCase("long", "index >= 0 && index < (long)values.Length", true)]
    [TestCase("ulong", "index < (ulong)values.Length", true)]
    [TestCase("long", "index == -1", false)]
    [TestCase("long", "index == 4294967296L", false)]
    [TestCase("ulong", "index == 4294967296UL", false)]
    [TestCase("ulong", "index == ulong.MaxValue", false)]
    public async Task WideArrayReadsRespectFullIndexBounds(string type, string condition, bool proven)
    {
        var preparation = Prepare(
            $"[DoesNotThrow] public static int Target(int[] values, {type} index) {{ "
            + $"Contract.Requires(values != null && values.Length > 0 && {condition}); return values[index]; }}");
        Assert.That(preparation.Total, Is.Not.Null);
        var result = await NativeExceptionEffectVerifier.VerifyAsync(
            preparation,
            new WorkerBudgets(),
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );
        Assert.That(result.Outcome is ProvenOutcome, Is.EqualTo(proven), result.Reason.ToString());
    }

    [TestCase("return values[index];", true)]
    [TestCase("values[index] = new object(); return null;", false)]
    public async Task UnsignedReferenceElementsKeepBoundsAndCovariance(string body, bool proven)
    {
        ArgumentNullException.ThrowIfNull(body);

        var result = await NativeExceptionEffectVerifier.VerifyAsync(
            Prepare(
                "[DoesNotThrow] public static object Target(object[] values, uint index) { "
                    + "Contract.Requires(values != null && index < (uint)values.Length); "
                    + body
                    + " }"
            ),
            new WorkerBudgets(),
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );

        Assert.That(result.Outcome is ProvenOutcome, Is.EqualTo(proven), result.Reason.ToString());
        Assert.That(result.Outcome, Is.Not.TypeOf<RefutedOutcome>());
    }

    [TestCase(1U)]
    [TestCase(0x80000000U)]
    [TestCase(uint.MaxValue)]
    public async Task UnsignedBoundsCounterexampleKeepsOriginalIndex(uint index)
    {
        var preparation = Prepare(
            "[DoesNotThrow] public static void Target(int[] values, uint index) { "
                + "Contract.Requires(values != null && values.Length == 1 && index == "
                + index.ToString(System.Globalization.CultureInfo.InvariantCulture)
                + "U); values[index] = 1; }"
        );
        var result = await NativeExceptionEffectVerifier.VerifyAsync(
            preparation,
            new WorkerBudgets(),
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );

        Assert.That(result.Outcome, Is.TypeOf<RefutedOutcome>(), result.Reason.ToString());
        Assert.That(result.ExceptionWitness!.Kind, Is.EqualTo(IrExceptionKind.IndexOutOfRange));
        Assert.That(result.EntryModel![preparation.Total!.Parameters[1].Entry].IntegerBits, Is.EqualTo((ulong)index));
    }

    [TestCase("Contract.Ensures(Contract.Result<int>() == 2); values[0] = 1; return values[0];")]
    [TestCase("Contract.Ensures(values[0] == 2); values[0] = 1; return 0;")]
    public async Task ReadsAfterStoresAreNeverStale(string body)
    {
        ArgumentNullException.ThrowIfNull(body);

        var preparation = Prepare(
            "public static int Target(int[] values) { "
                + "Contract.Requires(values != null && values.Length == 1 && values[0] == 2); "
                + body
                + " }",
            effects: false
        );

        Assert.That(await PostconditionAsync(preparation), Is.Not.EqualTo(WorkerClaimOutcome.Proven));
    }

    [TestCase("string")]
    [TestCase("object")]
    [TestCase("T")]
    public async Task NonScalarElementReadsKeepExactBounds(string element)
    {
        ArgumentNullException.ThrowIfNull(element);

        var result = await NativeExceptionEffectVerifier.VerifyAsync(
            Prepare(
                "[DoesNotThrow] public static "
                    + element
                    + " Target<T>("
                    + element
                    + "[] values) { Contract.Requires(values != null && values.Length > 0); return values[0]; }"
            ),
            new WorkerBudgets(),
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );

        Assert.That(result.Outcome, Is.TypeOf<ProvenOutcome>(), result.Reason.ToString());
    }

    [Test]
    public async Task MultidimensionalReadsAreApproximations()
    {
        var exceptions = await NativeExceptionEffectVerifier.VerifyAsync(
            Prepare("[DoesNotThrow] public static long Target(long[,] grid) { Contract.Requires(grid != null); return grid[0, 1]; }"),
            new WorkerBudgets(),
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );
        var capabilities = await NativeEffectSiteVerifier.VerifyCapabilitiesAsync(
            Prepare("[AllowedCapabilities(SharpProofCapability.None)] public static long Target(long[,] grid) { return grid[0, 1]; }"),
            new WorkerBudgets(),
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exceptions.Outcome, Is.Not.TypeOf<ProvenOutcome>());
            Assert.That(exceptions.Outcome, Is.Not.TypeOf<RefutedOutcome>());
            Assert.That(capabilities.Outcome, Is.TypeOf<ProvenOutcome>(), capabilities.Reason.ToString());
        }
    }

    private static async Task<WorkerClaimOutcome> PostconditionAsync(CompilerCallablePreparation preparation)
    {
        ArgumentNullException.ThrowIfNull(preparation);
        var resultBuilder = ImmutableArray.CreateBuilder<WorkerClaimResult>();
        await TotalCallableVerifier.VerifyAsync(
            preparation,
            new WorkerBudgets(),
            check =>
            {
                ArgumentNullException.ThrowIfNull(check);
                resultBuilder.Add(CallableClaimResultAssembler.FromTotal(preparation, check));
            },
            null,
            TestContext.CurrentContext.CancellationToken
        );
        var results = resultBuilder.ToImmutable();
        return results.Length == 0 ? WorkerClaimOutcome.Unknown : results[^1].Outcome;
    }

    private static CompilerCallablePreparation Prepare(string method, bool effects = true)
    {
        ArgumentNullException.ThrowIfNull(method);
        var artifact = CompilerTotalCallableArtifactTests.CreateArtifact(
            "using SharpProof.Attributes; public static class C { " + method + " }"
        );
        CompilerManifestArtifactJson.DeserializePrepared(
            CompilerManifestArtifactJson.SerializeProducerValidated(
                artifact,
                cancellationToken: TestContext.CurrentContext.CancellationToken
            ),
            out var preparations,
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );
        return preparations.Single(preparation =>
            effects ? preparation.EffectClaims.Length != 0 : preparation.Entry.CallableId.Contains("C.Target", StringComparison.Ordinal)
        );
    }
}
