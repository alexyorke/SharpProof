using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class FreshReceiverCompilationBoundaryCoverageTests
{
    [TestCase("return (new[] { x })[0]++;", 0)]
    [TestCase("return new[] { x, 0 }[1] += x;", 0)]
    [TestCase("System.Array.Clear(new[] { x }); return x;", 0)]
    [TestCase("return new int[] { x }[0]++;", 0)]
    [TestCase("return input[0]++;", 1)]
    [TestCase("var a = new[] { x }; a = input; return a[0]++;", 1)]
    [TestCase("var a = new[] { x }; Published = a; return a[0]++;", 1)]
    [TestCase("return (new[] { input[0] = x })[0]++;", 1)]
    public void ArrayWriteVisibilityFollowsTheReceiverOwnership(string body, int observableWrites)
    {
        using var subject = TypedProgramSubject.Create(
            "int Target(int x, int[] input) { " + body + " } static int[] Published;");
        subject.Context.AdmitsReferenceParameters = true;
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        var writes = lowering.Program.Blocks.SelectMany(block => block.Instructions).OfType<IrWriteInstruction>()
            .Where(write => write.Region == IrWriteRegion.Element).ToArray();
        Assert.That(writes, Is.Not.Empty);
        Assert.That(writes.Count(write => IrWriteSites.IsObservable(subject.Factory, write)), Is.EqualTo(observableWrites));
    }

    [TestCase("source", true)]
    [TestCase("missing", false)]
    [TestCase("different", false)]
    public async Task ParenthesizedFreshReceiverRequiresItsActualCompilation(string mode, bool expected)
    {
        ArgumentNullException.ThrowIfNull(mode);

        var tree = CSharpSyntaxTree.ParseText(
            "public sealed class Box { public int Value; } public static class Subject { public static int Target() { ((new Box())).Value = 17; return 17; } }"
        );
        var compilation = CSharpCompilation.Create(
            "FreshReceiverBoundary",
            [tree],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );

        CompilationAssert.NoErrors(compilation);

        var receiver = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<MemberAccessExpressionSyntax>()
            .Single()
            .Expression;
        Compilation? selected = mode switch
        {
            "source" => compilation,
            "missing" => null,
            _ => CSharpCompilation.Create(
                "DifferentReceiverBoundary",
                [CSharpSyntaxTree.ParseText("public sealed class Other { }")],
                TestMetadataReferences.Platform,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
            ),
        };

        Assert.That(CSharpOperationSemantics.IsFreshReceiver(receiver, selected), Is.EqualTo(expected));
    }
}
