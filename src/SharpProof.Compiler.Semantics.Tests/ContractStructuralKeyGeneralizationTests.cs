using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using NUnit.Framework;

namespace SharpProof.Compiler.Semantics.Test;

[TestFixture]
public sealed class ContractStructuralKeyGeneralizationTests
{
    [Test]
    public void OutVariableRenameDoesNotChangeTheStructuralKey()
    {
        var first = KeyFor("""
            using SharpProof.Attributes;
            public static class Fixture {
                public static void A(string s) { Contract.Requires(int.TryParse(s, out var v) && v > 0); }
            }
            """);
        var second = KeyFor("""
            using SharpProof.Attributes;
            public static class Fixture {
                public static void A(string s) { Contract.Requires(int.TryParse(s, out var value) && value > 0); }
            }
            """);

        Assert.That(second, Is.EqualTo(first));
    }

    [Test]
    public void PatternVariableRenameDoesNotChangeTheStructuralKey()
    {
        var first = KeyFor("""
            using SharpProof.Attributes;
            public static class Fixture {
                public static void A(object? o) { Contract.Requires(o is int v && v > 0); }
            }
            """);
        var second = KeyFor("""
            using SharpProof.Attributes;
            public static class Fixture {
                public static void A(object? o) { Contract.Requires(o is int value && value > 0); }
            }
            """);

        Assert.That(second, Is.EqualTo(first));
    }

    [Test]
    public void DifferentOutVariableBoundsStillDiffer()
    {
        var first = KeyFor("""
            using SharpProof.Attributes;
            public static class Fixture {
                public static void A(string s) { Contract.Requires(int.TryParse(s, out var v) && v > 0); }
            }
            """);
        var second = KeyFor("""
            using SharpProof.Attributes;
            public static class Fixture {
                public static void A(string s) { Contract.Requires(int.TryParse(s, out var v) && v > 5); }
            }
            """);

        Assert.That(second, Is.Not.EqualTo(first));
    }

    private static string KeyFor(string source)
    {
        ArgumentNullException.ThrowIfNull(source);
        var compilation = TestCompilation.Create("StructuralKeyProbe", source);
        var tree = compilation.SyntaxTrees.Single();
        var model = compilation.GetSemanticModel(tree);
        var declaration = tree.GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>()
            .Single(method => method.Identifier.ValueText == "A");
        var condition = declaration.DescendantNodes().OfType<InvocationExpressionSyntax>()
            .Single(invocation => invocation.Expression.ToString().Contains("Requires", StringComparison.Ordinal));
        var operation = model.GetOperation(condition.ArgumentList.Arguments[0].Expression)!;
        return ContractStructuralKey.Create(operation, null, null);
    }
}
