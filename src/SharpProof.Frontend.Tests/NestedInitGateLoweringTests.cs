using System.Collections.Immutable;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class NestedInitGateLoweringTests
{
    private const string EffectfulOuter =
        "public static class Outer { static Outer() { System.Console.WriteLine(); } ";

    private static ImmutableArray<string> CallNames(TypedProgramSubject subject, FrontendProgramLoweringResult lowered)
    {
        return lowered.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>()
            .Select(call => subject.Factory.GetString(subject.Factory.GetMemberInfo(call.Member).Name)).ToImmutableArray();
    }

    [Test]
    public void StaticMethodGroupOnCleanNestedTypeSkipsInitializingCall()
    {
        using var subject = TypedProgramSubject.Create(
            "System.Func<int,int> Target() => Outer.Inner.Conv;",
            EffectfulOuter + "public static class Inner { public static int Seed = 3; public static int Conv(int v) => v + Seed; } }",
            admitsUnknownCalls: true);
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var names = CallNames(subject, lowered);
        Assert.That(names.Any(name => name.Contains("method-group", StringComparison.Ordinal)), Is.True, "direct delegate allocation expected");
        Assert.That(names.Any(name => name.Contains("method-group-init", StringComparison.Ordinal)), Is.False, "initializing call must be skipped for a clean nested declaring type");
    }

    [Test]
    public void StaticMethodGroupOnEffectfulNestedTypeKeepsInitializingCall()
    {
        using var subject = TypedProgramSubject.Create(
            "System.Func<int,int> Target() => Outer.Inner.Conv;",
            EffectfulOuter + "public static class Inner { public static int Seed = System.Console.Read(); public static int Conv(int v) => v + Seed; } }",
            admitsUnknownCalls: true);
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        Assert.That(CallNames(subject, lowered).Any(name => name.Contains("method-group-init", StringComparison.Ordinal)), Is.True, "effectful nested declaring type must keep the initializing call");
    }

    [Test]
    public void DeconstructOnCleanNestedTypeLowersExactly()
    {
        using var subject = TypedProgramSubject.Create(
            "int Target(Outer.Inner v) { var (a, b) = v; return a + b; }",
            EffectfulOuter + "public sealed class Inner { public static int Seed = 3; public int A; public int B; public void Deconstruct(out int a, out int b) { a = A; b = B; } } }",
            admitsUnknownCalls: true);
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
    }

    [Test]
    public void DeconstructOnEffectfulNestedTypeStillAbstains()
    {
        using var subject = TypedProgramSubject.Create(
            "int Target(Outer.Inner v) { var (a, b) = v; return a + b; }",
            EffectfulOuter + "public sealed class Inner { public static int Seed = System.Console.Read(); public int A; public int B; public void Deconstruct(out int a, out int b) { a = A; b = B; } } }",
            admitsUnknownCalls: true);
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.False);
    }
}
