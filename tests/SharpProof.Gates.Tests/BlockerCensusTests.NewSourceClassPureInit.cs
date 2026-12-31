using NUnit.Framework;
using SharpProof.Gates.Corpus;

namespace SharpProof.Gates.Test;

// Pivot generalization for the new-source-class family: a pure (literal)
// instance initializer evaluates no code and reads no static state, so it
// must not stop a constructor from counting as plain for unchecked
// beforefieldinit allocation admission. Non-pure initializers (sibling
// reads, calls, static reads) keep the allocation refused.
public sealed partial class BlockerCensusTests
{
    [TestCase("public class C { static readonly int Seed = System.Console.Read(); public int F = 5; public C() { } } public static class X { public static object M(bool f) => f ? new C() : null; }")]
    [TestCase("public class C { static readonly int Seed = System.Console.Read(); public string Name = \"x\"; public C() { } } public static class X { public static object M(bool f) => f ? new C() : null; }")]
    [TestCase("public class C { static readonly int Seed = System.Console.Read(); public int F = -3; public C() { } } public static class X { public static object M(bool f) => f ? new C() : null; }")]
    [TestCase("public class C { static readonly int Seed = System.Console.Read(); public int F = 5; public C() { } } public static class X { public static object M() { System.Console.WriteLine(); return new C(); } }")]
    [TestCase("public class C { static readonly int Seed = System.Console.Read(); public int F = 5; public int V; public C(int v) { V = v; } } public static class X { public static object M(bool f) => f ? new C(7) : null; }")]
    [TestCase("public class C { static readonly int Seed = System.Console.Read(); public bool B = true; public C() { } } public static class X { public static object M(bool f) => f ? new C() : null; }")]
    [TestCase("public class C { static readonly int Seed = System.Console.Read(); public int F = 5; public int G = -3; public C() { } } public static class X { public static object M(bool f) => f ? new C() : null; }")]
    [TestCase("public class C { static readonly int Seed = System.Console.Read(); public int F = 5; } public static class X { public static object M(bool f) => f ? new C() : null; }")]
    [TestCase("public class C<T> { static readonly int Seed = System.Console.Read(); public int F = 5; public C() { } } public static class X { public static object M(bool f) => f ? new C<int>() : null; }")]
    [TestCase("public class C { static readonly int Seed = System.Console.Read(); public int F = 5; public C() { } } public static class X { public static object M(bool f) => f ? new C() { F = 6 } : null; }")]
    [TestCase("public class C { static readonly int Seed = System.Console.Read(); public int F = 5; public C() { } } public static class X { public static object M(bool f) { C c = new(); return f ? c : null; } }")]
    public void PureInstanceInitializersDoNotBlockPlainAllocations(string source)
    {
        var (compilation, declaration) = Compile(source);
        var labels = BlockerCensus.Blockers(compilation, declaration, TestContext.CurrentContext.CancellationToken);

        Assert.That(labels, Is.EqualTo(ExactRow), string.Join(" ; ", labels));
    }

    [Test]
    public void SiblingReadingInstanceInitializerStillBlocksPlainAllocation()
    {
        var (compilation, declaration) = Compile(
            "public class C { static readonly int Seed = System.Console.Read(); public int F = 5; public int G = F; public C() { } } public static class X { public static object M(bool f) => f ? new C() : null; }"
        );
        var labels = BlockerCensus.Blockers(compilation, declaration, TestContext.CurrentContext.CancellationToken);

        Assert.That(
            labels,
            Is.EqualTo(new[] { "UnsupportedOperationKind: new source class [type initializer: static member initializers]" }),
            string.Join(" ; ", labels)
        );
    }
}
