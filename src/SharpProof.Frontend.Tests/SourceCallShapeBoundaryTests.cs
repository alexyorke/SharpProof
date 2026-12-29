using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using NUnit.Framework;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class SourceCallShapeBoundaryTests
{
    private const string Types = "public sealed class V { public static V operator +(V left, V right) => left; }";

    [TestCase("int Target(int x) { var r = new V() + Make((int)(double?)x); return 0; } static V Make(int i) => new V();")]
    [TestCase(
        "int Target(int x) { try { Fire(); } catch (System.Exception) when (x > 0) { return 1; } return 0; } "
            + "static async System.Threading.Tasks.Task Fire() { }"
    )]
    public void TheCallIsNotExpanded(string members)
    {
        using var subject = TypedProgramSubject.Create(members, Types);

        Assert.That(subject.LowerSourceCalls().IsExact, Is.False);
    }

    [TestCase(false, true)]
    [TestCase(true, false)]
    public void AReferencedDelegateNeedsTheRuntimeConstructor(bool damaged, bool safe)
    {
        var library = Compile("Handlers", "public delegate void Handler();", TestMetadataReferences.Platform);
        using var image = new System.IO.MemoryStream();

        Assert.That(library.Emit(image, cancellationToken: TestContext.CurrentContext.CancellationToken).Success, Is.True);

        var bytes = image.ToArray();
        var at = bytes.AsSpan().IndexOf(new byte[] { 0x20, 0x02, 0x01, 0x1C, 0x18 });

        Assert.That(at, Is.GreaterThanOrEqualTo(0));
        if (damaged)
        {
            bytes[at + 4] = 0x1C;
        }
        var consumer = Compile(
            "Consumer",
            "public class C { }",
            TestMetadataReferences.Platform.Append(MetadataReference.CreateFromImage(bytes))
        );

        Assert.That(
            DelegateConstructionPolicy.HasSafeConstruction(
                consumer.GetTypeByMetadataName("Handler")!,
                TestContext.CurrentContext.CancellationToken
            ),
            Is.EqualTo(safe)
        );
    }

    [Test]
    public void ADelegateWhoseMetadataCannotBeReadIsNotSafeToConstruct()
    {
        using var image = new System.IO.MemoryStream();

        Assert.That(
            Compile("Handlers", "public delegate void Handler();", TestMetadataReferences.Platform)
                .Emit(image, cancellationToken: TestContext.CurrentContext.CancellationToken)
                .Success,
            Is.True
        );

        var metadata = AssemblyMetadata.CreateFromImage(image.ToArray());
        var consumer = Compile("Consumer", "public class C { }", TestMetadataReferences.Platform.Append(metadata.GetReference()));
        var handler = consumer.GetTypeByMetadataName("Handler")!;

        Assert.That(handler.BaseType!.SpecialType, Is.EqualTo(SpecialType.System_MulticastDelegate));
        Assert.That(handler.MetadataToken, Is.Not.Zero);

        metadata.Dispose();

        Assert.That(DelegateConstructionPolicy.HasSafeConstruction(handler, TestContext.CurrentContext.CancellationToken), Is.False);
    }

    private static CSharpCompilation Compile(
        string name,
        string source,
        System.Collections.Generic.IEnumerable<MetadataReference> references
    )
    {
        var tree = CSharpSyntaxTree.ParseText(source, cancellationToken: TestContext.CurrentContext.CancellationToken);
        return CSharpCompilation.Create(name, [tree], references, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
    }
}
