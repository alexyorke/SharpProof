using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
using NUnit.Framework;
using SharpProof.Frontend.Host;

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

        Assert.That(compilation.GetDiagnostics().Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error), Is.Empty);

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

        Assert.That(compilation.GetDiagnostics().Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error), Is.Empty);

        var syntax = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<InvocationExpressionSyntax>()
            .Single();
        var invocation = (IInvocationOperation)compilation.GetSemanticModel(tree).GetOperation(syntax)!;
        var operand = CSharpOperationSemantics.TypedArrayClearReceiver(invocation);

        Assert.That(operand != null, Is.EqualTo(admitted));
        if (value == "(int[])data")
        {
            Assert.That(operand, Is.InstanceOf<IConversionOperation>());
        }
    }
}
