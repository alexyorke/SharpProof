using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using NUnit.Framework;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class RoslynVersionCompatibilityTests
{
    [Test]
    public void FindPropertyResolvesDirectInheritedAndMissingInterfaceProperties()
    {
        Assert.That(RoslynVersionCompatibility.FindProperty(typeof(INamedTypeSymbol), "ExtensionParameter"), Is.Not.Null);
        Assert.That(RoslynVersionCompatibility.FindProperty(typeof(INamedTypeSymbol), "IsExtension"), Is.Not.Null);
        Assert.That(RoslynVersionCompatibility.FindProperty(typeof(IEventSymbol), "PartialImplementationPart"), Is.Not.Null);
        Assert.That(RoslynVersionCompatibility.FindProperty(typeof(INamedTypeSymbol), "DoesNotExistOnAnyRoslynVersion"), Is.Null);
    }

    [Test]
    public async Task CompatibilityHelpersHandleStandardSymbolsAndSyntaxNodes()
    {
        var tree = CSharpSyntaxTree.ParseText("public sealed class C { public event System.Action? Changed; }");
        var compilation = CSharpCompilation.Create("CompatSubject", [tree], TestMetadataReferences.Platform);
        var type = compilation.GetTypeByMetadataName("C")!;
        var ev = type.GetMembers("Changed").OfType<IEventSymbol>().Single();

        Assert.That(RoslynVersionCompatibility.IsExtension(type), Is.False);
        Assert.That(RoslynVersionCompatibility.ExtensionParameter(type), Is.Null);
        Assert.That(RoslynVersionCompatibility.PartialImplementationPart(ev), Is.Null);
        Assert.That(RoslynVersionCompatibility.IsFieldExpression(null), Is.False);
        Assert.That(RoslynVersionCompatibility.IsFieldExpression(await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken)), Is.False);
    }
}
