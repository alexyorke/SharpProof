using System.Collections.Immutable;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class NestedStaticFieldLoweringTests
{
    private const string EffectfulOuter =
        "public static class Outer { static Outer() { System.Console.WriteLine(); } ";

    [TestCase("int Target(int[] items) { int n = items[0]; return Outer.Inner.Flag; }",
        EffectfulOuter + "public static class Inner { public static volatile int Flag = 3; } }")]
    [TestCase("int Target(int[] items) { int n = items[0]; return Outer<int>.Inner.Flag; }",
        "public static class Outer<T> { static Outer() { System.Console.WriteLine(); } "
            + "public static class Inner { public static volatile int Flag = 3; } }")]
    [TestCase("int Target(int[] items) { int n = items[0]; return Outer.Inner<int>.Flag; }",
        EffectfulOuter + "public static class Inner<T> { public static volatile int Flag = 3; } }")]
    [TestCase("int Target(int[] items) { int n = items[0]; return Outer.Middle.Deep.Flag; }",
        EffectfulOuter + "public static class Middle { public static class Deep { public static volatile int Flag = 3; } } }")]
    [TestCase("int Target(int[] items) { int n = items[0]; return Outer.Inner.Flag; }",
        "public struct Outer { static Outer() { System.Console.WriteLine(); } "
            + "public static class Inner { public static volatile int Flag = 3; } }")]
    [TestCase("int Target(int[] items) { int n = items[0]; return Outer.Inner.Local; }",
        EffectfulOuter + "public static class Inner { [System.ThreadStatic] public static int Local = 3; } }")]
    [TestCase("int Target(int[] items) { int n = items[0]; return Outer<int>.Inner.Local; }",
        "public static class Outer<T> { static Outer() { System.Console.WriteLine(); } "
            + "public static class Inner { [System.ThreadStatic] public static int Local = 3; } }")]
    [TestCase("int Target(int[] items) { int n = items[0]; return Outer.Inner<int>.Local; }",
        EffectfulOuter + "public static class Inner<T> { [System.ThreadStatic] public static int Local = 3; } }")]
    [TestCase("int Target(int[] items) { int n = items[0]; return Outer.Middle.Deep.Local; }",
        EffectfulOuter + "public static class Middle { public static class Deep { [System.ThreadStatic] public static int Local = 3; } } }")]
    [TestCase("int Target(int[] items) { int n = items[0]; return Outer.Inner.Local; }",
        "public struct Outer { static Outer() { System.Console.WriteLine(); } "
            + "public static class Inner { [System.ThreadStatic] public static int Local = 3; } }")]
    [TestCase("void Target(int[] items) { int n = items[0]; Outer.Inner.Flag = n; }",
        EffectfulOuter + "public static class Inner { public static volatile int Flag = 3; } }")]
    public void NestedVolatileAndThreadStaticAccessesLowerExactly(string members, string types)
    {
        ArgumentNullException.ThrowIfNull(members);
        ArgumentNullException.ThrowIfNull(types);

        using var subject = TypedProgramSubject.Create(members, types, admitsUnknownCalls: true);
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());

        var calls = lowered.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>().ToImmutableArray();
        if (members.Contains("Flag", StringComparison.Ordinal))
        {
            Assert.That(
                calls.Select(call => IrOpaqueCallSite.Effects(subject.Factory, call.Operation)),
                Is.All.EqualTo(IrOpaqueCallEffects.Synchronizes)
            );
        }
    }

    [TestCase("int Target(int x) { Outer.Inner.Shared = x; return Outer.Inner.Shared; }",
        EffectfulOuter + "public static class Inner { public static int Shared = 3; } }")]
    [TestCase("int Target(int x) { Outer.Inner.Shared += x; return x; }",
        EffectfulOuter + "public static class Inner { public static int Shared = 3; } }")]
    [TestCase("int Target(int x) { Outer.Inner.Shared++; return x; }",
        EffectfulOuter + "public static class Inner { public static int Shared = 3; } }")]
    [TestCase("int Target(int x) { Outer<int>.Inner.Shared = x; return Outer<int>.Inner.Shared; }",
        "public static class Outer<T> { static Outer() { System.Console.WriteLine(); } "
            + "public static class Inner { public static int Shared = 3; } }")]
    [TestCase("int Target(int x) { Outer.Middle.Deep.Shared += x; return x; }",
        EffectfulOuter + "public static class Middle { public static class Deep { public static int Shared = 3; } } }")]
    [TestCase("int Target(int x) { Outer.Inner.Shared = x; return Outer.Inner.Shared; }",
        "public struct Outer { static Outer() { System.Console.WriteLine(); } "
            + "public static class Inner { public static int Shared = 3; } }")]
    public void NestedStaticFieldWritesLowerExactly(string members, string types)
    {
        ArgumentNullException.ThrowIfNull(members);
        ArgumentNullException.ThrowIfNull(types);

        using var subject = TypedProgramSubject.Create(members, types, admitsUnknownCalls: true);
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
    }

    [TestCase("int Target(int[] items) { int n = items[0]; return Outer.Inner.Flag; }",
        EffectfulOuter + "public static class Inner { public static volatile int Flag = System.Console.Read(); } }")]
    [TestCase("int Target(int[] items) { int n = items[0]; return Outer.Inner.Local; }",
        EffectfulOuter + "public static class Inner { [System.ThreadStatic] public static int Local = System.Console.Read(); } }")]
    [TestCase("int Target(int[] items) { int n = items[0]; Outer.Inner.Shared = n; return n; }",
        EffectfulOuter + "public static class Inner { public static int Shared = System.Console.Read(); } }")]
    [TestCase("int Target(int[] items) { int n = items[0]; Outer.Inner.Shared += n; return n; }",
        EffectfulOuter + "public static class Inner { public static int Shared = System.Console.Read(); } }")]
    public void NestedAccessesWithEffectfulOwnInitializersStayRefused(string members, string types)
    {
        ArgumentNullException.ThrowIfNull(members);
        ArgumentNullException.ThrowIfNull(types);

        using var subject = TypedProgramSubject.Create(members, types, admitsUnknownCalls: true);

        Assert.That(subject.LowerSourceCalls(false, opaqueCalls: true).IsExact, Is.False);
    }
}
