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
        var options = new IrProgramReplayOptions(static _ => null)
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
}
