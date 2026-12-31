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
    public void NestedAsyncMethodBuilderAttributeLookalikeIsNotAMethodBuilder()
    {
        const string source =
            "namespace System.Runtime.CompilerServices { public class Outer { "
            + "public sealed class AsyncMethodBuilderAttribute : System.Attribute { public AsyncMethodBuilderAttribute(System.Type t) { } } } } "
            + "public static class C { [System.Runtime.CompilerServices.Outer.AsyncMethodBuilderAttribute(typeof(object))] "
            + "public static async System.Threading.Tasks.Task M() { await System.Threading.Tasks.Task.Yield(); } }";
        var compilation = CSharpCompilation.Create(
            "NestedBuilderLookalike",
            [CSharpSyntaxTree.ParseText(source)],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        var method = compilation.GetTypeByMetadataName("C")!.GetMembers("M").OfType<IMethodSymbol>().Single();

        Assert.That(TotalLoweringContext.HasMethodBuilder(method), Is.False);
    }

    [Test]
    public void FrameworkAsyncMethodBuilderAttributeIsAMethodBuilder()
    {
        const string source =
            "public static class C { [System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(System.Runtime.CompilerServices.AsyncTaskMethodBuilder))] "
            + "public static async System.Threading.Tasks.Task M() { await System.Threading.Tasks.Task.Yield(); } }";
        var compilation = CSharpCompilation.Create(
            "FrameworkBuilderAttribute",
            [CSharpSyntaxTree.ParseText(source)],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        var method = compilation.GetTypeByMetadataName("C")!.GetMembers("M").OfType<IMethodSymbol>().Single();

        Assert.That(TotalLoweringContext.HasMethodBuilder(method), Is.True);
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
