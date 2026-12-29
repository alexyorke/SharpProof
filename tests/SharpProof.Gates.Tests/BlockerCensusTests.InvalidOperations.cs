using Microsoft.CodeAnalysis;
using NUnit.Framework;
using SharpProof.Gates.Corpus;

namespace SharpProof.Gates.Test;

public sealed partial class BlockerCensusTests
{
    [TestCase("public unsafe struct P { public fixed byte Data[16]; } public static class C { public static unsafe byte M(P p, int i) => p.Data[i]; }")]
    [TestCase("public unsafe struct P { public fixed int Data[4]; } public static class C { public static unsafe int M(P p) => p.Data[2]; }")]
    [TestCase("public unsafe struct P { public fixed long Data[2]; } public static class C { public static unsafe long M(P p, int i) => p.Data[i]; }")]
    [TestCase("public unsafe struct P { public fixed double Data[4]; } public static class C { public static unsafe double M(P p, int i) => p.Data[i]; }")]
    [TestCase("public unsafe struct P { public fixed float Data[4]; } public static class C { public static unsafe float M(P p, int i) => p.Data[i]; }")]
    [TestCase("public static class C { public static unsafe int M(nint addr) => *(int*)addr; }")]
    [TestCase("public static class C { public static unsafe long M(nint addr) => *(long*)addr; }")]
    [TestCase("public static class C { public static unsafe byte M(nint addr) => *(byte*)addr; }")]
    [TestCase("public static class C { public static unsafe double M(nint addr) => *(double*)addr; }")]
    [TestCase("public static class C { public static unsafe float M(nint addr) => *(float*)addr; }")]
    [TestCase("public struct S { public int X; } public static class C { public static unsafe S M(nint addr) => *(S*)addr; }")]
    [TestCase("public static class C { public static unsafe T M<T>(nint addr) where T : unmanaged => *(T*)addr; }")]
    [TestCase("public static class C { public static unsafe T M<T>(nint addr, int i) where T : unmanaged => ((T*)addr)[i]; }")]
    public void PointerReadsAndFixedBuffersLowerExactlyInCensus(string source)
    {
        ArgumentNullException.ThrowIfNull(source);

        var (compilation, declaration) = Compile(source);
        compilation = compilation.WithOptions(compilation.Options.WithAllowUnsafe(true));
        var labels = BlockerCensus.Blockers(compilation, declaration, TestContext.CurrentContext.CancellationToken);

        Assert.That(labels, Is.EqualTo(ExactRow), string.Join(" ; ", labels));
    }

    [Test]
    public void RepeatedOpaqueCallsAndLargeCalleesLowerWithinWorkBudgetInCensus()
    {
        var statements = string.Concat(Enumerable.Range(0, 300).Select(i => $"writer.Write(\"k{i}\", {i});\n"));
        var source = $$"""
            public interface IWriter { void Write(string key, int value); }
            public static class C
            {
                public static void M(IWriter writer)
                {
                    {{statements}}
                }
            }
            """;

        var (compilation, declaration) = Compile(source);
        var labels = BlockerCensus.Blockers(compilation, declaration, TestContext.CurrentContext.CancellationToken);

        Assert.That(labels, Is.EqualTo(ExactRow), string.Join(" ; ", labels));
    }
}
