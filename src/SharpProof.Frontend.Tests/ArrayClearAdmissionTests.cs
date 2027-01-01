using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
using NUnit.Framework;
using SharpProof.Frontend.Host;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class ArrayClearAdmissionTests
{
    [TestCase(false)]
    [TestCase(true)]
    public async Task NonClearCallsAndSourceDefinedArrayCannotAcquireClearState(bool spoof)
    {
        var source = spoof
            ? "namespace System { public class Array { public static void Clear(Array data, int index, int length) { } } } public static class Probe { public static void Target() { System.Array.Clear(null, 0, 0); } }"
            : "public static class Probe { public static void Target(int[] data) { System.GC.KeepAlive(data); } }";
        var tree = CSharpSyntaxTree.ParseText(source);
        var compilation = CSharpCompilation.Create(
            "ClearOwnership",
            [tree],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );

        CompilationAssert.NoErrors(compilation);

        var syntax = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<InvocationExpressionSyntax>()
            .Single();
        var invocation = (IInvocationOperation)compilation.GetSemanticModel(tree).GetOperation(syntax)!;

        Assert.That(CSharpOperationSemantics.IsArrayClear(invocation.TargetMethod), Is.False);
        Assert.That(CSharpOperationSemantics.TypedArrayClearReceiver(invocation), Is.Null);
    }

    [TestCase("int[] data", "data", true)]
    [TestCase("int[] data", "(System.Array)data", true)]
    [TestCase("int[] data", "(System.Array)(object)data", false)]
    [TestCase("System.Array data", "data", false)]
    [TestCase("int[,] data", "data", false)]
    [TestCase("object data", "(int[])data", true)]
    [TestCase("decimal[] data", "data", true)]
    [TestCase("int[][][] data", "data", true)]
    [TestCase("object data", "(int[][][])data", true)]
    [TestCase("int[][][] data", "(System.Array)(object)data", false)]
    [TestCase("dynamic[] data", "data", true)]
    public async Task ClearRequiresTypedSzStorageAndRetainsCheckedDowncasts(string parameters, string value, bool admitted)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        ArgumentNullException.ThrowIfNull(value);

        var tree = CSharpSyntaxTree.ParseText(
            "public static class Probe { public static void Target(" + parameters + ") { System.Array.Clear(" + value + ", 0, 1); } }"
        );
        var compilation = CSharpCompilation.Create(
            "ClearAdmission",
            [tree],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );

        CompilationAssert.NoErrors(compilation);

        var syntax = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<InvocationExpressionSyntax>()
            .Single();
        var invocation = (IInvocationOperation)compilation.GetSemanticModel(tree).GetOperation(syntax)!;
        var operand = CSharpOperationSemantics.TypedArrayClearReceiver(invocation);

        Assert.That(operand != null, Is.EqualTo(admitted));
        if (parameters == "object data")
        {
            Assert.That(operand, Is.InstanceOf<IConversionOperation>());
        }
    }

    [TestCase("int[][][]")]
    [TestCase("dynamic[]")]
    public void ClearStoresTypedNullsInTheSelectedRange(string arrayType)
    {
        using var subject = TypedProgramSubject.Create($"void Target({arrayType} data) {{ System.Array.Clear(data, 0, 1); }}");
        var lowered = subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var nonempty = lowered.Program.Blocks.Single(block =>
            block.Name is { } name && subject.Factory.GetString(name) == "array-clear:nonempty"
        );
        var write = nonempty.Instructions.OfType<IrWriteInstruction>().Single();

        Assert.That(write.Region, Is.EqualTo(IrWriteRegion.Element));
        Assert.That(write.IsStore, Is.True);
        Assert.That(write.Length, Is.Not.Null);
        Assert.That(write.Value, Is.InstanceOf<IrNullTerm>());
        Assert.That(write.Value!.Type, Is.EqualTo(subject.Factory.GetTypeInfo(write.Target!.Type).ElementType));
    }
}
