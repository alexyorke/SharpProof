using NUnit.Framework;
using SharpProof.Gates.Corpus;

namespace SharpProof.Gates.Test;

public sealed partial class BlockerCensusTests
{
    private const string WriteOuter =
        "public static class Outer { static Outer() { System.Console.WriteLine(); } ";

    [TestCase(WriteOuter + "public static class Inner { public static int Shared = 3; } } "
        + "public static void M(int[] items) { int n = items[0]; Outer.Inner.Shared = n; }")]
    [TestCase(WriteOuter + "public static class Inner { public static int Shared = 3; } } "
        + "public static void M(int[] items) { int n = items[0]; Outer.Inner.Shared += n; }")]
    [TestCase(WriteOuter + "public static class Inner { public static int Shared = 3; } } "
        + "public static void M(int[] items) { int n = items[0]; Outer.Inner.Shared++; }")]
    [TestCase("public static class Outer<T> { static Outer() { System.Console.WriteLine(); } public static class Inner { public static int Shared = 3; } } "
        + "public static void M(int[] items) { int n = items[0]; Outer<int>.Inner.Shared = n; }")]
    [TestCase(WriteOuter + "public static class Middle { public static class Deep { public static int Shared = 3; } } } "
        + "public static void M(int[] items) { int n = items[0]; Outer.Middle.Deep.Shared += n; }")]
    [TestCase("public struct Outer { static Outer() { System.Console.WriteLine(); } public static class Inner { public static int Shared = 3; } } "
        + "public static void M(int[] items) { int n = items[0]; Outer.Inner.Shared = n; }")]
    public void NestedStaticFieldWritesLowerExactly(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var (compilation, declaration) = Compile("public static class C { " + member + " }");
        var labels = BlockerCensus.Blockers(compilation, declaration, TestContext.CurrentContext.CancellationToken);

        Assert.That(labels, Is.EqualTo(new[] { "(lowers exactly)" }), string.Join(" ; ", labels));
    }
}
