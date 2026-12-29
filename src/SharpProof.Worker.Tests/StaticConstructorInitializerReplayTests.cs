using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FlowAnalysis;
using NUnit.Framework;
using SharpProof.Frontend;
using SharpProof.Frontend.Host;
using SharpProof.Ir;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class StaticConstructorInitializerReplayTests
{
    [TestCase(false)]
    [TestCase(true)]
    public async Task InitializersWriteInOrderAndAnInitializerFaultBypassesTheBodyHandler(bool fault)
    {
        var source = $$"""
            public class Holder
            {
                private static readonly int First = 11;
                private static int Second { get; } = {{(fault ? "(new int[0])[0]" : "12")}};
                private static int Result;
                static Holder() { try { Result = 13; } catch { Result = 14; } }
            }
            """;
        var tree = CSharpSyntaxTree.ParseText(source, path: "Holder.cs");
        var compilation = CSharpCompilation.Create(
            "StaticInitializerReplay",
            [tree],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        var model = compilation.GetSemanticModel(tree);
        var cancellationToken = TestContext.CurrentContext.CancellationToken;
        var syntax = (await tree.GetRootAsync(cancellationToken)).DescendantNodes().OfType<ConstructorDeclarationSyntax>().Single();
        var factory = new IrFactory();
        var context = new TotalLoweringContext(factory, model.GetDeclaredSymbol(syntax)!);
        var lowered = RoslynProgramLowering.LowerCandidate(
            ControlFlowGraph.Create(syntax, model)!,
            context,
            static _ => true,
            null,
            cancellationToken,
            opaqueCalls: true
        );
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.ToString());
        var writes = new List<int>();
        var options = new IrProgramReplayOptions(request =>
        {
            var type = factory.GetVariableInfo(request.Variable).Type;
            return factory.GetTypeInfo(type).Kind switch
            {
                IrTypeKind.Boolean => factory.CreateBooleanValue(false),
                IrTypeKind.Integer => factory.CreateIntegerValue(type, 1L),
                _ => factory.CreateNullValue(type)
            };
        })
        {
            WriteObserver = write =>
            {
                if (write.Region == IrWriteRegion.Static)
                { writes.Add(factory.GetOperationInfo(write.Operation).SourceSpan!.Line); }
            }
        };
        var result = new IrProgramInterpreter(factory).Execute(lowered.Program, null, 5000, options);
        Assert.That(result.Status, Is.EqualTo(fault ? IrProgramExecutionStatus.Exception : IrProgramExecutionStatus.Returned),
            result.Unsupported?.Detail);
        Assert.That(writes, Is.EqualTo(fault ? new[] { 3 } : new[] { 3, 4, 6 }));
    }

    [Test]
    public async Task PartialTypeAndEventInitializersReplayInEmittedOrderAcrossTrees()
    {
        const string firstSource = """
            public partial class Holder
            {
                private static readonly int First = 1;
                public static event System.Action? Ready = delegate { };
                static Holder() { Result = First; }
            }
            """;
        const string secondSource = """
            public partial class Holder
            {
                private static readonly int Second = 2;
                private static int Result;
            }
            """;
        var token = TestContext.CurrentContext.CancellationToken;
        var tree1 = CSharpSyntaxTree.ParseText(firstSource, path: "Holder.First.cs", cancellationToken: token);
        var tree2 = CSharpSyntaxTree.ParseText(secondSource, path: "Holder.Second.cs", cancellationToken: token);
        var compilation = CSharpCompilation.Create(
            "PartialStaticReplay",
            [tree1, tree2],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        var model = compilation.GetSemanticModel(tree1);
        var syntax = (await tree1.GetRootAsync(token)).DescendantNodes().OfType<ConstructorDeclarationSyntax>().Single();
        var method = (IMethodSymbol)model.GetDeclaredSymbol(syntax, token)!;
        var graph = SourceBodyGraphs.CreateGraph(syntax, method, model, token)!;
        var factory = new IrFactory();
        var context = new TotalLoweringContext(factory, method);
        var lowered = RoslynProgramLowering.LowerCandidate(graph, context, static _ => true, null, token, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.ToString());
        var writes = new List<string>();
        var options = new IrProgramReplayOptions(request =>
        {
            var type = factory.GetVariableInfo(request.Variable).Type;
            return factory.GetTypeInfo(type).Kind switch
            {
                IrTypeKind.Boolean => factory.CreateBooleanValue(false),
                IrTypeKind.Integer => factory.CreateIntegerValue(type, 1L),
                _ => factory.CreateNullValue(type)
            };
        })
        {
            WriteObserver = write =>
            {
                if (write.Region == IrWriteRegion.Static)
                {
                    var span = factory.GetOperationInfo(write.Operation).SourceSpan!;
                    writes.Add(span.Document + ":" + span.Line);
                }
            }
        };
        var result = new IrProgramInterpreter(factory).Execute(lowered.Program, null, 5000, options, token);
        Assert.That(result.Status, Is.EqualTo(IrProgramExecutionStatus.Returned), result.Unsupported?.Detail);
        Assert.That(writes, Is.EqualTo(new[] { "Holder.First.cs:3", "Holder.First.cs:4", "Holder.Second.cs:3", "Holder.First.cs:5" }));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task DestructorWithBaseFinalizerReplaysBodyWriteBeforeBaseFinalizerCall(bool baseThrows)
    {
        const string source = """
            public class BaseHolder { ~BaseHolder() { } }
            public class DerivedHolder : BaseHolder
            {
                private static int Closed;
                ~DerivedHolder() { Closed = 1; }
            }
            """;
        var token = TestContext.CurrentContext.CancellationToken;
        var tree = CSharpSyntaxTree.ParseText(source, path: "DerivedHolder.cs", cancellationToken: token);
        var compilation = CSharpCompilation.Create(
            "DestructorReplay",
            [tree],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        var model = compilation.GetSemanticModel(tree);
        var syntax = (await tree.GetRootAsync(token))
            .DescendantNodes()
            .OfType<DestructorDeclarationSyntax>()
            .Single(static node => node.Identifier.ValueText == "DerivedHolder");
        var method = (IMethodSymbol)model.GetDeclaredSymbol(syntax, token)!;
        var graph = SourceBodyGraphs.CreateGraph(syntax, method, model, token)!;
        var factory = new IrFactory();
        var context = new TotalLoweringContext(factory, method) { AdmitsDestructor = true };
        context.ModelReceiver();
        var lowered = RoslynProgramLowering.LowerCandidate(graph, context, static _ => true, null, token, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.ToString());
        var receiver = context.Receiver!.Entry;
        var inputs = System.Collections.Immutable.ImmutableDictionary<IrVarId, IrValue>.Empty.Add(
            receiver,
            factory.CreateReferenceValue(factory.GetVariableInfo(receiver).Type, new object())
        );
        var events = new List<string>();
        var options = new IrProgramReplayOptions(_ => factory.CreateBooleanValue(baseThrows))
        {
            CompletedInstructionObserver = (instruction, _, _) =>
            {
                if (instruction is IrWriteInstruction { Region: IrWriteRegion.Static })
                { events.Add("write"); }
                else if (instruction is IrCallInstruction)
                { events.Add("base-finalizer"); }
            }
        };
        var result = new IrProgramInterpreter(factory).Execute(lowered.Program, inputs, 5000, options, token);
        Assert.That(result.Status, Is.EqualTo(baseThrows ? IrProgramExecutionStatus.Exception : IrProgramExecutionStatus.Returned),
            result.Unsupported?.Detail);
        Assert.That(events, Is.EqualTo(new[] { "write", "base-finalizer" }));
    }
}
