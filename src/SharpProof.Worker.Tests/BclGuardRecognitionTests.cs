using NUnit.Framework;
using SharpProof.CompilerArtifact;
using SharpProof.Smt;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class BclGuardRecognitionTests
{
    [TestCase(
        "public static int Length(string? s) { Contract.Ensures(Contract.Result<int>() >= 0); System.ArgumentNullException.ThrowIfNull(s); return s.Length; }"
    )]
    [TestCase(
        "public static int NonZero(int x) { Contract.Ensures(Contract.Result<int>() != 0); System.ArgumentOutOfRangeException.ThrowIfZero(x); return x; }"
    )]
    [TestCase(
        "public static int NonNegative(int x) { Contract.Ensures(Contract.Result<int>() >= 0); System.ArgumentOutOfRangeException.ThrowIfNegative(x); return x; }"
    )]
    [TestCase(
        "public static int Positive(int x) { Contract.Ensures(Contract.Result<int>() > 0); System.ArgumentOutOfRangeException.ThrowIfNegativeOrZero(x); return x; }"
    )]
    [TestCase(
        "public static int AtLeast(int x, int min) { Contract.Ensures(Contract.Result<int>() >= min); System.ArgumentOutOfRangeException.ThrowIfLessThan(x, min); return x; }"
    )]
    [TestCase(
        "public static int Above(int x, int min) { Contract.Ensures(Contract.Result<int>() > min); System.ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(x, min); return x; }"
    )]
    [TestCase(
        "public static int AtMost(int x, int max) { Contract.Ensures(Contract.Result<int>() <= max); System.ArgumentOutOfRangeException.ThrowIfGreaterThan(x, max); return x; }"
    )]
    [TestCase(
        "public static int Below(int x, int max) { Contract.Ensures(Contract.Result<int>() < max); System.ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(x, max); return x; }"
    )]
    [TestCase(
        "public static int NotEqual(int x, int forbidden) { Contract.Ensures(Contract.Result<int>() != forbidden); System.ArgumentOutOfRangeException.ThrowIfEqual(x, forbidden); return x; }"
    )]
    [TestCase(
        "public static int Equal(int x, int expected) { Contract.Ensures(Contract.Result<int>() == expected); System.ArgumentOutOfRangeException.ThrowIfNotEqual(x, expected); return x; }"
    )]
    [TestCase(
        "public static bool BoolEqual(bool a, bool b) { Contract.Ensures(Contract.Result<bool>() == b); System.ArgumentOutOfRangeException.ThrowIfNotEqual(a, b); return a; }"
    )]
    [TestCase(
        "public static bool Matches(string? actual, string? expected) { Contract.Ensures(Contract.Result<bool>()); System.ArgumentOutOfRangeException.ThrowIfNotEqual(actual, expected); return actual == expected; }"
    )]
    [TestCase(
        "public static bool Available(string? value) { Contract.Ensures(Contract.Result<bool>()); System.ArgumentOutOfRangeException.ThrowIfEqual(value, \"reserved\"); return value != \"reserved\"; }"
    )]
    [TestCase(
        "public static string? Present(string? value) { Contract.Ensures(Contract.Result<string?>() != null); System.ArgumentOutOfRangeException.ThrowIfEqual(value, (string?)null); return value; }"
    )]
    [TestCase(
        "public static int NonEmpty(string? s) { Contract.Ensures(Contract.Result<int>() > 0); System.ArgumentException.ThrowIfNullOrEmpty(s); return s.Length; }"
    )]
    [TestCase(
        "public static int NonWhiteSpace(string? s) { Contract.Ensures(Contract.Result<int>() > 0); System.ArgumentException.ThrowIfNullOrWhiteSpace(s); return s.Length; }"
    )]
    [TestCase(
        "public enum Level { Low, Medium, High } public static Level Expected(Level x, Level expected) { Contract.Ensures(Contract.Result<Level>() == expected); System.ArgumentOutOfRangeException.ThrowIfNotEqual(x, expected); return x; }"
    )]
    [TestCase(
        "public enum Level { Low, Medium, High } public static Level NotForbidden(Level x, Level forbidden) { Contract.Ensures(Contract.Result<Level>() != forbidden); System.ArgumentOutOfRangeException.ThrowIfEqual(x, forbidden); return x; }"
    )]
    [TestCase(
        "public static bool NotDisposed(bool disposed) { Contract.Ensures(!Contract.Result<bool>()); System.ObjectDisposedException.ThrowIf(disposed, typeof(C)); return disposed; }"
    )]
    [TestCase(
        "public static bool NotDisposedInstance(bool disposed, object owner) { Contract.Ensures(!Contract.Result<bool>()); System.ObjectDisposedException.ThrowIf(disposed, owner); return disposed; }"
    )]
    public async Task BclGuardEstablishesNormalPathInvariant(string method)
    {
        ArgumentNullException.ThrowIfNull(method);

        var result = await VerifyPostconditionAsync(method);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase(
        "public static int Broken(int x) { Contract.Ensures(Contract.Result<int>() > 0); System.ArgumentOutOfRangeException.ThrowIfNegative(x); return x; }"
    )]
    [TestCase(
        "public static int BrokenRange(int x, int min) { Contract.Ensures(Contract.Result<int>() > min); System.ArgumentOutOfRangeException.ThrowIfLessThan(x, min); return x; }"
    )]
    [TestCase(
        "public static bool BrokenDisposed(bool disposed) { Contract.Ensures(Contract.Result<bool>()); System.ObjectDisposedException.ThrowIf(disposed, typeof(C)); return disposed; }"
    )]
    [TestCase(
        "public enum Level { Low, Medium, High } public static Level BrokenEnum(Level x, Level expected) { Contract.Ensures(Contract.Result<Level>() != expected); System.ArgumentOutOfRangeException.ThrowIfNotEqual(x, expected); return x; }"
    )]
    [TestCase(
        "public static string? BrokenNull(string? actual, string? expected) { Contract.Ensures(Contract.Result<string?>() != null); System.ArgumentOutOfRangeException.ThrowIfNotEqual(actual, expected); return actual; }"
    )]
    [TestCase(
        "public static bool BrokenCase(string? value) { Contract.Ensures(Contract.Result<bool>()); System.ArgumentOutOfRangeException.ThrowIfEqual(value, \"reserved\"); return value != \"RESERVED\"; }"
    )]
    [TestCase(
        "public static int BrokenCapture() { Contract.Ensures(false); string value = \"old\"; System.ArgumentOutOfRangeException.ThrowIfEqual(value, value = \"new\"); return 1; }"
    )]
    [TestCase(
        "public static int BrokenNamedCapture() { Contract.Ensures(false); int value = 2; System.ArgumentOutOfRangeException.ThrowIfEqual(other: value, value: value = 3); return 1; }"
    )]
    public async Task BclGuardRefutesStrongerUnestablishedPostcondition(string method)
    {
        ArgumentNullException.ThrowIfNull(method);

        var result = await VerifyPostconditionAsync(method);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Refuted), result.Reason.ToString());
    }

    [TestCase(
        "public static int GuardedPure(string s) { Contract.Requires(s != null); Contract.Ensures(Contract.Result<int>() >= 0); System.ArgumentNullException.ThrowIfNull(s); return s.Length; }"
    )]
    [TestCase(
        "public static int GuardedRangePure(int x) { Contract.Requires(x >= 0); Contract.Ensures(Contract.Result<int>() >= 0); System.ArgumentOutOfRangeException.ThrowIfNegative(x); return x; }"
    )]
    [TestCase(
        "public static void GuardedText(string? value, string? expected) { Contract.Requires(value == expected); System.ArgumentOutOfRangeException.ThrowIfNotEqual(value, expected); }"
    )]
    public async Task UnreachableBclGuardThrowPreservesDoesNotThrowAndZeroAllocations(string method)
    {
        ArgumentNullException.ThrowIfNull(method);

        var preparation = Prepare("[DoesNotThrow, ZeroAllocations] " + method);
        var exceptionResult = await NativeExceptionEffectVerifier.VerifyAsync(
            preparation,
            new WorkerBudgets(),
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );
        var allocResult = await NativeEffectSiteVerifier.VerifyAsync(
            preparation,
            new WorkerBudgets(),
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );

        Assert.That(exceptionResult.Outcome, Is.TypeOf<ProvenOutcome>(), exceptionResult.Reason.ToString());
        Assert.That(allocResult.Outcome, Is.TypeOf<ProvenOutcome>(), allocResult.Reason.ToString());
    }

    [TestCase("[DoesNotThrow] public static void ReachableNull(string? s) { System.ArgumentNullException.ThrowIfNull(s); }")]
    [TestCase("[DoesNotThrow] public static void ReachableNegative(int x) { System.ArgumentOutOfRangeException.ThrowIfNegative(x); }")]
    [TestCase("[DoesNotThrow] public static void ReachableText(string? value) { System.ArgumentOutOfRangeException.ThrowIfEqual(value, value); }")]
    [TestCase("[DoesNotThrow] public static void ReachableEmpty(string? s) { System.ArgumentException.ThrowIfNullOrEmpty(s); }")]
    [TestCase(
        "[DoesNotThrow] public static void ReachableDisposed(bool disposed) { System.ObjectDisposedException.ThrowIf(disposed, typeof(C)); }"
    )]
    public async Task ReachableBclGuardThrowRefutesDoesNotThrow(string method)
    {
        ArgumentNullException.ThrowIfNull(method);

        var preparation = Prepare(method);
        var result = await NativeExceptionEffectVerifier.VerifyAsync(
            preparation,
            new WorkerBudgets(),
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );

        Assert.That(result.Outcome, Is.TypeOf<RefutedOutcome>(), result.Reason.ToString());
    }

    [Test]
    public async Task UserEqualityCannotHideMutation()
    {
        var preparation = Prepare(
            """
            [EnforcePure] public static void Check(Key value) {
                System.ArgumentOutOfRangeException.ThrowIfNotEqual(value, value);
            }
            public sealed class Key : System.IEquatable<Key> {
                public int Calls;
                public bool Equals(Key other) { Calls++; return true; }
            }
            """
        );
        var result = await NativeEffectSiteVerifier.VerifyPurityAsync(
            preparation,
            new WorkerBudgets(),
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );

        Assert.That(result.Outcome, Is.Not.TypeOf<ProvenOutcome>(), result.Reason.ToString());
    }

    [Test]
    public async Task BclGuardHandlesNullLiteralBoxedValueAndNonExactArgumentsSoundly()
    {
        var nullLiteral = await VerifyPostconditionAsync(
            "public static int AlwaysThrows() { Contract.Ensures(false); System.ArgumentNullException.ThrowIfNull((string?)null); return 1; }"
        );

        Assert.That(nullLiteral.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven));
        Assert.That(nullLiteral.Vacuity, Is.EqualTo(WorkerVacuityKind.NoModeledNormalReturn));

        var boxed = await VerifyPostconditionAsync(
            "public static int Boxed(int x) { Contract.Ensures(Contract.Result<int>() == x); System.ArgumentNullException.ThrowIfNull((object)x); return x; }"
        );

        Assert.That(boxed.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Refuted));

        var unsupportedType = await VerifyPostconditionAsync(
            "public static int FloatGuard(double x) { Contract.Ensures(Contract.Result<int>() == 1); System.ArgumentOutOfRangeException.ThrowIfNegative(x); return 1; }"
        );

        Assert.That(unsupportedType.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Refuted));

        var inexactArg = await VerifyPostconditionAsync(
            "public static int InexactArg(int x) { Contract.Ensures(Contract.Result<int>() >= 0); System.ArgumentOutOfRangeException.ThrowIfNegative(x, System.Environment.MachineName); return x; }"
        );

        Assert.That(inexactArg.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Refuted));
    }

    private static async Task<WorkerClaimResult> VerifyPostconditionAsync(string method)
    {
        var source = "using SharpProof.Attributes; public static class C { " + method + " }";
        using var project = await ShadowTestProject.CreateAsync(source);
        var callable = project.Snapshot.Callables.Single();
        if (callable.Total == null)
        {
            return CallableClaimResultAssembler.Unknown(callable, 0, WorkerClaimReason.UnsupportedBody);
        }
        var checks = new Dictionary<string, TotalCallableClaimCheck>(StringComparer.Ordinal);
        await TotalCallableVerifier.VerifyAsync(
            callable,
            project.Request.Budgets,
            check => checks[check.ClaimId] = check,
            TestContext.CurrentContext.CancellationToken
        );
        return CallableClaimResultAssembler.FromTotal(callable, checks.Values.Single());
    }

    private static CompilerCallablePreparation Prepare(string method)
    {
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
        return preparations.Single(static preparation => preparation.EffectClaims.Length != 0);
    }
}
