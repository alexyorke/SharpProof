using NUnit.Framework;
using SharpProof.CompilerCollector;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class SynchronizedAndGenericCatchVerificationTests
{
    private const string Preamble = """
        #nullable enable
        using System;
        using System.IO;
        using System.Runtime.CompilerServices;
        using SharpProof.Attributes;
        """;

    [TestCase(
        "public static class C { [AllowedCapabilities(SharpProofCapability.Synchronization)] [MethodImpl(MethodImplOptions.Synchronized)] public static int M(int x) => x + 1; }"
    )]
    [TestCase(
        "public sealed class C { private int _n; [AllowedCapabilities(SharpProofCapability.Synchronization)] [MethodImpl(MethodImplOptions.Synchronized)] public int M() => _n; }"
    )]
    [TestCase(
        "public static class C { [AllowedCapabilities(SharpProofCapability.None)] [MethodImpl(MethodImplOptions.Synchronized)] public static int M(int x) { Contract.Requires(x > 0); Contract.Requires(x < 0); return x; } }"
    )]
    [TestCase(
        "public static class C { [EffectContract(SharpProofEffect.Throws | SharpProofEffect.Allocates, ThrownExceptions = [typeof(DivideByZeroException)], Complete = true)] public static int M<T>(int x) where T : Exception { try { return 10 / x; } catch (T) { return 0; } } }"
    )]
    [TestCase(
        "public static class C { [DoesNotThrow] public static int M<T>(int x) where T : Exception { Contract.Requires(x != 0); try { return 10 / x; } catch (T) { return 0; } } }"
    )]
    [TestCase(
        "public static class C { [DoesNotThrow] public static int M(int x) { return Helper<DivideByZeroException>(x); } static int Helper<T>(int x) where T : Exception { try { return 10 / x; } catch (T) { return 0; } } }"
    )]
    [TestCase(
        "public static class C { [DoesNotThrow] public static void M<T>(T error) where T : IOException { try { throw error; } catch (IOException) { } catch (NullReferenceException) { } } }"
    )]
    [TestCase(
        "public static class C { [DoesNotThrow] public static void M<TBase, T>(T error) where TBase : IOException where T : TBase { try { throw error; } catch (IOException) { } catch (NullReferenceException) { } } }"
    )]
    public async Task SoundClaimsOnSynchronizedMethodsAndGenericCatchesAreProven(string body)
    {
        ArgumentNullException.ThrowIfNull(body);

        var result = await ResultAsync(Preamble + "\n" + body + "\n", TestContext.CurrentContext.CancellationToken);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase("[AllowedCapabilities(SharpProofCapability.Synchronization)] [MethodImpl(MethodImplOptions.Synchronized)] public static int M() => 1;", nameof(WorkerClaimReason.UnsupportedContract))]
    [TestCase("[EnforcePure] [MethodImpl(MethodImplOptions.Synchronized)] public int M() => 1;", nameof(WorkerClaimReason.UnsupportedBody))]
    [TestCase("[MethodImpl(MethodImplOptions.Synchronized)] public int Other() => 1; [EnforcePure] public static int M() => 1;", nameof(WorkerClaimReason.UnsupportedBody))]
    public async Task ClaimsOnUnloadableValueTypesAreUnknown(string members, string expectedReason)
    {
        var result = await ResultAsync(Preamble + "\npublic struct S { " + members + " }", TestContext.CurrentContext.CancellationToken);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Unknown));
        Assert.That(result.Reason.ToString(), Is.EqualTo(expectedReason));
    }

    [TestCase(
        "public static class C { [EnforcePure] [MethodImpl(MethodImplOptions.Synchronized)] public static int M(int x) => x + 1; }"
    )]
    [TestCase(
        "public static class C { [AllowedCapabilities(SharpProofCapability.None)] [MethodImpl(MethodImplOptions.Synchronized)] public static int M(int x) => x; }"
    )]
    [TestCase(
        "public sealed class C { private int _n; [EnforcePure] [MethodImpl(MethodImplOptions.Synchronized)] public int M() => _n; }"
    )]
    [TestCase(
        "public static class C { [EffectContract(SharpProofEffect.Allocates, Complete = true)] [MethodImpl(MethodImplOptions.Synchronized)] public static int M(int x) => x; }"
    )]
    [TestCase(
        "public static class C { [MethodImpl(MethodImplOptions.Synchronized)] static int Inner(int x) => x; [AllowedCapabilities(SharpProofCapability.None)] public static int M(int x) => Inner(x); }"
    )]
    public async Task SynchronizedMethodsRefutePurityAndNoCapabilityClaims(string body)
    {
        ArgumentNullException.ThrowIfNull(body);

        var result = await ResultAsync(Preamble + "\n" + body + "\n", TestContext.CurrentContext.CancellationToken);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Refuted), result.Reason.ToString());
        Assert.That(result.EffectCertainty, Is.EqualTo(WorkerEffectEvidenceCertainty.DefiniteViolation));
    }

    [TestCase(
        "public static class C { [DoesNotThrow] public static int M<T>(int x) where T : Exception { try { return 10 / x; } catch (T) { return 0; } } }"
    )]
    [TestCase(
        "public static class C { [DoesNotThrow] public static int M<T>(int x) where T : IOException { try { return 10 / x; } catch (T) { return 0; } } }"
    )]
    [TestCase(
        "public static class C { [DoesNotThrow] public static int M(int x) { return Helper<InvalidOperationException>(x); } static int Helper<T>(int x) where T : Exception { try { return 10 / x; } catch (T) { return 0; } } }"
    )]
    [TestCase(
        "public static class C { [DoesNotThrow] public static void M<T>(T error) where T : IOException { try { throw error; } catch (IOException) { } } }"
    )]
    [TestCase(
        "public static class C { [DoesNotThrow] public static void M<T>(T error) where T : IOException { try { throw error; } catch (FileNotFoundException) { } catch (NullReferenceException) { } } }"
    )]
    [TestCase(
        "public static class C { [DoesNotThrow] public static void M<T>(T error) where T : IOException { try { throw error; } catch (FileNotFoundException) { throw null!; } catch (Exception) { } } }"
    )]
    [TestCase(
        "public static class C { [DoesNotThrow] public static void M<T>(IOException error) where T : IOException { try { throw error; } catch (T) { } catch (NullReferenceException) { } } }"
    )]
    public async Task UnsoundClaimsOnGenericCatchesAreNotProven(string body)
    {
        ArgumentNullException.ThrowIfNull(body);

        var result = await ResultAsync(Preamble + "\n" + body + "\n", TestContext.CurrentContext.CancellationToken);

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    private static async Task<WorkerClaimResult> ResultAsync(string source, CancellationToken cancellationToken)
    {
        var compilation = TestCompilation.Create("SyncGenericCatchWorker", [("Subject.cs", source)]);
        CompilationAssert.NoErrors(compilation);
        var artifact = CompilerManifestArtifactProducer.Create(
            compilation,
            "/project",
            "net8.0",
            WorkerFeatureSet.All,
            new ClaimManifestBuilder(compilation).Build(),
            WorkerBudgets.DefaultMaximumExpressionDepth,
            cancellationToken
        );
        using var project = await ShadowTestProject.CreateAsync(artifact);
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, cancellationToken);
        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));
        var claim = response.Manifest.Claims.Single(static claim =>
            (claim.CallableId.Contains("C.M", StringComparison.Ordinal) || claim.CallableId.Contains("S.M", StringComparison.Ordinal))
            && claim.Kind is WorkerClaimKind.Postcondition or WorkerClaimKind.Effect
        );
        return response.ClaimResults.Single(result => result.ClaimId == claim.ClaimId);
    }
}
