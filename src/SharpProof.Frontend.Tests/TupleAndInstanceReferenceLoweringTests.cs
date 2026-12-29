using System.Collections.Immutable;
using System.IO;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class TupleAndInstanceReferenceLoweringTests
{
    [TestCase("System.ValueTuple", true, true)]
    [TestCase("System.ValueTuple", false, false)]
    [TestCase("Other.ValueTuple", true, false)]
    public async Task FrameworkValueTupleAssemblyAdmissionRequiresOfficialIdentity(
        string assemblyName,
        bool useNetStandardKey,
        bool expectedExact
    )
    {
        ArgumentNullException.ThrowIfNull(assemblyName);

        var token = TestContext.CurrentContext.CancellationToken;
        var platform = CSharpCompilation.Create(
            "Platform",
            [CSharpSyntaxTree.ParseText("public class P { }", cancellationToken: token)],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        var netstandard = platform.References.Single(static reference =>
            reference.Display?.EndsWith("netstandard.dll", System.StringComparison.OrdinalIgnoreCase) == true
        );
        var identity = ((IAssemblySymbol)platform.GetAssemblyOrModuleSymbol(netstandard)!).Identity;
        var tupleOptions = new CSharpCompilationOptions(
            OutputKind.DynamicallyLinkedLibrary,
            publicSign: useNetStandardKey,
            cryptoPublicKey: useNetStandardKey ? identity.PublicKey : default
        );
        var tupleLibrary = CSharpCompilation.Create(
            assemblyName,
            [
                CSharpSyntaxTree.ParseText(
                    """
                    namespace System
                    {
                        public struct ValueTuple<T1, T2>
                        {
                            public T1 Item1;
                            public T2 Item2;
                            public ValueTuple(T1 item1, T2 item2) { Item1 = item1; Item2 = item2; }
                        }
                    }
                    """,
                    new CSharpParseOptions(LanguageVersion.CSharp13),
                    "ValueTuple.cs",
                    cancellationToken: token
                ),
            ],
            TestMetadataReferences.Platform,
            tupleOptions
        );
        using var image = new MemoryStream();
        Assert.That(tupleLibrary.Emit(image, cancellationToken: token).Success, Is.True);

        var tupleRef = MetadataReference.CreateFromImage(image.ToArray());
        var core = TestMetadataReferences.Platform.Where(static reference =>
            reference.Display?.EndsWith("System.ValueTuple.dll", System.StringComparison.OrdinalIgnoreCase) != true
        );
        var consumerTree = CSharpSyntaxTree.ParseText(
            """
            extern alias vt;
            public static class Subject
            {
                public static vt::System.ValueTuple<int, int> Target(int x)
                {
                    var pair = new vt::System.ValueTuple<int, int>(x, x + 1);
                    return pair;
                }
            }
            """,
            new CSharpParseOptions(LanguageVersion.CSharp13),
            "Consumer.cs",
            cancellationToken: token
        );
        var aliasedRef = tupleRef.WithAliases(["vt"]);
        var consumer = CSharpCompilation.Create(
            "Consumer",
            [consumerTree],
            core.Append(aliasedRef),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        CompilationAssert.NoErrors(consumer);

        var tupleSymbol = ((IAssemblySymbol)consumer.GetAssemblyOrModuleSymbol(aliasedRef)!)
            .GlobalNamespace.GetNamespaceMembers()
            .Single(static ns => ns.Name == "System")
            .GetTypeMembers("ValueTuple", 2)
            .Single();
        var constructed = tupleSymbol.Construct(
            consumer.GetSpecialType(SpecialType.System_Int32),
            consumer.GetSpecialType(SpecialType.System_Int32)
        );

        Assert.That(CSharpOperationSemantics.IsFrameworkTupleConstruction(constructed), Is.EqualTo(expectedExact));
        await Task.CompletedTask;
    }

    [TestCase("(int, int)? Target(int a, int b) => (a, b);")]
    [TestCase("(int A, int B)? Target(int a, int b) => (a, b);")]
    [TestCase("(int, int)? Target(bool f, int a, int b) => f ? (a, b) : null;")]
    [TestCase("System.ValueTuple<int, int> Target(int a, int b) => (a, b);")]
    [TestCase("bool Target((int, int, int, int, int, int, int, int) t) => t is (1, 2, 3, 4, 5, 6, 7, 8);")]
    [TestCase("bool Target(int a) => (a, 2, 3, 4, 5, 6, 7, 8) is (1, 2, 3, 4, 5, 6, 7, 8);")]
    public void ExtendedTupleShapesLowerExactly(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member);
        var lowered = RoslynProgramLowering.LowerCandidate(
            subject.Graph,
            subject.Context,
            static _ => true,
            null,
            TestContext.CurrentContext.CancellationToken,
            opaqueCalls: true
        );

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
    }

    [TestCase("public struct S<T> { public T X; public string Run() => ToString(); }", "S`1")]
    [TestCase("public struct S<T> { public T X; public string Run() => base.ToString(); }", "S`1")]
    [TestCase("public struct S { public double X; public int Run() => base.GetHashCode(); }", "S")]
    [TestCase("public struct S { public double X; public bool Run(object? o) => base.Equals(o); }", "S")]
    [TestCase("public struct S { public double X; public System.Type Run() => GetType(); }", "S")]
    [TestCase("public readonly struct S<T> { public readonly T X; public string Run() => ToString(); }", "S`1")]
    [TestCase("public struct S<T> { public T X; public async System.Threading.Tasks.Task<string> Run() { await System.Threading.Tasks.Task.Yield(); return ToString(); } }", "S`1")]
    [TestCase("public ref struct S { public int X; public S Run() => this; }", "S")]
    public async Task StructInstanceReferencesLowerExactly(string typeSource, string metadataName)
    {
        ArgumentNullException.ThrowIfNull(typeSource);
        ArgumentNullException.ThrowIfNull(metadataName);

        var token = TestContext.CurrentContext.CancellationToken;
        using var subject = TypedProgramSubject.Create("int Target() => 0;", typeSource);
        var method = subject.Compilation.GetTypeByMetadataName(metadataName)!.GetMembers("Run").OfType<IMethodSymbol>().Single();
        var context = new TotalLoweringContext(subject.Factory, method) { AdmitsAsync = true };
        context.ModelReceiver();
        var syntax = await method.DeclaringSyntaxReferences.Single().GetSyntaxAsync(token);
        var model = subject.Compilation.GetSemanticModel(syntax.SyntaxTree);
        var graph = SourceBodyGraphs.CreateGraph(syntax, method, model, token)!;

        var lowered = RoslynProgramLowering.LowerCandidate(graph, context, static _ => true, null, token, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
    }

    [Test]
    public void ModeledStructConstructorSnapshotsThisForValueSemantics()
    {
        using var subject = TypedProgramSubject.Create(
            "int Target(int initial) { var p = new Pair(initial); return p.SnapshotX * 100 + p.X; }",
            """
            public struct Pair
            {
                public int X;
                public int SnapshotX;
                public Pair(int initial)
                {
                    X = initial;
                    var copy = this;
                    X = initial + 10;
                    SnapshotX = copy.X;
                }
            }
            """
        );
        var lowered = subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var expected = subject.Invoke([7]);
        var replay = subject.Execute(lowered, [7]);

        Assert.That(replay.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
        Assert.That(replay.ReturnValue!.IntegerNumericValue, Is.EqualTo(new System.Numerics.BigInteger((int)expected!)));
    }

    [TestCase("public sealed class C { int x = 1; public C() { Keep(this); x = 2; } static void Keep(C c) { } }")]
    [TestCase("public sealed class C { System.Action a; public C() { a = H; } void H() { } }")]
    [TestCase("public sealed class C { public C(System.Collections.Generic.List<C> list) { list.Add(this); } }")]
    [TestCase("public sealed class C { public C? Parent; public C(C other) { other.Parent = this; } }")]
    [TestCase("public sealed class C { public event System.Action? E; public C() { E += H; } void H() { } }")]
    [TestCase("public sealed class C { public bool Same; public C(C? o) { Same = this == o; } }")]
    [TestCase("public sealed class C { public object Self; public C() { Self = this; } }")]
    [TestCase("public sealed class C { public C() { _ = new B(this); } sealed class B { public B(C c) { } } }")]
    public async Task ClassConstructorsUsingThisAsAValueLowerExactly(string source)
    {
        ArgumentNullException.ThrowIfNull(source);

        var token = TestContext.CurrentContext.CancellationToken;
        var tree = CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.CSharp13), "C.cs", cancellationToken: token);
        var compilation = CSharpCompilation.Create(
            "CtorThis",
            [tree],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable)
        );
        CompilationAssert.NoErrors(compilation);
        var model = compilation.GetSemanticModel(tree);
        var syntax = (await tree.GetRootAsync(token))
            .DescendantNodes()
            .OfType<ConstructorDeclarationSyntax>()
            .First(static ctor => ctor.Identifier.ValueText == "C");
        var symbol = model.GetDeclaredSymbol(syntax, token)!;
        var graph = SourceBodyGraphs.CreateGraph(syntax, symbol, model, token)!;
        var context = new TotalLoweringContext(new IrFactory(), symbol)
        {
            AdmitsUnknownInitializerCalls = true,
            AdmitsReferenceParameters = true,
            AdmitsOutParameters = true,
        };
        context.ModelReceiver();

        var lowered = RoslynProgramLowering.LowerCandidate(graph, context, static _ => true, null, token, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
    }
}
