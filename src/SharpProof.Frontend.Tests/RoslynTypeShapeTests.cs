using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using NUnit.Framework;

namespace SharpProof.Frontend.Test;

// The shape and display of a type are computed once per symbol and shared by every method that maps it.
[TestFixture]
public sealed class RoslynTypeShapeTests
{
    [Test]
    public void SealedClassIsClosedSealedAndKeepsItsChainFromTheTypeUp()
    {
        var compilation = Compile("public class A { } public class B : A { } public sealed class C : B { }");
        var shape = RoslynTypeShape.Of(compilation.GetTypeByMetadataName("C")!);

        Assert.That(shape.ClosedSealed, Is.True);
        Assert.That(string.Join(",", shape.Chain.Select(static symbol => symbol.Name)), Is.EqualTo("C,B,A"));
    }

    [Test]
    public void OpenClassIsClosedWithoutBeingSealed()
    {
        var shape = RoslynTypeShape.Of(Compile("public class A { }").GetTypeByMetadataName("A")!);

        Assert.That(shape.ClosedSealed, Is.False);
        Assert.That(shape.Chain.Select(static symbol => symbol.Name).Single(), Is.EqualTo("A"));
    }

    [Test]
    public void TypeThatIsNotAClosedClassHasNoChain()
    {
        var compilation = Compile("public interface I { } public sealed class G<T> { } public struct S { }");
        var unbound = compilation.GetTypeByMetadataName("G`1")!;
        foreach (
            var type in new ITypeSymbol[]
            {
                compilation.GetTypeByMetadataName("I")!,
                compilation.GetTypeByMetadataName("S")!,
                unbound.ConstructUnboundGenericType(),
            }
        )
        {
            var shape = RoslynTypeShape.Of(type);
            Assert.That(shape.ClosedSealed, Is.False, type.ToDisplayString());
            Assert.That(shape.Chain, Is.Empty, type.ToDisplayString());
        }
    }

    [Test]
    public void ChainOfSixtyFiveClassesIsRefused()
    {
        var source =
            "public class C0 { }"
            + string.Concat(Enumerable.Range(1, 64).Select(static index => $" public class C{index} : C{index - 1} {{ }}"));
        var compilation = Compile(source);

        Assert.That(RoslynTypeShape.Of(compilation.GetTypeByMetadataName("C64")!).Chain, Is.Empty);
        Assert.That(RoslynTypeShape.Of(compilation.GetTypeByMetadataName("C63")!).Chain, Has.Length.EqualTo(64));
    }

    [Test]
    public void ShapeAndDisplayAreSharedPerSymbol()
    {
        var type = Compile("public sealed class C { }").GetTypeByMetadataName("C")!;

        Assert.That(RoslynTypeShape.Of(type), Is.SameAs(RoslynTypeShape.Of(type)));

        var display = CompilerIdentityBridge.CreateTypeDisplay(type);

        Assert.That(CompilerIdentityBridge.CreateTypeDisplay(type), Is.SameAs(display));
        Assert.That(display, Does.EndWith("::C"));
        Assert.That(CompilerIdentityBridge.CreateTypeDisplay(null), Is.EqualTo("<no-type>"));
    }

    [Test]
    public void NullTypeIsRefused()
    {
        Assert.Throws<ArgumentNullException>((System.Action)(() => RoslynTypeShape.Of(null!)));
    }

    private static CSharpCompilation Compile(string source)
    {
        return CSharpCompilation.Create(
            "RoslynTypeShape",
            [CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.CSharp12))],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
    }
}
