using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using NUnit.Framework;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class ListCollectionExpressionInitializerTests
{
    [TestCase("int", "[1, 2, 3]", "")]
    [TestCase("string", "[\"a\", \"b\"]", "")]
    [TestCase("string", "[Other.Value]", "public static class Other { public const string Value = \"a\"; static Other() { throw new System.Exception(); } }")]
    [TestCase("bool", "[true, false]", "")]
    [TestCase("char", "['a', 'b']", "")]
    [TestCase("Shade", "[Shade.Red, Shade.Dark]", "public enum Shade { Red, Dark }")]
    [TestCase("object", "[1, \"a\"]", "")]
    [TestCase("System.Type", "[typeof(int), typeof(string)]", "")]
    public void FrameworkListsWithProvenElementsAreFresh(string element, string expression, string additionalSource)
    {
        ArgumentNullException.ThrowIfNull(element);
        ArgumentNullException.ThrowIfNull(expression);
        ArgumentNullException.ThrowIfNull(additionalSource);

        var source =
            additionalSource
            + " public static class Subject { private static readonly System.Collections.Generic.List<" + element + "> Values = "
            + expression
            + "; }";

        Assert.That(Classify(source), Is.EqualTo(InitializationEffect.FreshValues));
    }

    [TestCase("string", "[System.Environment.MachineName]", "")]
    [TestCase("string", "[.. Other.Values()]", "public static class Other { public static string[] Values() => throw new System.Exception(); }")]
    [TestCase("string", "[Other.Value]", "public static class Other { public static string Value => throw new System.Exception(); }")]
    [TestCase(
        "string",
        "[new Evil()]",
        "public readonly struct Evil { public static implicit operator string(Evil value) { throw new System.Exception(); } }"
    )]
    [TestCase("int", "[Other.Read()]", "public static class Other { private static int Count; public static int Read() => ++Count; }")]
    [TestCase(
        "System.Type",
        "[typeof(Packed)]",
        "[System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Explicit)] "
            + "public struct Packed { [System.Runtime.InteropServices.FieldOffset(0)] public int Value; }"
    )]
    [TestCase(
        "Packed",
        "[default]",
        "[System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Explicit)] "
            + "public struct Packed { [System.Runtime.InteropServices.FieldOffset(0)] public int Value; }"
    )]
    public void NonliteralEffectfulOrUnloadableElementsRemainEffectful(string element, string expression, string additionalSource)
    {
        ArgumentNullException.ThrowIfNull(element);
        ArgumentNullException.ThrowIfNull(expression);
        ArgumentNullException.ThrowIfNull(additionalSource);

        var source =
            additionalSource
            + " public static class Subject { private static readonly System.Collections.Generic.List<" + element + "> Values = "
            + expression
            + "; }";

        Assert.That(Classify(source), Is.EqualTo(InitializationEffect.Effectful));
    }

    [Test]
    public void AliasedFrameworkListLookalikeRemainsEffectful()
    {
        var token = TestContext.CurrentContext.CancellationToken;
        var fake = CSharpCompilation.Create(
            "Fake",
            [
                CSharpSyntaxTree.ParseText(
                    """
                    namespace System.Collections.Generic
                    {
                        public class List<T> : IEnumerable<T>
                        {
                            public List() { throw new System.Exception(); }
                            public void Add(T value) { throw new System.Exception(); }
                            public IEnumerator<T> GetEnumerator() => throw new System.Exception();
                            System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
                        }
                    }
                    """,
                    cancellationToken: token
                ),
            ],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        var reference = fake.ToMetadataReference(aliases: ["Fake"]);
        const string source =
            "extern alias Fake; public static class Subject { "
            + "private static readonly Fake::System.Collections.Generic.List<string> Values = [\"a\"]; }";

        Assert.That(Classify(source, reference), Is.EqualTo(InitializationEffect.Effectful));
    }

    private static InitializationEffect Classify(string source, MetadataReference? extra = null)
    {
        var token = TestContext.CurrentContext.CancellationToken;
        var compilation = CSharpCompilation.Create(
            "list-collection-expression-initializer",
            [CSharpSyntaxTree.ParseText(source, cancellationToken: token)],
            extra == null ? TestMetadataReferences.Platform : TestMetadataReferences.Platform.Add(extra),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        var errors = compilation
            .GetDiagnostics(token)
            .Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .ToArray();
        Assert.That(errors, Is.Empty, string.Join(Environment.NewLine, errors.Select(static diagnostic => diagnostic.ToString())));
        return TypeInitialization.Classify(compilation, compilation.GetTypeByMetadataName("Subject")!, token);
    }
}
