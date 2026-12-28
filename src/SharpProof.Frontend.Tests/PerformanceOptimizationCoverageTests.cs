using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class PerformanceOptimizationCoverageTests
{
    private static CSharpCompilation CreateCompilation(string source, LanguageVersion version = LanguageVersion.CSharp12)
    {
        var tree = CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(version));
        var compilation = CSharpCompilation.Create(
            "PerfOptCoverageSubject",
            [tree],
            TestMetadataReferences.WithSharpProof,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        Assert.That(compilation.GetDiagnostics().Where(static d => d.Severity == DiagnosticSeverity.Error), Is.Empty);
        return compilation;
    }

    [Test]
    public async Task RepeatedUnlowerableCalleeUsesNegativeMemoization()
    {
        const string source = """
            public static class Subject
            {
                private static unsafe int Unlowerable(int x)
                {
                    int* p = &x;
                    return *p;
                }

                public static int Caller(int x)
                {
                    return Unlowerable(x) + Unlowerable(x + 1);
                }
            }
            """;
        var tree = CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.CSharp12));
        var compilation = CSharpCompilation.Create(
            "NegativeMemoSubject",
            [tree],
            TestMetadataReferences.WithSharpProof,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: true)
        );

        Assert.That(compilation.GetDiagnostics().Where(static d => d.Severity == DiagnosticSeverity.Error), Is.Empty);

        var model = compilation.GetSemanticModel(tree);
        var callerSyntax = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single(m => m.Identifier.ValueText == "Caller");
        var callerSymbol = (IMethodSymbol)model.GetDeclaredSymbol(callerSyntax)!;
        var graph = ControlFlowGraph.Create(callerSyntax, model)!;
        var context = new TotalLoweringContext(new IrFactory(), callerSymbol) { AdmitsUnknownInitializerCalls = true };

        var result = RoslynProgramLowering.LowerCandidate(
            graph,
            context,
            static frame =>
            {
                frame.SourceCallPreconditions = [];
                return true;
            },
            resolveIl: null,
            TestContext.CurrentContext.CancellationToken,
            opaqueCalls: true
        );

        Assert.That(result.IsExact, Is.True);
    }

    [Test]
    public async Task SharedFramePropagatesCapturedCellsAndCallPreconditions()
    {
        const string source = """
            using System;
            public static class Subject
            {
                public static int Leaf(int x) => x + 1;

                public static int Inner(int x)
                {
                    int captured = x;
                    Func<int> f = () => captured;
                    return f != null ? Leaf(captured) : 0;
                }

                public static int Middle(int x) => Inner(x);

                public static int Outer(int x, bool filter)
                {
                    try
                    {
                        return Middle(x);
                    }
                    catch (Exception) when (filter)
                    {
                        return -1;
                    }
                }
            }
            """;
        var compilation = CreateCompilation(source);
        var tree = compilation.SyntaxTrees[0];
        var model = compilation.GetSemanticModel(tree);
        var outerSyntax = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single(m => m.Identifier.ValueText == "Outer");
        var outerSymbol = (IMethodSymbol)model.GetDeclaredSymbol(outerSyntax)!;
        var graph = ControlFlowGraph.Create(outerSyntax, model)!;
        var factory = new IrFactory();
        var context = new TotalLoweringContext(factory, outerSymbol) { AdmitsUnknownInitializerCalls = true };

        var result = RoslynProgramLowering.LowerCandidate(
            graph,
            context,
            frame =>
            {
                if (frame.Target.Name == "Leaf")
                {
                    var site = frame.Factory.CreateOperation("req", new IrSourceSpan("shared.cs", 0, 1, 1, 1));
                    frame.SourceCallPreconditions =
                    [
                        new TotalSourcePrecondition(frame.Factory.Boolean(true), frame.Factory.Boolean(true), site),
                    ];
                }
                else
                {
                    frame.SourceCallPreconditions = [];
                }
                return true;
            },
            resolveIl: null,
            TestContext.CurrentContext.CancellationToken,
            opaqueCalls: true
        );

        Assert.That(result.IsExact, Is.True);
        Assert.That(result.CallPreconditions, Is.Not.Empty);
    }

    [Test]
    public async Task LazyContextCollectionsCoverComparablesComparersThisCaptureAndSpecificationRestore()
    {
        const string source = """
            using System;
            using System.Collections.Generic;
            using SharpProof.Attributes;

            public sealed class Holder
            {
                public int Value;

                public int CompareDirect(int other) => Value.CompareTo(other);

                public int CompareCaptured(bool flag, int x, int y) => this.Value.CompareTo(flag ? x : y);

                public int BranchThisField(bool flag)
                {
                    this.Value = flag ? 1 : 2;
                    return this.Value;
                }

                public static int CompareWithNullable(Comparer<int>? param, bool flag, int a, int b)
                {
                    Comparer<int>? local = null;
                    var chosen = local ?? param;
                    var captured = (flag ? Comparer<int>.Default : Comparer<int>.Default).Compare(a, b);
                    return chosen == null ? captured : chosen.Compare(a, b);
                }

                public static int WithSpec(int x)
                {
                    Contract.Requires(x > 0);
                    return x;
                }
            }
            """;
        var compilation = CreateCompilation(source);
        var tree = compilation.SyntaxTrees[0];
        var model = compilation.GetSemanticModel(tree);
        var token = TestContext.CurrentContext.CancellationToken;

        foreach (var name in new[] { "CompareDirect", "CompareCaptured", "BranchThisField" })
        {
            var syntax = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
                .DescendantNodes()
                .OfType<MethodDeclarationSyntax>()
                .Single(m => m.Identifier.ValueText == name);
            var symbol = (IMethodSymbol)model.GetDeclaredSymbol(syntax)!;
            var graph = ControlFlowGraph.Create(syntax, model)!;
            var context = new TotalLoweringContext(new IrFactory(), symbol);
            context.ModelReceiver();
            var lowered = RoslynProgramLowering.LowerCandidate(graph, context, token);
            Assert.That(lowered.IsExact, Is.True, name);
        }

        // Nullable default comparer tracking with specialized parameter + null local.
        var compSyntax = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single(m => m.Identifier.ValueText == "CompareWithNullable");
        var compSymbol = (IMethodSymbol)model.GetDeclaredSymbol(compSyntax)!;
        var compGraph = ControlFlowGraph.Create(compSyntax, model)!;
        var compContext = new TotalLoweringContext(new IrFactory(), compSymbol);
        compContext.SpecializeNullableDefaultComparerParameter(compSymbol.Parameters[0]);
        compContext.TrackDefaultComparers(compGraph);

        // ExcludeSpecificationCall + RestoreSpecificationCall on lazy _specificationCalls
        // and continuation cache invalidation on both paths.
        var specSyntax = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single(m => m.Identifier.ValueText == "WithSpec");
        var specSymbol = (IMethodSymbol)model.GetDeclaredSymbol(specSyntax)!;
        var specGraph = ControlFlowGraph.Create(specSyntax, model)!;
        var specOp = model.GetOperation(specSyntax, token)!.Descendants().OfType<IInvocationOperation>().First();
        var specContext = new TotalLoweringContext(new IrFactory(), specSymbol);

        Assert.That(specContext.TryGetExactSpecificationContinuation(specGraph, compilation, specGraph.Blocks[0], out _), Is.False);
        specContext.CacheExactSpecificationContinuation(
            specGraph,
            compilation,
            specGraph.Blocks[0],
            new TotalLoweringContext.ExactSpecificationContinuation(specGraph.Blocks[0], 1)
        );

        Assert.That(specContext.TryGetExactSpecificationContinuation(specGraph, compilation, specGraph.Blocks[0], out _), Is.True);
        specContext.ExcludeSpecificationCall(specOp);

        Assert.That(specContext.HasSpecificationCalls, Is.True);
        Assert.That(specContext.TryGetExactSpecificationContinuation(specGraph, compilation, specGraph.Blocks[0], out _), Is.False);
        specContext.ExcludeSpecificationCall(specOp);
        specContext.CacheExactSpecificationContinuation(
            specGraph,
            compilation,
            specGraph.Blocks[0],
            new TotalLoweringContext.ExactSpecificationContinuation(specGraph.Blocks[0], 1)
        );

        Assert.That(specContext.TryGetExactSpecificationContinuation(specGraph, compilation, specGraph.Blocks[0], out _), Is.True);
        specContext.RestoreSpecificationCall(specOp);

        Assert.That(specContext.HasSpecificationCalls, Is.False);
        Assert.That(specContext.TryGetExactSpecificationContinuation(specGraph, compilation, specGraph.Blocks[0], out _), Is.False);
        specContext.RestoreSpecificationCall(specOp);
        specContext.RecordThisCapture(default);

        Assert.That(specContext.IsThisCapture(default), Is.True);
    }

    [Test]
    public async Task CapturedThisRequiresAModeledReceiver()
    {
        var compilation = CreateCompilation(
            """
            public sealed class Box {
                static Box Pick(Box box, int value) => box;
                public Box Target(bool flag) => Pick(this, flag ? 1 : 2);
            }
            """
        );
        var tree = compilation.SyntaxTrees.Single();
        var model = compilation.GetSemanticModel(tree);
        var method = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single(item => item.Identifier.ValueText == "Target");
        var graph = ControlFlowGraph.Create(method, model)!;
        var capture = graph
            .Blocks.SelectMany(block => block.Operations)
            .OfType<IFlowCaptureOperation>()
            .Single(item => item.Value is IInstanceReferenceOperation);
        var reference = graph
            .Blocks.Select(block => block.BranchValue)
            .OfType<IInvocationOperation>()
            .Single()
            .Descendants()
            .OfType<IFlowCaptureReferenceOperation>()
            .Single(item => item.Id.Equals(capture.Id));
        var factory = new IrFactory();
        var context = new TotalLoweringContext(factory, model.GetDeclaredSymbol(method)!);
        context.RecordThisCapture(capture.Id);
        var builder = new IrProgramBuilder(factory);
        var entry = builder.CreateBlock();
        var lowerer = new RoslynTotalExpressionLowerer(context, builder);

        Assert.That(lowerer.LowerBodyValue(reference, entry).Classification.IsExact, Is.False);
        context.ModelReceiver();
        var result = lowerer.LowerBodyValue(reference, entry);

        Assert.That(result.Classification.IsExact, Is.True);
        Assert.That(result.Value, Is.SameAs(context.ThisValue()));
    }

    [Test]
    public async Task ExtensionReceiverModelsImplicitExtensionParameter()
    {
        const string source = """
            public sealed class Box { public int N; }
            public static class BoxExtensions
            {
                extension(Box b)
                {
                    public int Get() => b.N;
                }
            }
            """;
        var compilation = CreateCompilation(source, LanguageVersion.Preview);
        var tree = compilation.SyntaxTrees[0];
        var model = compilation.GetSemanticModel(tree);
        var syntax = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single(m => m.Identifier.ValueText == "Get");
        var symbol = (IMethodSymbol)model.GetDeclaredSymbol(syntax)!;
        var context = new TotalLoweringContext(new IrFactory(), symbol);

        context.ModelExtensionReceiver();

        Assert.That(context.Parameters, Has.Length.EqualTo(1));
    }

    [Test]
    public async Task OpaqueCallOutOfOrderArgumentsAndStructStoreChecksAreCovered()
    {
        const string externalSource = """
            public static class ExternalOpaque
            {
                public static int WithOptional(int a, int b = 1, params int[] rest) => a + b + rest.Length;
                public static int WithOptionalOnly(int a, int b = 1) => a + b;
            }
            """;
        var externalCompilation = CSharpCompilation.Create(
            "ExternalOpaqueLib",
            [CSharpSyntaxTree.ParseText(externalSource, new CSharpParseOptions(LanguageVersion.CSharp12))],
            TestMetadataReferences.WithSharpProof,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        using var peStream = new System.IO.MemoryStream();
        var emit = externalCompilation.Emit(peStream);

        Assert.That(emit.Success, Is.True);

        var externalRef = MetadataReference.CreateFromImage(peStream.ToArray());

        const string source = """
            using System;
            using System.Runtime.InteropServices;

            public struct Counter
            {
                public int Value;
                public int Read(int x) => Value + x;
            }

            public sealed class CounterHolder
            {
                public Counter C;
            }

            public static class CallShapeSubject
            {
                [DllImport("native")]
                private static extern int NativeRef(ref int value);

                [DllImport("native")]
                private static extern int NativeOut(out int value);

                private static int ReadIn(in int a, in int b) => a + b;

                public static int OutOfOrderOptionalAndParams(int x)
                {
                    return ExternalOpaque.WithOptional(x) + ExternalOpaque.WithOptional(x, 2, 3, 4) + ExternalOpaque.WithOptionalOnly(b: 2, a: x);
                }

                public static int ProtectedExternRef(int x)
                {
                    try
                    {
                        return NativeRef(ref x);
                    }
                    catch (Exception)
                    {
                        return x;
                    }
                }

                public static int ProtectedExternOut(int x)
                {
                    try
                    {
                        return NativeOut(out x);
                    }
                    catch (Exception)
                    {
                        return x;
                    }
                }

                public static int MutatingStructArg(CounterHolder h)
                {
                    return h.C.Read(h.C.Value = 3);
                }

                public static int NonMutatingStructArg(CounterHolder h)
                {
                    return h.C.Read(5);
                }

                public static int MixedInArguments(int x)
                {
                    return ReadIn(in x, x + 1);
                }
            }
            """;

        var compilation = CSharpCompilation.Create(
            "CallShapeSubjectAssembly",
            [CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.CSharp12))],
            TestMetadataReferences.WithSharpProof.Add(externalRef),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );

        Assert.That(compilation.GetDiagnostics().Where(static d => d.Severity == DiagnosticSeverity.Error), Is.Empty);

        var tree = compilation.SyntaxTrees[0];
        var model = compilation.GetSemanticModel(tree);
        foreach (
            var name in new[]
            {
                "OutOfOrderOptionalAndParams",
                "ProtectedExternRef",
                "ProtectedExternOut",
                "MutatingStructArg",
                "NonMutatingStructArg",
                "MixedInArguments",
            }
        )
        {
            var syntax = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
                .DescendantNodes()
                .OfType<MethodDeclarationSyntax>()
                .Single(m => m.Identifier.ValueText == name);
            var symbol = (IMethodSymbol)model.GetDeclaredSymbol(syntax)!;
            var graph = ControlFlowGraph.Create(syntax, model)!;
            var context = new TotalLoweringContext(new IrFactory(singleThreaded: true), symbol)
            {
                AdmitsOutParameters = true,
                AdmitsReferenceParameters = true,
                AdmitsUnknownInitializerCalls = true,
            };
            var result = RoslynProgramLowering.LowerCandidate(
                graph,
                context,
                frame =>
                {
                    frame.SourceCallPreconditions = [];
                    return true;
                },
                resolveIl: null,
                TestContext.CurrentContext.CancellationToken,
                opaqueCalls: true
            );
            Assert.That(result, Is.Not.Null);
        }
    }

    [Test]
    public async Task TemporaryNamesCoverLazySlotsAndOverflow()
    {
        var compilation = CreateCompilation("public static class TempSubject { public static int M(int x) => x; }");
        var tree = compilation.SyntaxTrees[0];
        var model = compilation.GetSemanticModel(tree);
        var syntax = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single();
        var symbol = (IMethodSymbol)model.GetDeclaredSymbol(syntax)!;
        var factory = new IrFactory(singleThreaded: true);
        var context = new TotalLoweringContext(factory, symbol);
        IrVarId last = default;
        for (var i = 0; i <= 4096; i++)
        {
            last = context.Temporary(factory.IntegerType);
        }

        Assert.That(factory.GetString(factory.GetVariableInfo(last).Name), Is.EqualTo("temp:4096"));
    }
}
