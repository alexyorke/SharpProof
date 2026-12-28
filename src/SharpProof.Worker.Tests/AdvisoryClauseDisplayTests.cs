using System.IO;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using NUnit.Framework;
using SharpProof.Analyzer;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class AdvisoryClauseDisplayTests
{
    private const string Source = """
        #nullable enable
        using System;
        using System.Diagnostics.CodeAnalysis;
        public static class Fixture {
            public static string Echo([NotNull()] string? value) {
                ArgumentNullException.ThrowIfNull(value);
                return value;
            }
            private static void Need(bool condition) { }
            public static void Target(int value) {
                Need(condition:
                    value
                    >
                    0);
            }
        }
        """;

    [TestCase(false)]
    [TestCase(true)]
    public void MissingSourceLocationHasUnknownDisplay(bool useNone)
    {
        Assert.That(AdvisoryClauseDisplay.Text(useNone ? Location.None : null), Is.EqualTo("<unknown>"));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task ActualParameterAttributeAndListNameTheParameter(bool useList)
    {
        var root = await EmittedRootAsync();
        var parameter = root.DescendantNodes()
            .OfType<ParameterSyntax>()
            .Single(static node => node.Identifier.ValueText == "value" && node.AttributeLists.Count == 1);
        var list = parameter.AttributeLists.Single();
        var location = useList ? list.GetLocation() : list.Attributes.Single().GetLocation();

        Assert.That(AdvisoryClauseDisplay.Text(location), Is.EqualTo("[NotNull()] value"));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task ActualInvocationAndNamedArgumentDisplayTheSameCondition(bool useArgument)
    {
        var root = await EmittedRootAsync();
        var invocation = root.DescendantNodes()
            .OfType<InvocationExpressionSyntax>()
            .Single(static node => node.Expression is IdentifierNameSyntax { Identifier.ValueText: "Need" });
        var location = useArgument ? invocation.ArgumentList.Arguments.Single().GetLocation() : invocation.GetLocation();

        Assert.That(AdvisoryClauseDisplay.Text(location), Is.EqualTo("value > 0"));
    }

    [Test]
    public async Task ActualOtherSyntaxKeepsItsText()
    {
        var root = await EmittedRootAsync();
        var expression = root.DescendantNodes().OfType<ReturnStatementSyntax>().Single().Expression!;

        Assert.That(AdvisoryClauseDisplay.Text(expression.GetLocation()), Is.EqualTo("value"));
    }

    private static async Task<SyntaxNode> EmittedRootAsync()
    {
        var compilation = TestCompilation.Create("Pr275AdvisoryClauseDisplay", Source, includeSharpProofReference: false);
        TestCompilation.AssertNoErrors(compilation);
        using var stream = new MemoryStream();
        var emitted = compilation.Emit(stream);
        Assert.That(emitted.Diagnostics.Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error), Is.Empty);
        Assert.That(emitted.Success, Is.True);
        return await compilation.SyntaxTrees.Single().GetRootAsync(TestContext.CurrentContext.CancellationToken);
    }
}
