using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FlowAnalysis;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class ConditionalFieldStoreLoweringTests
{
    [TestCase("flag = value && gate;")]
    [TestCase("this.flag = value || gate;")]
    [TestCase("flag = value ? gate : !gate;")]
    [TestCase("this.flag = value ? gate : throw new System.ArgumentException();")]
    public void SetterStoresOnTheModeledReceiverAfterTheBranch(string assignment)
    {
        ArgumentNullException.ThrowIfNull(assignment);

        var source = "public sealed class Box { bool flag, gate; public bool Enabled { set { " + assignment + " } } }";
        var tree = CSharpSyntaxTree.ParseText(source);
        var compilation = CSharpCompilation.Create(
            "Box",
            [tree],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        CompilationAssert.NoErrors(compilation);
        var syntax = tree.GetRoot().DescendantNodes().OfType<AccessorDeclarationSyntax>().Single();
        var model = compilation.GetSemanticModel(tree);
        var context = new TotalLoweringContext(new IrFactory(), (IMethodSymbol)model.GetDeclaredSymbol(syntax)!);
        context.ModelReceiver();
        var graph = ControlFlowGraph.Create(syntax, model)!;
        var lowered = RoslynProgramLowering.LowerCandidate(
            graph,
            context,
            static _ => true,
            null,
            TestContext.CurrentContext.CancellationToken,
            opaqueCalls: true
        );

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var write = lowered.Program.Blocks.SelectMany(block => block.Instructions).OfType<IrWriteInstruction>().Single();
        Assert.That(write.Region, Is.EqualTo(IrWriteRegion.Field));
        Assert.That(write.IsFieldStore, Is.True);
        Assert.That(((IrCastTerm)write.Target!).Operand, Is.EqualTo(context.ReceiverValue()));
        Assert.That(write.Value!.Type, Is.EqualTo(context.Factory.BooleanType));
    }

    [TestCase("flag = value && gate;")]
    [TestCase("this.flag = value || gate;")]
    [TestCase("flag = value ? gate : !gate;")]
    [TestCase("this.flag = value ? gate : !flag;")]
    [TestCase("flag = value && (flag = gate);")]
    public void ReadingTheFieldAfterTheSetterMatchesTheRuntime(string assignment)
    {
        ArgumentNullException.ThrowIfNull(assignment);

        using var subject = TypedProgramSubject.Create(
            "bool Target(bool first, bool second) { var box = new Box(); box.gate = second; box.Enabled = first; return box.flag; }",
            "public sealed class Box { public bool flag, gate; public bool Enabled { set { " + assignment + " } } }"
        );
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        foreach (var first in new[] { false, true })
        foreach (var second in new[] { false, true })
        {
            var replay = subject.Execute(lowered, [first, second]);
            Assert.That(replay.Status, Is.EqualTo(IrProgramExecutionStatus.Returned), replay.Unsupported?.Detail);
            Assert.That(replay.ConsumedApproximation, Is.False);
            Assert.That(replay.ReturnValue!.Boolean, Is.EqualTo(subject.Invoke([first, second])));
        }
    }
}
