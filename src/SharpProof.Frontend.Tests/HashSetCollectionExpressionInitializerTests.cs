using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using NUnit.Framework;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class HashSetCollectionExpressionInitializerTests
{
    [TestCase("[\"a\"]")]
    [TestCase("[\"a\", \"b\", \"a\"]")]
    public void LiteralFrameworkStringSetIsFresh(string expression)
    {
        ArgumentNullException.ThrowIfNull(expression);

        var source =
            "public static class Subject { private static readonly System.Collections.Generic.HashSet<string> Values = "
            + expression
            + "; }";

        Assert.That(Classify(source), Is.EqualTo(InitializationEffect.FreshValues));
    }

    [TestCase("[System.Environment.MachineName]", "")]
    [TestCase("[.. Other.Values()]", "public static class Other { public static string[] Values() => throw new System.Exception(); }")]
    [TestCase("[null!]", "")]
    [TestCase("[Other.Value]", "public static class Other { public const string Value = \"a\"; }")]
    [TestCase(
        "[new Evil()]",
        "public readonly struct Evil { public static implicit operator string(Evil value) { throw new System.Exception(); } }"
    )]
    public void NonliteralOrEffectfulValuesRemainRefused(string expression, string additionalSource)
    {
        ArgumentNullException.ThrowIfNull(expression);
        ArgumentNullException.ThrowIfNull(additionalSource);

        var source =
            additionalSource
            + " public static class Subject { private static readonly System.Collections.Generic.HashSet<string> Values = "
            + expression
            + "; }";

        Assert.That(Classify(source), Is.EqualTo(InitializationEffect.Effectful));
    }

    [Test]
    public void UserCollectionConstructorRemainsRefused()
    {
        const string source =
            "public class UserSet : System.Collections.Generic.List<string> { public UserSet() { throw new System.Exception(); } } "
            + "public static class Subject { private static readonly UserSet Values = [\"a\"]; }";

        Assert.That(Classify(source), Is.EqualTo(InitializationEffect.Effectful));
    }

    [Test]
    public void OtherSetElementTypesRemainRefused()
    {
        const string source =
            "public static class Subject { private static readonly System.Collections.Generic.HashSet<int> Values = [1]; }";

        Assert.That(Classify(source), Is.EqualTo(InitializationEffect.Effectful));
    }

    [Test]
    public void LiteralElementsRespectTheInitializerWorkBudget()
    {
        var elements = string.Join(", ", Enumerable.Repeat("\"a\"", 5000));
        var source =
            "public static class Subject { private static readonly System.Collections.Generic.HashSet<string> Values = ["
            + elements
            + "]; }";

        Assert.That(Classify(source), Is.EqualTo(InitializationEffect.Effectful));
    }

    [Test]
    public void UserCollectionBuilderRemainsRefused()
    {
        const string source = """
            [System.Runtime.CompilerServices.CollectionBuilder(typeof(Builder), nameof(Builder.Create))]
            public sealed class Bag : System.Collections.Generic.IEnumerable<string>
            {
                public System.Collections.Generic.IEnumerator<string> GetEnumerator() => throw new System.Exception();
                System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
            }
            public static class Builder
            {
                public static Bag Create(System.ReadOnlySpan<string> values) => throw new System.Exception();
            }
            public static class Subject { private static readonly Bag Values = ["a"]; }
            """;

        Assert.That(Classify(source), Is.EqualTo(InitializationEffect.Effectful));
    }

    [Test]
    public void AliasedFrameworkLookalikeRemainsRefused()
    {
        var token = TestContext.CurrentContext.CancellationToken;
        var fake = CSharpCompilation.Create(
            "Fake",
            [
                CSharpSyntaxTree.ParseText(
                    """
                    namespace System.Collections.Generic
                    {
                        public class HashSet<T> : IEnumerable<T>
                        {
                            public HashSet() { throw new System.Exception(); }
                            public void Add(T value) { throw new System.Exception(); }
                            public int EnsureCapacity(int capacity) => throw new System.Exception();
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
            + "private static readonly Fake::System.Collections.Generic.HashSet<string> Values = [\"a\"]; }";

        Assert.That(Classify(source, reference), Is.EqualTo(InitializationEffect.Effectful));
    }

    private static InitializationEffect Classify(string source, MetadataReference? extra = null)
    {
        var token = TestContext.CurrentContext.CancellationToken;
        var compilation = CSharpCompilation.Create(
            "initializer",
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
