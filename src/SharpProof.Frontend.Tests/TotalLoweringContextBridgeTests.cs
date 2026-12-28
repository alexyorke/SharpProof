using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class TotalLoweringContextBridgeTests
{
    [Test]
    public void BridgeValueAbstainsInsteadOfCrashingOnAnInadmissibleCast()
    {
        // An integer value has no cast to object in the IR. The bridge must end the region as an
        // abstention; before the fix it threw ArgumentException and crashed the analyzer.
        var compilation = CSharpCompilation.Create(
            "BridgeAbstention",
            [CSharpSyntaxTree.ParseText("public static class Subject { public static void F() { } }")],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        var method = compilation.GetTypeByMetadataName("Subject")!.GetMembers("F").OfType<IMethodSymbol>().Single();
        var factory = new IrFactory();
        var context = new TotalLoweringContext(factory, method);

        var rejection = Assert.Throws<FrontendLoweringRejectionException>(
            (Action)(() => context.BridgeValue(factory.Integer(1), factory.ObjectType))
        );

        Assert.That(rejection!.Reason, Is.EqualTo(FrontendAbstention.UnsupportedType));
    }

    [Test]
    public void ReferenceDowncastAbstainsForAnIncompatibleOperand()
    {
        var factory = new IrFactory();
        var result = CSharpOperationSemantics.ReferenceDowncast(factory, factory.ObjectType, factory.Integer(1), factory.Boolean(true));

        Assert.That(result.Classification.IsExact, Is.False);
        Assert.That(result.Classification.Abstention, Is.EqualTo(FrontendAbstention.UnsupportedType));
    }
}
