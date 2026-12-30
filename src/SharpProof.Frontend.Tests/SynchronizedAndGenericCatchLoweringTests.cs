using System.Collections.Immutable;
using System.Numerics;
using System.Runtime.Loader;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FlowAnalysis;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class SynchronizedAndGenericCatchLoweringTests
{
    [TestCase(
        "public static class C { [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.Synchronized)] public static int Target(int x) => x + 1; }"
    )]
    [TestCase(
        "public sealed class C { private int _n; [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.Synchronized)] public int Target() => _n; }"
    )]
    [TestCase(
        "public static class C { [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.Synchronized)] public static int Target(int x) { try { return 10 / x; } catch (System.DivideByZeroException) { return 0; } } }"
    )]
    [TestCase(
        "public static class C { [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.Synchronized)] public static int Target(int x) { try { return x + 1; } finally { x = 0; } } }"
    )]
    [TestCase(
        "public static class C { [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.Synchronized)] public static System.Collections.Generic.IEnumerable<int> Target() { yield return 1; } }"
    )]
    public void SynchronizedMethodsLowerExactlyWithLockInstruction(string source)
    {
        ArgumentNullException.ThrowIfNull(source);

        var result = LowerMethod(source, "Target");

        Assert.That(result.IsExact, Is.True, result.Classification.Abstention.ToString());
        Assert.That(result.ConstructionLimitExceeded, Is.False);

        var locks = result.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrLockInstruction>().ToImmutableArray();
        Assert.That(locks, Is.Not.Empty);
        Assert.That(
            locks.All(instruction => result.Program.Factory.GetOperationInfo(instruction.Operation).SourceSpan is { Line: > 0 }),
            Is.True
        );
    }

    [TestCase("[MethodImpl(MethodImplOptions.Synchronized)] public int Target() => 1;")]
    [TestCase("[MethodImpl(MethodImplOptions.Synchronized)] public static int Target() => 1;")]
    [TestCase("public int Value { [MethodImpl(MethodImplOptions.Synchronized)] get; } public int Target() => 1;")]
    [TestCase("partial void M(); [MethodImpl(MethodImplOptions.Synchronized)] partial void M() { } public int Target() => 1;")]
    public void SynchronizedMemberPreventsValueTypeLoading(string members)
    {
        var source = "using System.Runtime.CompilerServices; public partial struct S { " + members + " }";
        var (result, _, compilation) = LowerMethodWithContext(source, "Target");
        using var image = new MemoryStream();
        CompilationAssert.EmitSucceeded(compilation.Emit(image, cancellationToken: TestContext.CurrentContext.CancellationToken));
        image.Position = 0;
        var runtime = new AssemblyLoadContext(null, isCollectible: true);
        try
        {
            var assembly = runtime.LoadFromStream(image);
            Assert.Throws<TypeLoadException>(() => assembly.GetType("S", throwOnError: true));
        }
        finally
        {
            runtime.Unload();
        }

        Assert.That(result.IsExact, Is.False);
        Assert.That(result.Classification.Abstention, Is.EqualTo(FrontendAbstention.UnsupportedType));
        Assert.That(result.Program.Blocks.SelectMany(block => block.Instructions).OfType<IrLockInstruction>(), Is.Empty);
    }

    [Test]
    public void ErasedSynchronizedPartialMethodDoesNotBlockValueType()
    {
        var source = """
            using System.Runtime.CompilerServices;
            public partial struct S
            {
                [MethodImpl(MethodImplOptions.Synchronized)] partial void M();
                public int Target() => 1;
            }
            """;
        var result = LowerMethod(source, "Target");

        Assert.That(result.IsExact, Is.True);
    }

    [Test]
    public void SynchronizedAutoPropertyAccessorLowersExactlyWithLockInstruction()
    {
        var source =
            "public sealed class C { public int Value { [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.Synchronized)] get; [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.Synchronized)] set; } }";
        var tree = CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.CSharp12), "sync-auto.cs");
        var compilation = CSharpCompilation.Create(
            "SyncAuto",
            [tree],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        CompilationAssert.NoErrors(compilation);
        var model = compilation.GetSemanticModel(tree);
        var accessors = tree.GetRoot(TestContext.CurrentContext.CancellationToken)
            .DescendantNodes()
            .OfType<AccessorDeclarationSyntax>()
            .ToImmutableArray();

        Assert.That(accessors, Has.Length.EqualTo(2));
        foreach (var accessor in accessors)
        {
            var symbol = (IMethodSymbol)model.GetDeclaredSymbol(accessor)!;
            var context = new TotalLoweringContext(new IrFactory(), symbol, static _ => "sync-auto.cs");
            context.ModelReceiver();
            var lowered = RoslynProgramLowering.LowerAutoAccessor(context, accessor);

            Assert.That(lowered, Is.Not.Null);
            Assert.That(lowered!.IsExact, Is.True);
            var locks = lowered.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrLockInstruction>().ToImmutableArray();
            Assert.That(locks, Has.Length.EqualTo(1));
        }
    }

    [TestCase(
        "public static class C { public static int Target<T>(int x) where T : System.Exception { try { return 10 / x; } catch (T) { return 0; } } }"
    )]
    [TestCase(
        "public static class C { public static string Target<T>(int x) where T : System.Exception { try { return (10 / x).ToString(); } catch (T ex) { return ex.Message; } } }"
    )]
    [TestCase(
        "public static class C { public static int Target<T>(int x, bool flag) where T : System.Exception { try { return 10 / x; } catch (T ex) when (flag && ex != null) { return 0; } } }"
    )]
    [TestCase(
        "public static class C { public static int Target<T>(int x) where T : System.Exception { try { return 10 / x; } catch (T) { throw; } } }"
    )]
    [TestCase(
        "public static class C { public static int Target<TBase, TDerived>(int x) where TBase : System.IO.IOException where TDerived : TBase { try { return 10 / x; } catch (TDerived) { return 0; } } }"
    )]
    [TestCase(
        "public sealed class Runner<TException> where TException : System.Exception { public int Target(int x) { try { return 10 / x; } catch (TException) { return 0; } } }"
    )]
    [TestCase(
        "public static class C { public static int Target(int x) { try { return 10 / x; } catch (System.Exception ex) when (ex is System.DivideByZeroException dz && dz.HResult != 0) { return 1; } } }"
    )]
    public void GenericCatchAndFilterShapesLowerExactly(string source)
    {
        ArgumentNullException.ThrowIfNull(source);

        var result = LowerMethod(source, "Target");

        Assert.That(result.IsExact, Is.True, result.Classification.Abstention.ToString());
        Assert.That(result.ConstructionLimitExceeded, Is.False);
    }

    [Test]
    public void GenericCatchWithDisjointConstraintDoesNotCatchDivideByZero()
    {
        var source =
            "public static class C { public static int Target<T>(int x) where T : System.IO.IOException { try { return 10 / x; } catch (T) { return 17; } } }";
        var (result, context, _) = LowerMethodWithContext(source, "Target");

        Assert.That(result.IsExact, Is.True);

        var interpreter = new IrProgramInterpreter(result.Program.Factory);
        var entry = context.Parameters.Single().Entry;
        var initial = ImmutableDictionary<IrVarId, IrValue>.Empty.Add(
            entry,
            result.Program.Factory.CreateIntegerValue(result.Program.Factory.GetVariableInfo(entry).Type, 0)
        );
        var execution = interpreter.Execute(result.Program, initial, 10000, TestContext.CurrentContext.CancellationToken);

        Assert.That(execution.Status, Is.EqualTo(IrProgramExecutionStatus.Exception));
        Assert.That(execution.Exception!.Kind, Is.EqualTo(IrExceptionKind.DivideByZero));
        Assert.That(execution.ConsumedApproximation, Is.False);
    }

    [Test]
    public void InlinedGenericCatchUsesConstructedTypeArgumentExactly()
    {
        var source = """
            int Target(int x) => Helper<System.InvalidOperationException>(x);
            static int Helper<T>(int x) where T : System.Exception
            {
                try { return 10 / x; }
                catch (T) { return 17; }
            }
            """;
        using var subject = TypedProgramSubject.Create(source);
        var tree = subject.Compilation.SyntaxTrees.Single();
        var model = subject.Compilation.GetSemanticModel(tree);
        var helperSyntax = tree.GetRoot(TestContext.CurrentContext.CancellationToken)
            .DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single(method => method.Identifier.ValueText == "Helper");
        var helperGraph = ControlFlowGraph.Create(helperSyntax, model)!;
        var session = new TotalSourceCallSession(
            subject.Compilation,
            candidate => RoslynProgramLowering.LowerCandidate(helperGraph, candidate).IsExact,
            null,
            TestContext.CurrentContext.CancellationToken
        );
        var lowering = new RoslynTotalProgramLowerer(subject.Context, TestContext.CurrentContext.CancellationToken, session).Lower(
            subject.Graph
        );

        Assert.That(lowering.IsExact, Is.True);

        var normal = subject.Execute(lowering, [2]);
        Assert.That(normal.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
        Assert.That(normal.ReturnValue!.IntegerNumericValue, Is.EqualTo(new BigInteger(5)));
        Assert.That(normal.ConsumedApproximation, Is.False);

        var thrown = subject.Execute(lowering, [0]);
        Assert.That(thrown.Status, Is.EqualTo(IrProgramExecutionStatus.Exception));
        Assert.That(thrown.Exception!.Kind, Is.EqualTo(IrExceptionKind.DivideByZero));
        Assert.That(thrown.ConsumedApproximation, Is.False);
    }

    private static FrontendProgramLoweringResult LowerMethod(string source, string methodName)
    {
        return LowerMethodWithContext(source, methodName).Result;
    }

    private static (FrontendProgramLoweringResult Result, TotalLoweringContext Context, CSharpCompilation Compilation) LowerMethodWithContext(
        string source,
        string methodName
    )
    {
        var token = TestContext.CurrentContext.CancellationToken;
        var tree = CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.CSharp12), "lower-core-regions.cs", cancellationToken: token);
        var compilation = CSharpCompilation.Create(
            "LowerCoreRegions",
            [tree],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        CompilationAssert.NoErrors(compilation);
        var model = compilation.GetSemanticModel(tree);
        var declaration = tree.GetRoot(token)
            .DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single(method => method.Identifier.ValueText == methodName);
        var symbol = (IMethodSymbol)model.GetDeclaredSymbol(declaration, token)!;
        var graph = SourceBodyGraphs.CreateGraph(declaration, symbol, model, token)!;
        var context = new TotalLoweringContext(new IrFactory(singleThreaded: true), symbol, static _ => "lower-core-regions.cs")
        {
            AdmitsAsync = true,
            AdmitsOutParameters = true,
            AdmitsReferenceParameters = true,
            AdmitsUnknownInitializerCalls = true,
        };
        context.ModelReceiver();
        var lowered = RoslynProgramLowering.LowerCandidate(
            graph,
            context,
            static frame =>
            {
                frame.SourceCallPreconditions = [];
                return true;
            },
            resolveIl: null,
            token,
            opaqueCalls: true
        );
        return (lowered, context, compilation);
    }
}
