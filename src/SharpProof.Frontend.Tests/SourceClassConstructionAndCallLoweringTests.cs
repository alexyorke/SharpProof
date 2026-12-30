using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class SourceClassConstructionAndCallLoweringTests
{
    private const string SharedTypes = """
        public sealed class Box
        {
            public int Value;
            public int Tag { get; set; }
            public int InitTag { get; init; }
            public int Computed => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(this);
            public ref int RefValue => ref Value;
            public ref readonly int ReadOnlyRefValue => ref Value;
            public ref int GetRef() => ref Value;
            public ref readonly int GetReadOnlyRef() => ref Value;
            public Box() { }
            public Box(string[] names) { }
            public Box(ref int x) { x = System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(this); }
        }

        public class VirtualRefHost
        {
            private int _slot;
            public virtual ref int RefSlot => ref _slot;
            public virtual ref readonly int ReadOnlyRefSlot => ref _slot;
            public virtual ref int GetRefSlot() => ref _slot;
        }

        public class ExplicitInitRefCtor
        {
            static ExplicitInitRefCtor() { System.Console.WriteLine(); }
            public ExplicitInitRefCtor(ref int x) { x++; }
            public ExplicitInitRefCtor(out int x, bool init) { x = init ? 1 : 0; }
        }

        public class LeadingBeforeInitRefCtor
        {
            public static readonly int Seed = System.Environment.ProcessorCount;
            public LeadingBeforeInitRefCtor(ref int x) { x = Seed; }
        }

        public sealed class ImmutableOptions
        {
            public static readonly ImmutableOptions Default = new(1);
            public int Limit { get; }
            private ImmutableOptions(int limit) { Limit = limit; }
            public ImmutableOptions WithLimit(int limit) => limit == Limit ? this : new ImmutableOptions(limit);
        }

        public class BaseWithVirtual
        {
            public virtual int Root { get; set; }
            public BaseWithVirtual() { Root = 0; }
        }

        public class GenericBaseWithInit<T>
        {
            private readonly System.Collections.Generic.List<T> _items = new();
            public GenericBaseWithInit(T seed) { _items.Add(seed); }
        }

        public class ImplicitMidOverMetadata : System.EventArgs { }
        """;

    [TestCase("int Target(Box b) { var x = b.GetRef(); return x; }", true)]
    [TestCase("int Target(Box b) { var x = b.GetReadOnlyRef(); return x; }", true)]
    [TestCase("int Target(Box b) => b.GetReadOnlyRef() + 1;", true)]
    [TestCase("int Target(Box b) => b.RefValue + b.ReadOnlyRefValue;", true)]
    [TestCase("int Target(VirtualRefHost h) => h.RefSlot + h.ReadOnlyRefSlot + h.GetRefSlot();", true)]
    [TestCase("int Target(Box b) => b.GetReadOnlyRef();", false)]
    [TestCase("void Target(Box b) { b.RefValue = 1; }", false)]
    [TestCase("void Target(Box b) { b.GetRef() = 1; }", false)]
    [TestCase("void Target(Box b) { b.GetRef(); }", false)]
    [TestCase("ref int Target(Box b) => ref b.GetRef();", false)]
    [TestCase("ref readonly int Target(Box b) => ref b.GetReadOnlyRef();", false)]
    [TestCase("Box Target(string a, string b) => new Box(new[] { a, b });", true)]
    [TestCase("Box Target(int x) => new Box(ref x);", true)]
    [TestCase("ExplicitInitRefCtor Target(int x) => new ExplicitInitRefCtor(ref x);", true)]
    [TestCase("ExplicitInitRefCtor Target() => new ExplicitInitRefCtor(out var x, true);", true)]
    [TestCase("LeadingBeforeInitRefCtor Target(int x) => new LeadingBeforeInitRefCtor(ref x);", true)]
    [TestCase("LeadingBeforeInitRefCtor Target(int x) { System.Console.WriteLine(); return new LeadingBeforeInitRefCtor(ref x); }", false)]
    [TestCase("ImmutableOptions Target(ImmutableOptions o, int n) => o.WithLimit(n);", true)]
    public void SourceClassMethodsPropertiesAndConstructionsLowerSoundly(string member, bool expected)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member, SharedTypes, languageVersion: LanguageVersion.CSharp13);
        var context = new TotalLoweringContext(subject.Factory, subject.Context.Target)
        {
            AdmitsUnknownInitializerCalls = true,
            AdmitsReferenceParameters = true,
        };
        var result = RoslynProgramLowering.LowerCandidate(
            subject.Graph,
            context,
            static _ => true,
            null,
            TestContext.CurrentContext.CancellationToken,
            opaqueCalls: true
        );

        Assert.That(result.IsExact, Is.EqualTo(expected), result.Classification.Abstention.ToString());
    }

    [Test]
    public void NonLeadingConstructorReadsAReadOnlyListCacheBeforeItsObjectInitializer()
    {
        const string types = """
            public sealed class Extension
            {
                private static readonly System.Collections.ObjectModel.ReadOnlyCollection<Extension> Empty =
                    new(new System.Collections.Generic.List<Extension>());
                public System.Collections.Generic.IReadOnlyList<Extension> Options { get; }
                public int Id { get; set; }
                public Extension(int id)
                {
                    if (id < 0) throw new System.ArgumentOutOfRangeException();
                    Options = Empty;
                    Id = id;
                }
            }
            """;
        using var subject = TypedProgramSubject.Create(
            "int Target(int n) { var id = n + 1; return new Extension(id) { Id = 2 }.Id; }",
            types,
            admitsUnknownCalls: true
        );
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        Assert.That(lowered.SourceInitializationEffectsComplete, Is.True);
        Assert.That(lowered.SourceInitializationAllocates, Is.True);
        Assert.That(lowered.HasUncheckedStaticInitializer, Is.False);
    }

    [TestCase("public sealed class GenericThis<T> { private readonly System.Collections.Generic.List<T> _items = new(); public GenericThis() : this(default!) { } public GenericThis(T value) { _items.Add(value); } }")]
    [TestCase("public sealed class DerivedFromVirtual : BaseWithVirtual { public DerivedFromVirtual() : base() { } }")]
    [TestCase("public sealed class DerivedFromGenericInit : GenericBaseWithInit<string> { public DerivedFromGenericInit() : base(\"a\") { } }")]
    [TestCase("public sealed class DerivedOverImplicitMid : ImplicitMidOverMetadata { public DerivedOverImplicitMid() : base() { } }")]
    [TestCase("public class BeforeInitBase { public static readonly int Seed = System.Environment.ProcessorCount; public int Id { get; } protected BeforeInitBase(int id) { Id = id; } } public sealed class Child : BeforeInitBase { public Child(int id) : base(id) { } }")]
    public void ChainedClassConstructorsLowerExactly(string declaration)
    {
        ArgumentNullException.ThrowIfNull(declaration);
        var token = TestContext.CurrentContext.CancellationToken;
        var tree = CSharpSyntaxTree.ParseText(SharedTypes + "\n" + declaration, new CSharpParseOptions(LanguageVersion.CSharp13), cancellationToken: token);
        var compilation = CSharpCompilation.Create(
            "ChainedCtorTests",
            [tree],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable)
        );
        Assert.That(compilation.GetDiagnostics(token).Where(static d => d.Severity == DiagnosticSeverity.Error), Is.Empty);

        var model = compilation.GetSemanticModel(tree);
        var constructorSyntax = tree.GetRoot(token).DescendantNodes().OfType<ConstructorDeclarationSyntax>().Last();
        var constructor = (IMethodSymbol)model.GetDeclaredSymbol(constructorSyntax, token)!;
        var graph = SourceBodyGraphs.CreateGraph(constructorSyntax, constructor, model, token);
        Assert.That(graph, Is.Not.Null);

        var context = new TotalLoweringContext(new IrFactory(), constructor) { AdmitsUnknownInitializerCalls = true };
        context.ModelReceiver();
        var result = RoslynProgramLowering.LowerCandidate(graph!, context, static _ => true, null, token, opaqueCalls: true);

        Assert.That(result.IsExact, Is.True, result.Classification.Abstention.ToString());
    }

    [Test]
    public void ChainedConstructorWithUncheckedPreconditionStaysRefused()
    {
        var token = TestContext.CurrentContext.CancellationToken;
        const string source = """
            public class BaseWithVirtual
            {
                public virtual int Root { get; set; }
                public BaseWithVirtual(int seed) { Root = seed; }
            }
            public sealed class Derived : BaseWithVirtual
            {
                public Derived(int seed) : base(seed) { }
            }
            """;
        var tree = CSharpSyntaxTree.ParseText(source, cancellationToken: token);
        var compilation = CSharpCompilation.Create(
            "ChainedCtorPreconditionTests",
            [tree],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        var model = compilation.GetSemanticModel(tree);
        var constructorSyntax = tree.GetRoot(token).DescendantNodes().OfType<ConstructorDeclarationSyntax>().Last();
        var constructor = (IMethodSymbol)model.GetDeclaredSymbol(constructorSyntax, token)!;
        var graph = SourceBodyGraphs.CreateGraph(constructorSyntax, constructor, model, token)!;
        var context = new TotalLoweringContext(new IrFactory(), constructor) { AdmitsUnknownInitializerCalls = true };
        context.ModelReceiver();

        var result = RoslynProgramLowering.LowerCandidate(
            graph,
            context,
            static callee =>
            {
                if (callee.Target.ContainingType.Name == "BaseWithVirtual")
                {
                    callee.SourceCallPreconditions =
                    [
                        new(callee.Factory.Boolean(true), callee.Factory.Boolean(true), callee.Factory.CreateOperation("requires")),
                    ];
                }
                return true;
            },
            null,
            token,
            opaqueCalls: true
        );

        Assert.That(result.IsExact, Is.False);
    }

    [Test]
    public void LambdaUnexpandedSourceClassPropertyLowersExactly()
    {
        var token = TestContext.CurrentContext.CancellationToken;
        const string source = """
            using System;
            using System.Runtime.CompilerServices;
            public sealed class Holder
            {
                public int Computed => RuntimeHelpers.GetHashCode(this);
                public static Func<Holder, int> Read() => h => h.Computed;
            }
            """;
        var tree = CSharpSyntaxTree.ParseText(source, cancellationToken: token);
        var compilation = CSharpCompilation.Create(
            "LambdaPropertyTests",
            [tree],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        var model = compilation.GetSemanticModel(tree);
        var lambda = tree.GetRoot(token).DescendantNodes().OfType<SimpleLambdaExpressionSyntax>().Single();
        var method = (IMethodSymbol)model.GetSymbolInfo(lambda, token).Symbol!;
        var context = new TotalLoweringContext(new IrFactory(), method) { AdmitsAnonymousFunction = true };
        var graph = SourceBodyGraphs.CreateGraph(lambda, method, model, token, standaloneContext: context)!;
        var result = RoslynProgramLowering.LowerCandidate(graph, context, static _ => true, null, token, opaqueCalls: true);

        Assert.That(result.IsExact, Is.True, result.Classification.Abstention.ToString());
    }
}
