using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
using NUnit.Framework;

namespace SharpProof.Frontend.Test;

// A framework type is one the framework's own assembly declares, not one that only shares its name.
[TestFixture]
public sealed class FrameworkTypeIdentityTests
{
    [Test]
    public void ASourceTypeWithAFrameworkNameIsNotAFrameworkValue()
    {
        var compilation = Compile("Shadow", "namespace System.Threading { public sealed class AsyncLocal<T> { } } " +
            "public class C { object M() => new System.Threading.AsyncLocal<int>(); }", new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var tree = compilation.SyntaxTrees.Single();
        var creation = (IObjectCreationOperation)compilation.GetSemanticModel(tree)
            .GetOperation(tree.GetRoot().DescendantNodes().OfType<ObjectCreationExpressionSyntax>().Single())!;

        Assert.That(CSharpOperationSemantics.IsFrameworkValueCreation(creation, patterns: false, out _, out _), Is.False);
    }

    // The .NET Framework signs mscorlib with the ECMA key.
    [Test]
    public void ATypeOfAnEcmaSignedMscorlibIsAFrameworkType()
    {
        var key = new byte[] { 0, 0, 0, 0, 0, 0, 0, 0, 4, 0, 0, 0, 0, 0, 0, 0 };
        var library = Compile("mscorlib", "namespace System { public sealed class Sample { } }",
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, publicSign: true,
                cryptoPublicKey: System.Collections.Immutable.ImmutableArray.Create(key)));
        // The platform's own mscorlib facade has the same identity and would hide this one.
        var platform = Compile("Consumer", "public class C { }", new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        // A compiled reference: a source one would count its types as user code.
        using var image = new System.IO.MemoryStream();
        Assert.That(library.Emit(image, cancellationToken: TestContext.CurrentContext.CancellationToken).Success, Is.True);
        var compilation = platform.RemoveReferences(platform.References.Where(static reference =>
                reference.Display?.EndsWith("mscorlib.dll", System.StringComparison.OrdinalIgnoreCase) == true))
            .AddReferences(MetadataReference.CreateFromImage(image.ToArray()));

        Assert.That(CSharpOperationSemantics.IsBoundFrameworkType(compilation.GetTypeByMetadataName("System.Sample"), "System.Sample", compilation),
            Is.True);
    }

    private static CSharpCompilation Compile(string name, string source, CSharpCompilationOptions options)
    {
        var tree = CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.Preview),
            cancellationToken: TestContext.CurrentContext.CancellationToken);
        return CSharpCompilation.Create(name, [tree], TestMetadataReferences.Platform, options);
    }
}
