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

    [TestCase(false, 0, "Comparer")]
    [TestCase(true, 0, "Comparer")]
    [TestCase(false, 255, "Comparer")]
    [TestCase(false, 0, "IComparer")]
    [TestCase(true, 0, "IComparer")]
    public async Task PureComparisonClausesRetainReceiverAndDepthSafety(bool isNull, int depth, string view)
    {
        var tree = CSharpSyntaxTree.ParseText(
            "public static class Probe { public static int Target(System.Collections.Generic." + view
                + "<int> comparer, int x, int y) => comparer.Compare(x, y); }"
        );
        var compilation = CSharpCompilation.Create(
            "NullableComparerClause",
            [tree],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );

        CompilationAssert.NoErrors(compilation);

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

        CompilationAssert.NoErrors(compilation);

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

    [TestCase("System.Collections.Generic.Comparer<int> seed = null; var c = seed ?? System.Collections.Generic.Comparer<int>.Default;", true, false)]
    [TestCase("System.Collections.Generic.Comparer<int> c; c = (System.Collections.Generic.Comparer<int>)null ?? System.Collections.Generic.Comparer<int>.Default;", true, true)]
    [TestCase("var c = choose ? System.Collections.Generic.Comparer<int>.Default : System.Collections.Generic.Comparer<int>.Default;", true, true)]
    [TestCase("System.Collections.Generic.Comparer<int> c; c = choose ? System.Collections.Generic.Comparer<int>.Default : System.Collections.Generic.Comparer<int>.Default;", true, true)]
    [TestCase("var c = choose ? System.Collections.Generic.Comparer<int>.Default : null;", true, false)]
    [TestCase("System.Collections.Generic.Comparer<int> seed = null; var c = seed ?? (System.Collections.Generic.Comparer<int>)null;", true, false)]
    [TestCase("var c = choose ? System.Collections.Generic.Comparer<int>.Default : System.Collections.Generic.Comparer<int>.Create((a, b) => 42);", false, false)]
    [TestCase("System.Collections.Generic.Comparer<int> seed = null; var c = seed ?? System.Collections.Generic.Comparer<int>.Create((a, b) => 42);", false, false)]
    public async Task CombinatorComparerOriginsPreserveNonNullAndRejectCustomBranches(string setup, bool expectedKnown, bool expectedNonNull)
    {
        var tree = CSharpSyntaxTree.ParseText(
            "public static class Probe { public static int Target(bool choose, int x, int y) { "
                + setup
                + " return c.Compare(x, y); } }"
        );
        var compilation = CSharpCompilation.Create(
            "CombinatorComparerOrigins",
            [tree],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        CompilationAssert.NoErrors(compilation);
        var model = compilation.GetSemanticModel(tree);
        var syntax = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single();
        var context = new TotalLoweringContext(new IrFactory(), model.GetDeclaredSymbol(syntax)!);
        var graph = Microsoft.CodeAnalysis.FlowAnalysis.ControlFlowGraph.Create(syntax, model)!;
        context.TrackDefaultComparers(graph);
        var invocation = graph.Blocks
            .SelectMany(static block => block.Operations.Concat(block.BranchValue == null ? [] : ImmutableArray.Create(block.BranchValue)))
            .SelectMany(static op => op.DescendantsAndSelf())
            .OfType<IInvocationOperation>()
            .Last(static inv => inv.TargetMethod.Name == "Compare");
        Assert.That(context.IsNullableDefaultIntegerComparer(invocation.Instance!), Is.EqualTo(expectedKnown));
        Assert.That(context.IsDefaultIntegerComparer(invocation.Instance!), Is.EqualTo(expectedNonNull));
    }

    [Test]
    public async Task NullableParameterCoalesceAssignDoesNotUpgradeEntryReadToNonNull()
    {
        var tree = CSharpSyntaxTree.ParseText(
            "public static class Probe { public static int Target(System.Collections.Generic.Comparer<int> comparer, int x, int y) { "
                + "var before = comparer; comparer ??= System.Collections.Generic.Comparer<int>.Default; return before.Compare(x, y); } }"
        );
        var compilation = CSharpCompilation.Create(
            "NullableParamCoalesceAssign",
            [tree],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        CompilationAssert.NoErrors(compilation);
        var model = compilation.GetSemanticModel(tree);
        var syntax = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single();
        var context = new TotalLoweringContext(new IrFactory(), model.GetDeclaredSymbol(syntax)!);
        context.SpecializeNullableDefaultComparerParameter(context.Parameters[0].Parameter);
        var graph = Microsoft.CodeAnalysis.FlowAnalysis.ControlFlowGraph.Create(syntax, model)!;
        context.TrackDefaultComparers(graph);
        var invocation = graph.Blocks
            .SelectMany(static block => block.Operations.Concat(block.BranchValue == null ? [] : ImmutableArray.Create(block.BranchValue)))
            .SelectMany(static op => op.DescendantsAndSelf())
            .OfType<IInvocationOperation>()
            .Single(static inv => inv.TargetMethod.Name == "Compare");
        Assert.That(context.IsNullableDefaultIntegerComparer(invocation.Instance!), Is.True);
        Assert.That(context.IsDefaultIntegerComparer(invocation.Instance!), Is.False);
    }

    [TestCase("System.Collections.Generic.IList<int> alias; alias = choose ? values : other;", true)]
    [TestCase("System.Collections.Generic.IList<int> alias; alias = values ?? other;", true)]
    [TestCase("System.Collections.Generic.IList<int> a = values; System.Collections.Generic.IList<int> b = other; System.Collections.Generic.IList<int> alias; alias = choose ? a : b;", true)]
    [TestCase("System.Collections.Generic.IList<int> a = values; System.Collections.Generic.IList<int> b = other; System.Collections.Generic.IList<int> alias; alias = a ?? b;", true)]
    [TestCase("System.Collections.Generic.IList<int> alias; alias = choose ? values : unknown;", false)]
    [TestCase("System.Collections.Generic.IList<int> alias; alias = values ?? unknown;", false)]
    [TestCase("System.Collections.Generic.IList<int> a = values; System.Collections.Generic.IList<int> alias; alias = choose ? a : unknown;", false)]
    [TestCase("System.Collections.Generic.IList<int> a = values; System.Collections.Generic.IList<int> alias; alias = a ?? unknown;", false)]
    public async Task CombinatorArrayAssignmentsTrackMatchingArraysAndRejectUnknownBranches(string setup, bool expected)
    {
        var tree = CSharpSyntaxTree.ParseText(
            "public static class Probe { public static int Target(int[] values, int[] other, System.Collections.Generic.IList<int> unknown, bool choose) { "
                + setup
                + " return alias.Count; } }"
        );
        var compilation = CSharpCompilation.Create(
            "CombinatorArrayAssignments",
            [tree],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        CompilationAssert.NoErrors(compilation);
        var model = compilation.GetSemanticModel(tree);
        var syntax = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single();
        var context = new TotalLoweringContext(new IrFactory(), model.GetDeclaredSymbol(syntax)!);
        var graph = Microsoft.CodeAnalysis.FlowAnalysis.ControlFlowGraph.Create(syntax, model)!;
        context.TrackArrayReceivers(graph);
        var property = graph.Blocks
            .SelectMany(static block => block.Operations.Concat(block.BranchValue == null ? [] : ImmutableArray.Create(block.BranchValue)))
            .SelectMany(static op => op.DescendantsAndSelf())
            .OfType<IPropertyReferenceOperation>()
            .Single(static prop => prop.Property.Name == "Count");
        Assert.That(context.ConcreteArray(property.Instance!) != null, Is.EqualTo(expected));
        if (expected)
        {
            var lowered = RoslynProgramLowering.LowerCandidate(graph, new TotalLoweringContext(new IrFactory(), model.GetDeclaredSymbol(syntax)!));
            Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention + "; " + setup);
            var idxTree = CSharpSyntaxTree.ParseText(
                "public static class Probe { public static int Target(int[] values, int[] other, System.Collections.Generic.IList<int> unknown, bool choose) { "
                    + setup
                    + " return alias[0]; } }"
            );
            var idxComp = CSharpCompilation.Create("CombinatorArrayIdx", [idxTree], TestMetadataReferences.Platform, new(OutputKind.DynamicallyLinkedLibrary));
            var idxModel = idxComp.GetSemanticModel(idxTree);
            var idxSyntax = (await idxTree.GetRootAsync(TestContext.CurrentContext.CancellationToken)).DescendantNodes().OfType<MethodDeclarationSyntax>().Single();
            var idxLowered = RoslynProgramLowering.LowerCandidate(
                Microsoft.CodeAnalysis.FlowAnalysis.ControlFlowGraph.Create(idxSyntax, idxModel)!,
                new TotalLoweringContext(new IrFactory(), idxModel.GetDeclaredSymbol(idxSyntax)!),
                static _ => true,
                null,
                default,
                opaqueCalls: true,
                pinElementReads: true);
            Assert.That(idxLowered.IsExact, Is.True, idxLowered.Classification.Abstention + "; idx; " + setup);
        }
    }
}
