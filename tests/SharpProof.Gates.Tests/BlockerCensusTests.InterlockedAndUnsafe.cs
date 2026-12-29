using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using NUnit.Framework;
using SharpProof.Gates.Corpus;

namespace SharpProof.Gates.Test;

public sealed partial class BlockerCensusTests
{
    [TestCase("public sealed class Box { public int Count; public volatile int Flag; } public static int M(Box b) => System.Threading.Interlocked.Increment(ref b.Count);")]
    [TestCase("public sealed class Box { public volatile int Flag; } public static int M(Box b) => System.Threading.Interlocked.CompareExchange(ref b.Flag, 1, 0);")]
    [TestCase("public static int M(int[] a, int i) => System.Threading.Interlocked.Decrement(ref a[i]);")]
    [TestCase("public static long M(long[] a, int i) => System.Threading.Interlocked.Add(ref a[i], 2L);")]
    [TestCase("public static long M(long[] a, int i) => System.Threading.Interlocked.Read(ref a[i]);")]
    [TestCase("public static T M<T>(T[] a, int i, T next) where T : class => System.Threading.Interlocked.CompareExchange(ref a[i], next, null);")]
    [TestCase("public sealed class Box { public System.Action Handler; } public static System.Action M(Box b, System.Action next) => System.Threading.Interlocked.Exchange(ref b.Handler, next);")]
    [TestCase("public struct Slot { public int State; } public static int M(Slot[] slots, int i) => System.Threading.Interlocked.Exchange(ref slots[i].State, 1);")]
    [TestCase("public class Base { protected int Count; } public sealed class Derived : Base { public int M() => System.Threading.Interlocked.Increment(ref Count); }")]
    [TestCase("public enum Phase { Init, Done } public sealed class Box { public Phase Current; } public static int M(Box b) => System.Threading.Interlocked.Exchange(ref System.Runtime.CompilerServices.Unsafe.As<Phase, int>(ref b.Current), 1);")]
    [TestCase("public static int M(float f) => System.Runtime.CompilerServices.Unsafe.As<float, int>(ref f);")]
    [TestCase("public static int M(in int x) => System.Runtime.CompilerServices.Unsafe.AsRef(in x);")]
    [TestCase("public static int M(int[] a, int i) => System.Runtime.CompilerServices.Unsafe.Add(ref a[0], i);")]
    [TestCase("public static void M(int[] a, int i, int v) { System.Runtime.CompilerServices.Unsafe.Add(ref a[0], i) = v; }")]
    [TestCase("public static int M<T>() => System.Runtime.CompilerServices.Unsafe.SizeOf<T>();")]
    [TestCase("public static bool M<T>(ref T x) => System.Runtime.CompilerServices.Unsafe.IsNullRef(ref x);")]
    [TestCase("public ref struct Holder { private ref int value; public bool M() => System.Runtime.CompilerServices.Unsafe.IsNullRef(ref value); }")]
    [TestCase("public static bool M(ref int a, ref int b) => System.Runtime.CompilerServices.Unsafe.AreSame(ref a, ref b);")]
    [TestCase("public static nint M(ref byte a, ref byte b) => System.Runtime.CompilerServices.Unsafe.ByteOffset(ref a, ref b);")]
    [TestCase("public static int M() { System.Runtime.CompilerServices.Unsafe.SkipInit(out int x); return x; }")]
    [TestCase("public static int M(System.ReadOnlySpan<byte> s) => System.Runtime.CompilerServices.Unsafe.ReadUnaligned<int>(ref System.Runtime.InteropServices.MemoryMarshal.GetReference(s));")]
    [TestCase("public static void M(System.Span<byte> s, int offset, int v) { System.Runtime.CompilerServices.Unsafe.WriteUnaligned(ref System.Runtime.CompilerServices.Unsafe.Add(ref System.Runtime.InteropServices.MemoryMarshal.GetReference(s), offset), v); }")]
    [TestCase("public static void M(byte[] d, byte[] s, uint n) { System.Runtime.CompilerServices.Unsafe.CopyBlockUnaligned(ref d[0], ref s[0], n); }")]
    [TestCase("public static void M(byte[] d, byte v, uint n) { System.Runtime.CompilerServices.Unsafe.InitBlockUnaligned(ref d[0], v, n); }")]
    [TestCase("public static ref int M(ref int x, int offset) => ref System.Runtime.CompilerServices.Unsafe.Add(ref x, offset);")]
    [TestCase("public static ref TTo M<TFrom, TTo>(ref TFrom x) => ref System.Runtime.CompilerServices.Unsafe.As<TFrom, TTo>(ref x);")]
    [TestCase("public static ref int M(in int x) => ref System.Runtime.CompilerServices.Unsafe.AsRef(in x);")]
    public void InterlockedAndUnsafeCallsLowerExactlyInCensus(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var (compilation, declaration) = Compile("public static class C { " + member + " }");
        var token = TestContext.CurrentContext.CancellationToken;
        Assert.That(compilation.GetDiagnostics(token).Where(static d => d.Severity == DiagnosticSeverity.Error), Is.Empty);

        var labels = BlockerCensus.Blockers(compilation, declaration, token);

        Assert.That(labels, Is.EqualTo(ExactRow), string.Join(" ; ", labels));
    }

    [Test]
    public void InterlockedInConstructorLowersExactlyInCensus()
    {
        const string source = """
            public sealed class Counter
            {
                private int count;
                public Counter() { System.Threading.Interlocked.Increment(ref count); }
            }
            """;
        var token = TestContext.CurrentContext.CancellationToken;
        var tree = CSharpSyntaxTree.ParseText(source, cancellationToken: token);
        var compilation = CSharpCompilation.Create(
            "census",
            [tree],
            TrustedPlatformAssemblyPaths.References,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable)
        );
        var constructor = tree.GetRoot(token).DescendantNodes().OfType<ConstructorDeclarationSyntax>().Single();
        var labels = BlockerCensus.Blockers(compilation, constructor, token);

        Assert.That(labels, Is.EqualTo(ExactRow), string.Join(" ; ", labels));
    }
}
