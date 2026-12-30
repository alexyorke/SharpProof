using NUnit.Framework;
using SharpProof.Gates.Corpus;

namespace SharpProof.Gates.Test;

public sealed partial class BlockerCensusTests
{
    private const string EffectfulOuter =
        "public static class Outer { static Outer() { System.Console.WriteLine(); } ";

    [TestCase(EffectfulOuter + "public static class Inner { public static volatile int Flag = 3; } } "
        + "public static int M(int[] items) { int n = items[0]; return Outer.Inner.Flag; }")]
    [TestCase("public static class Outer<T> { static Outer() { System.Console.WriteLine(); } public static class Inner { public static volatile int Flag = 3; } } "
        + "public static int M(int[] items) { int n = items[0]; return Outer<int>.Inner.Flag; }")]
    [TestCase(EffectfulOuter + "public static class Inner<T> { public static volatile int Flag = 3; } } "
        + "public static int M(int[] items) { int n = items[0]; return Outer.Inner<int>.Flag; }")]
    [TestCase(EffectfulOuter + "public static class Middle { public static class Deep { public static volatile int Flag = 3; } } } "
        + "public static int M(int[] items) { int n = items[0]; return Outer.Middle.Deep.Flag; }")]
    [TestCase("public struct Outer { static Outer() { System.Console.WriteLine(); } public static class Inner { public static volatile int Flag = 3; } } "
        + "public static int M(int[] items) { int n = items[0]; return Outer.Inner.Flag; }")]
    [TestCase(EffectfulOuter + "public static class Inner { [System.ThreadStatic] public static int Local = 3; } } "
        + "public static int M(int[] items) { int n = items[0]; return Outer.Inner.Local; }")]
    [TestCase("public static class Outer<T> { static Outer() { System.Console.WriteLine(); } public static class Inner { [System.ThreadStatic] public static int Local = 3; } } "
        + "public static int M(int[] items) { int n = items[0]; return Outer<int>.Inner.Local; }")]
    [TestCase(EffectfulOuter + "public static class Inner<T> { [System.ThreadStatic] public static int Local = 3; } } "
        + "public static int M(int[] items) { int n = items[0]; return Outer.Inner<int>.Local; }")]
    [TestCase(EffectfulOuter + "public static class Middle { public static class Deep { [System.ThreadStatic] public static int Local = 3; } } } "
        + "public static int M(int[] items) { int n = items[0]; return Outer.Middle.Deep.Local; }")]
    [TestCase("public struct Outer { static Outer() { System.Console.WriteLine(); } public static class Inner { [System.ThreadStatic] public static int Local = 3; } } "
        + "public static int M(int[] items) { int n = items[0]; return Outer.Inner.Local; }")]
    [TestCase(EffectfulOuter + "public static class Inner { public static volatile int Flag = 3; } } "
        + "public static void M(int[] items) { int n = items[0]; Outer.Inner.Flag = n; }")]
    public void NestedVolatileAndThreadStaticFieldAccessesLowerExactly(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var (compilation, declaration) = Compile("public static class C { " + member + " }");
        var labels = BlockerCensus.Blockers(compilation, declaration, TestContext.CurrentContext.CancellationToken);

        Assert.That(labels, Is.EqualTo(new[] { "(lowers exactly)" }), string.Join(" ; ", labels));
    }
}
