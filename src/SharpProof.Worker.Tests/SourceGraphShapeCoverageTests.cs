using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using NUnit.Framework;
using SharpProof.Frontend;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class SourceGraphShapeCoverageTests
{
    [TestCase("static int Local(int value) { return value; }", true)]
    [TestCase("int Local(int value) { return value + input; }", false)]
    [TestCase("int Peer(int value) { return input + value; } int Local(int value) { return Peer(value); }", false)]
    [TestCase("static int Peer(int value) { return value; } static int Local(int value) { return Peer(value); }", true)]
    [TestCase("static int Local(int value) { static int Nested(int other) { return other; } return Nested(value); }", true)]
    [TestCase("static int Local(int value) { int Nested() { return value; } return Nested(); }", true)]
    [TestCase("static int Local(int value) { int Read() => value; int Twice() => Read() + Read(); return Twice(); }", true)]
    [TestCase("int Local(int value) { int Nested() => value + input; return Nested(); }", false)]
    [TestCase("int Peer(int z) => z + input; int Local(int value) { int Nested() => Peer(value); return Nested(); }", false)]
    public async Task LocalFunctionGraphsRequireAnIndependentParameterOnlyBody(string declarations, bool admitted)
    {
        ArgumentNullException.ThrowIfNull(declarations);

        var compilation = TestCompilation.Create(
            "Pr275LocalGraph",
            "internal static class Subject { internal static int Target(int input) { " + declarations + " return Local(input); } }"
        );
        var tree = compilation.SyntaxTrees.Single();
        var model = compilation.GetSemanticModel(tree);
        var local = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<LocalFunctionStatementSyntax>()
            .Single(node => node.Identifier.Text == "Local");
        var method = (IMethodSymbol)model.GetDeclaredSymbol(local)!;

        var graph = SourceBodyGraphs.CreateGraph(local, method, model, default);

        Assert.That(graph != null, Is.EqualTo(admitted));
        if (graph != null)
        {
            Assert.That(local.Span.Contains(graph.OriginalOperation.Syntax.Span), Is.True);
            Assert.That(graph.Blocks, Is.Not.Empty);
        }
    }

    [TestCase("internal Subject(int input) { }", true)]
    [TestCase("private int _value = 5; internal Subject(int input) { _value = input; }", true)]
    [TestCase("internal Subject() { } internal Subject(int input) : this() { }", true)]
    public async Task ConstructorGraphsAdmitMemberInitializersAndDirectDelegation(string declarations, bool admitted)
    {
        ArgumentNullException.ThrowIfNull(declarations);

        var compilation = TestCompilation.Create("Pr275ConstructorGraph", "internal sealed class Subject { " + declarations + " }");
        var method = compilation
            .GetTypeByMetadataName("Subject")!
            .InstanceConstructors.Single(constructor => constructor.Parameters.Length == 1);
        var declaration = await method.DeclaringSyntaxReferences.Single().GetSyntaxAsync(TestContext.CurrentContext.CancellationToken);

        var graph = SourceBodyGraphs.CreateGraph(declaration, method, compilation.GetSemanticModel(declaration.SyntaxTree), default);

        Assert.That(graph != null, Is.EqualTo(admitted));
        if (graph != null)
        {
            Assert.That(graph.Blocks, Is.Not.Empty);
        }
    }
}
