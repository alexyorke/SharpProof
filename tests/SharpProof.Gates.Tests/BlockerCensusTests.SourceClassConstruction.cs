using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using NUnit.Framework;
using SharpProof.Gates.Corpus;

namespace SharpProof.Gates.Test;

public sealed partial class BlockerCensusTests
{
    [TestCase(
        """
        using System.Collections.Generic;
        public class GenericHeap<T>
        {
            private readonly Comparer<T> _comparer = Comparer<T>.Default;
            public GenericHeap() : this(0) { }
            public GenericHeap(int capacity) { }
        }
        """
    )]
    [TestCase(
        """
        public class BaseTree
        {
            public virtual object Root { get; set; }
            public BaseTree() { Root = null; }
        }
        public sealed class DerivedTree : BaseTree
        {
            public DerivedTree() : base() { }
        }
        """
    )]
    [TestCase(
        """
        using System.Collections.Generic;
        public class GenericRegistry<T>
        {
            private readonly Dictionary<string, T> _items = new();
            public GenericRegistry(T initial) { _items["default"] = initial; }
        }
        public sealed class StringRegistry : GenericRegistry<string>
        {
            public StringRegistry() : base("x") { }
        }
        """
    )]
    [TestCase(
        """
        public class BeforeInitZone
        {
            public static readonly int Seed = System.Environment.ProcessorCount;
            public string Id { get; }
            protected BeforeInitZone(string id) { Id = id; }
        }
        public sealed class FixedZone : BeforeInitZone
        {
            public FixedZone(string id) : base(id) { }
        }
        """
    )]
    public void ChainedClassConstructorsLowerAcrossGenericAndVirtualBases(string source)
    {
        ArgumentNullException.ThrowIfNull(source);
        var token = TestContext.CurrentContext.CancellationToken;
        var compilation = CSharpCompilation.Create(
            "chained",
            [CSharpSyntaxTree.ParseText(source, cancellationToken: token)],
            TrustedPlatformAssemblyPaths.Get().Select(static path => MetadataReference.CreateFromFile(path)),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        Assert.That(compilation.GetDiagnostics(token).Where(static d => d.Severity == DiagnosticSeverity.Error), Is.Empty);

        var constructors = BlockerCensus.NonMethodEntries(compilation, token)
            .Where(static entry => entry.Kind == "constructor")
            .ToArray();
        Assert.That(constructors, Is.Not.Empty);
        foreach (var constructor in constructors)
        {
            Assert.That(constructor.Labels, Is.EqualTo(ExactRow), string.Join(", ", constructor.Labels));
        }
    }

    [TestCase(
        "public sealed class Box { public int Value; public ref int RefValue => ref Value; public ref readonly int GetRef() => ref Value; } public static int M(Box b) => b.RefValue + b.GetRef();"
    )]
    [TestCase(
        "public sealed class Box { public Box(string[] names) { } } public static Box M(string a, string b) => new Box(new[] { a, b });"
    )]
    [TestCase(
        "public sealed class Box { public Box(ref int x) { x = System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(this); } } public static Box M(int x) => new Box(ref x);"
    )]
    [TestCase(
        "public sealed class Opt { public static readonly Opt Default = new(1); public int N { get; } Opt(int n) { N = n; } public Opt With(int n) => n == N ? this : new Opt(n); } public static Opt M(Opt o, int n) => o.With(n);"
    )]
    public void SourceClassCallsPropertiesAndConstructionsLowerExactly(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var (compilation, declaration) = Compile("public static class C { " + member + " }", LanguageVersion.CSharp13);
        var token = TestContext.CurrentContext.CancellationToken;
        Assert.That(compilation.GetDiagnostics(token).Where(static d => d.Severity == DiagnosticSeverity.Error), Is.Empty);
        var labels = BlockerCensus.Blockers(compilation, declaration, token);

        Assert.That(labels, Is.EqualTo(ExactRow), string.Join(" ; ", labels));
    }
}
