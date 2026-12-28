using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
using NUnit.Framework;
using SharpProof.Frontend.Host;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class NullableComparerDomainTests
{
    [Test]
    public void ReusedGraphKeepsTheCallersComparerFactsSeparate()
    {
        using var subject = TypedProgramSubject.Create(
            "int Target(System.Collections.Generic.Comparer<int> c) { var copy = c; return copy.Compare(1, 2); }"
        );
        var graph = subject.Graph;
        var receiver = graph.Blocks.Select(static block => block.BranchValue).OfType<IInvocationOperation>().Single().Instance!;
        foreach (var known in new[] { false, true, false })
        {
            var context = new TotalLoweringContext(new IrFactory(), subject.Context.Target);
            if (known)
            {
                context.SpecializeDefaultComparerParameter(context.Parameters[0].Parameter);
            }
            context.TrackDefaultComparers(graph);
            Assert.That(context.IsDefaultIntegerComparer(receiver), Is.EqualTo(known));
        }
    }

    [TestCase(false, 0)]
    [TestCase(true, 0)]
    [TestCase(false, 255)]
    public async Task PureComparisonClausesRetainReceiverAndDepthSafety(bool isNull, int depth)
    {
        var tree = CSharpSyntaxTree.ParseText(
            "public static class Probe { public static int Target(System.Collections.Generic.Comparer<int> comparer, int x, int y) => comparer.Compare(x, y); }"
        );
        var compilation = CSharpCompilation.Create(
            "NullableComparerClause",
            [tree],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );

        Assert.That(compilation.GetDiagnostics().Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error), Is.Empty);

        var model = compilation.GetSemanticModel(tree);
        var syntax = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single();
        var factory = new IrFactory();
        var context = new TotalLoweringContext(factory, model.GetDeclaredSymbol(syntax)!);
        context.SpecializeNullableDefaultComparerParameter(context.Parameters[0].Parameter);
        context.TrackDefaultComparers(Microsoft.CodeAnalysis.FlowAnalysis.ControlFlowGraph.Create(syntax, model)!);
        var lowered = new RoslynTotalExpressionLowerer(context).LowerClause(
            (IInvocationOperation)model.GetOperation(syntax.ExpressionBody!.Expression)!,
            TotalParameterState.Current,
            depth
        );
        if (depth != 0)
        {
            Assert.That(lowered.Classification.IsExact, Is.False);
            return;
        }

        Assert.That(lowered.Classification.IsExact, Is.True);

        var type = factory.GetVariableInfo(context.Parameters[0].Current).Type;
        var inputBuilder = ImmutableDictionary.CreateBuilder<ScopedIrId<IrVariableTag>, IrValue>();
        inputBuilder[context.Parameters[0].Current] = isNull
            ? factory.CreateNullValue(type)
            : factory.CreateReferenceValue(type, Comparer<int>.Default);
        inputBuilder[context.Parameters[1].Current] = factory.CreateIntegerValue(1);
        inputBuilder[context.Parameters[2].Current] = factory.CreateIntegerValue(2);
        var inputs = inputBuilder.ToImmutable();
        var interpreter = new IrInterpreter(factory);
        var safe = interpreter.Evaluate(lowered.SafeCondition, inputs);

        Assert.That(safe.Status, Is.EqualTo(IrEvaluationStatus.Value));
        Assert.That(safe.Value!.Boolean, Is.EqualTo(!isNull));
        if (!isNull)
        {
            Assert.That(interpreter.Evaluate(lowered.Value, inputs).Value!.Integer, Is.EqualTo(Comparer<int>.Default.Compare(1, 2)));
        }
    }

    [TestCase(false, "var before = value; value = new int[1];")]
    [TestCase(true, "var before = value; value = System.Collections.Generic.Comparer<int>.Default;")]
    [TestCase(false, "System.Collections.Generic.IList<int> before = new int[1]; (value == null ? ref before : ref before) = value;")]
    [TestCase(true, "var before = System.Collections.Generic.Comparer<int>.Default; (value == null ? ref before : ref before) = value;")]
    public async Task ReceiverDefinitionsMustIncludeUnknownParameterEntryValues(bool comparer, string definitions)
    {
        ArgumentNullException.ThrowIfNull(definitions);

        var source = comparer
            ? "public static class Probe { public static int Target(System.Collections.Generic.Comparer<int> value) { "
                + definitions
                + " return before.Compare(1, 2); } }"
            : "public static class Probe { public static int Target(System.Collections.Generic.IList<int> value) { "
                + definitions
                + " return before.Count; } }";
        var tree = CSharpSyntaxTree.ParseText(source);
        var compilation = CSharpCompilation.Create(
            "ReceiverEntryOwnership",
            [tree],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );

        Assert.That(compilation.GetDiagnostics().Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error), Is.Empty);

        var model = compilation.GetSemanticModel(tree);
        var syntax = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single();
        var context = new TotalLoweringContext(new IrFactory(), model.GetDeclaredSymbol(syntax)!);
        var graph = Microsoft.CodeAnalysis.FlowAnalysis.ControlFlowGraph.Create(syntax, model)!;
        context.TrackArrayReceivers(graph);
        context.TrackDefaultComparers(graph);
        if (comparer)
        {
            var invocation = (IInvocationOperation)
                model.GetOperation(syntax.Body!.Statements.OfType<ReturnStatementSyntax>().Single().Expression!)!;
            Assert.That(context.IsDefaultIntegerComparison(invocation), Is.False);
        }
        else
        {
            var property = (IPropertyReferenceOperation)
                model.GetOperation(syntax.Body!.Statements.OfType<ReturnStatementSyntax>().Single().Expression!)!;
            Assert.That(context.ConcreteArray(property.Instance!), Is.Null);
        }
    }
}
