using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using NUnit.Framework;
using SharpProof.Gates.Corpus;

namespace SharpProof.Gates.Test;

public sealed partial class BlockerCensusTests
{
    [TestCase("public readonly struct Point { public double X { get; } public double Y { get; } public Point(double x, double y) { X = x; Y = y; } }")]
    [TestCase("public struct Box<T> { private readonly T _value; public Box(T value) { _value = value; } }")]
    [TestCase("public ref struct SpanSlice { private System.ReadOnlySpan<byte> _data; public int Offset; public SpanSlice(System.ReadOnlySpan<byte> data) { _data = data; Offset = 0; } }")]
    [TestCase("[System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)] public struct Header { public int Id; public System.Guid Tag; public Header(int id, System.Guid tag) { Id = id; Tag = tag; } }")]
    [TestCase("public readonly record struct Money(decimal Amount, string Currency) { public Money(decimal amount) : this(amount, \"USD\") { } }")]
    [TestCase("public struct Pair { public double First; public double Second; public Pair(double x) : this(x, x) { } private Pair(double a, double b) { First = a; Second = b; } }")]
    [TestCase("public struct AutoInit { public double Seed = 1.0; public int Count; public AutoInit(int c) { Count = c; } }")]
    public void UnmodeledStructConstructorsLowerExactly(string source)
    {
        ArgumentNullException.ThrowIfNull(source);
        var token = TestContext.CurrentContext.CancellationToken;
        var compilation = CSharpCompilation.Create(
            "unmodeled-struct-ctors",
            [CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.CSharp13), cancellationToken: token)],
            TrustedPlatformAssemblyPaths.Get().Select(static path => MetadataReference.CreateFromFile(path)),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable)
        );
        var constructors = BlockerCensus.NonMethodEntries(compilation, token).Where(static entry => entry.Kind == "constructor").ToArray();
        Assert.That(constructors, Is.Not.Empty);
        foreach (var constructor in constructors)
        {
            Assert.That(constructor.Labels, Is.EqualTo(ExactRow), string.Join(", ", constructor.Labels));
        }
    }

    [TestCase("public class Base { public Base() { Init(); } protected virtual void Init() { } } public sealed class Derived : Base { public Derived() { } }")]
    [TestCase("public class Base<T> { int seed = 1; public Base() { } } public sealed class Derived : Base<int> { public Derived() { } }")]
    [TestCase("public class Base { static Base() { System.Console.WriteLine(); } public Base() { } } public sealed class Derived : Base { public Derived() { } }")]
    [TestCase("public class Base { private static int s = System.Environment.ProcessorCount; public Base() { } } public sealed class Derived : Base { public Derived() { } }")]
    [TestCase("public class Base { static Base() { System.Console.WriteLine(); } } public sealed class Derived : Base { public Derived() { } }")]
    [TestCase("public class Base { public Base(int x = 0) { Init(); } protected virtual void Init() { } } public sealed class Derived : Base { public Derived() { } }")]
    public void ImplicitBaseConstructorCallsLowerExactly(string source)
    {
        AssertDerivedConstructorExact(source);
    }

    // Deep-chain census probes: no arbitrary depth bound applies to either
    // walk. Siblings at depth 17/32 lower exactly; the must-stay-refused
    // neighbour is a finalizer in the chain. (A long this(...) chain to a
    // dispatching constructor also lowers exactly at census level via the
    // graph path; its predicate-level refusal is covered by the Frontend
    // D6/F6 cases.)
    [Test]
    public void DeepBaseChainConstructorsLowerExactly()
    {
        AssertDerivedConstructorExact(DeepHierarchy(17));
        AssertDerivedConstructorExact(DeepHierarchy(32));
        AssertDerivedConstructorNotExact(DeepHierarchy(20, finalizerAt: 10));
    }

    [Test]
    public void LongThisChainConstructorsLowerExactly()
    {
        AssertAllConstructorsExact(LongThisChain(20, dispatchAtEnd: false));
    }

    private void AssertDerivedConstructorExact(string source)
    {
        var derived = CensusConstructors(source).Last();
        Assert.That(derived.Labels, Is.EqualTo(ExactRow), string.Join(", ", derived.Labels));
    }

    private void AssertDerivedConstructorNotExact(string source)
    {
        var derived = CensusConstructors(source).Last();
        Assert.That(derived.Labels, Is.Not.EqualTo(ExactRow));
    }

    private void AssertAllConstructorsExact(string source)
    {
        foreach (var constructor in CensusConstructors(source))
        {
            Assert.That(constructor.Labels, Is.EqualTo(ExactRow), string.Join(", ", constructor.Labels));
        }
    }

    private static (string Kind, System.Collections.Immutable.ImmutableArray<string> Labels)[] CensusConstructors(string source)
    {
        var token = TestContext.CurrentContext.CancellationToken;
        var compilation = CSharpCompilation.Create(
            "deep-chain-ctors",
            [CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.CSharp13), cancellationToken: token)],
            TrustedPlatformAssemblyPaths.Get().Select(static path => MetadataReference.CreateFromFile(path)),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable)
        );
        var constructors = BlockerCensus.NonMethodEntries(compilation, token)
            .Where(static entry => entry.Kind == "constructor").ToArray();
        Assert.That(constructors, Is.Not.Empty);
        return constructors;
    }

    private static string DeepHierarchy(int depth, int finalizerAt = -1)
    {
        var source = "public class L0 { public L0() { } }";
        for (var i = 1; i <= depth; i++)
        {
            source += $" public class L{i} : L{i - 1} {{ public L{i}() {{ }} " + (i == finalizerAt ? $"~L{i}() {{ }} " : "") + "}";
        }
        return source;
    }

    private static string LongThisChain(int hops, bool dispatchAtEnd)
    {
        var members = "public C() : this(0) { }";
        for (var arity = 1; arity < hops; arity++)
        {
            var parameters = string.Join(", ", Enumerable.Range(0, arity).Select(static i => $"int x{i}"));
            var arguments = string.Join(", ", Enumerable.Range(0, arity + 1).Select(static _ => "0"));
            members += $" public C({parameters}) : this({arguments}) {{ }}";
        }
        var lastParameters = string.Join(", ", Enumerable.Range(0, hops).Select(static i => $"int x{i}"));
        var lastBody = dispatchAtEnd ? "M();" : "";
        var virtualMember = dispatchAtEnd ? " public virtual void M() { }" : "";
        return $"public class C {{ {members} public C({lastParameters}) {{ {lastBody} }}{virtualMember} }}";
    }

    private void ImplicitBaseConstructorCallsLowerExactlyBody(string source)
    {
        ArgumentNullException.ThrowIfNull(source);
        var token = TestContext.CurrentContext.CancellationToken;
        var compilation = CSharpCompilation.Create(
            "implicit-base-ctors",
            [CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.CSharp13), cancellationToken: token)],
            TrustedPlatformAssemblyPaths.Get().Select(static path => MetadataReference.CreateFromFile(path)),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable)
        );
        var constructors = BlockerCensus.NonMethodEntries(compilation, token).Where(static entry => entry.Kind == "constructor").ToArray();
        Assert.That(constructors, Is.Not.Empty);
        var derived = constructors.Last();
        Assert.That(derived.Labels, Is.EqualTo(ExactRow), string.Join(", ", derived.Labels));
    }
}
