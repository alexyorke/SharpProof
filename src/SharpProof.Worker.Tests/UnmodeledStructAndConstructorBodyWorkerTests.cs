using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
internal sealed class UnmodeledStructAndConstructorBodyWorkerTests
{
    [TestCase(
        "public readonly struct Point { public double X { get; } public double Y { get; } "
            + "[EnforcePure] public Point(double x, double y) { X = x; Y = y; } }",
        WorkerClaimOutcome.Proven
    )]
    [TestCase(
        "public struct Box<T> { private T _value; [EnforcePure] public Box(T value) { _value = value; } }",
        WorkerClaimOutcome.Proven
    )]
    [TestCase(
        "[System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)] "
            + "public struct Header { public int Kind; public System.Guid Id; "
            + "[EnforcePure] public Header(int kind, System.Guid id) { Kind = kind; Id = id; } }",
        WorkerClaimOutcome.Proven
    )]
    [TestCase(
        "public ref struct Slice { private System.ReadOnlySpan<byte> _data; public int Position; "
            + "[EnforcePure] public Slice(System.ReadOnlySpan<byte> data) { _data = data; Position = 0; } }",
        WorkerClaimOutcome.Proven
    )]
    [TestCase(
        "public struct Positive { public double Scale; public int Count; "
            + "[AllowedExceptions(typeof(System.ArgumentException))] "
            + "public Positive(int count, double scale) { if (count < 0) throw new System.ArgumentException(\"negative\"); Count = count; Scale = scale; } }",
        WorkerClaimOutcome.Proven
    )]
    [TestCase(
        "public struct Positive { public double Scale; public int Count; "
            + "[AllowedExceptions(typeof(System.DivideByZeroException))] "
            + "public Positive(int divisor, double scale) { Count = 100 / divisor; Scale = scale; } }",
        WorkerClaimOutcome.Proven
    )]
    [TestCase(
        "public struct Positive { public double Scale; public int Count; "
            + "[DoesNotThrow] public Positive(int count, double scale) { if (count < 0) throw new System.ArgumentException(\"negative\"); Count = count; Scale = scale; } }",
        WorkerClaimOutcome.Refuted
    )]
    [TestCase(
        "public static class Log { public static int Count; } "
            + "public struct Impure { public double Value; [EnforcePure] public Impure(double value) { Log.Count++; Value = value; } }",
        WorkerClaimOutcome.Refuted
    )]
    [TestCase(
        "public struct FailingInit { public int Seed = Fail(); public double Value; "
            + "static int Fail() => throw new System.InvalidOperationException(); "
            + "[DoesNotThrow] public FailingInit(double value) { Value = value; } }",
        WorkerClaimOutcome.Refuted
    )]
    public async Task UnmodeledStructConstructorClaimsAreVerifiedSoundly(string source, WorkerClaimOutcome expected)
    {
        ArgumentNullException.ThrowIfNull(source);

        var result = await VerifySingleEffectClaimAsync("using SharpProof.Attributes;\n" + source);

        Assert.That(result.Outcome, Is.EqualTo(expected), result.Reason.ToString());
    }

    [TestCase(
        "public readonly struct Pair { public double First { get; } public double Second { get; } "
            + "[EnforcePure] public Pair(double x) : this(x, x) { } "
            + "private Pair(double first, double second) { First = first; Second = second; } }"
    )]
    [TestCase(
        "public class Base { public Base() { Init(); } protected virtual void Init() { } } "
            + "public sealed class Derived : Base { [DoesNotThrow] public Derived() { } }"
    )]
    [TestCase(
        "public class Base { static Base() { System.Console.WriteLine(); } public Base() { } } "
            + "public sealed class Derived : Base { [EnforcePure] public Derived() { } }"
    )]
    [TestCase(
        "public class Base { private static int s = System.Environment.ProcessorCount; public Base() { } } "
            + "public sealed class Derived : Base { [DoesNotThrow] public Derived() { } }"
    )]
    public async Task OpaqueChainedConstructorsAreNeverFalselyProven(string source)
    {
        ArgumentNullException.ThrowIfNull(source);

        var result = await VerifySingleEffectClaimAsync("using SharpProof.Attributes;\n" + source);

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    private static async Task<WorkerClaimResult> VerifySingleEffectClaimAsync(string source)
    {
        ArgumentNullException.ThrowIfNull(source);
        using var project = await ShadowTestProject.CreateAsync(source);
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(
            project.Request,
            project.Snapshot,
            TestContext.CurrentContext.CancellationToken
        );

        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete), string.Join("; ", response.Errors));

        var claim = response.Manifest.Claims.Single(static item => item.Kind == WorkerClaimKind.Effect);
        return response.ClaimResults.Single(item => item.ClaimId == claim.ClaimId);
    }
}
