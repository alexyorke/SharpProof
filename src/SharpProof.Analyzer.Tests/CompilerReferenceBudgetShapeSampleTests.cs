using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.Loader;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using NUnit.Framework;
using SharpProof.CompilerArtifact;
using SharpProof.CompilerCollector;

namespace SharpProof.Analyzer.Test;

[TestFixture]
[Parallelizable(ParallelScope.Children)]
public sealed class CompilerReferenceBudgetShapeSampleTests
{
    private readonly ConcurrentDictionary<(string Shape, int Index, int StatementCount), Lazy<LeafArtifact>> _leafCache = new();

    private sealed record TreeMetrics(int NodeCount, int EmptyStatementCount, int MaxDepth, bool HasChildNodes);

    private sealed record LeafArtifact(
        CSharpCompilation Compilation,
        CompilationReference Reference,
        TreeMetrics Metrics,
        ImmutableArray<byte> Image
    );

    private LeafArtifact GetOrCreateLeaf(string shape, int index, int statementCount)
    {
        return _leafCache
            .GetOrAdd(
                (shape, index, statementCount),
                static key => new Lazy<LeafArtifact>(() => CreateLeaf(key.Shape, key.Index, key.StatementCount), LazyThreadSafetyMode.ExecutionAndPublication)
            )
            .Value;
    }

    private static LeafArtifact CreateLeaf(string shape, int index, int statementCount)
    {
        var number = index.ToString(CultureInfo.InvariantCulture);
        var source =
            statementCount == 0
                ? string.Empty
                : "public static class BudgetLeaf"
                    + number
                    + " { public static void Touch() { "
                    + new string(';', statementCount)
                    + " } }";
        var compilation = AnalyzerTestHost
            .CreateCompilation(source, [], filePath: "BudgetLeaf" + number + ".cs")
            .WithAssemblyName("BudgetShapeLeaf_" + shape + "_" + statementCount.ToString(CultureInfo.InvariantCulture) + "_" + number)
            .WithReferences(TestMetadataReferences.CoreLibraryOnly);
        CompilationAssert.NoErrors(compilation);
        var metrics = InspectTree(compilation.SyntaxTrees.Single().GetRoot());
        var image = AnalyzerTestHost.EmitImage(compilation);
        return new LeafArtifact(compilation, compilation.ToMetadataReference(), metrics, image);
    }

    private static TreeMetrics InspectTree(SyntaxNode root)
    {
        var stack = new Stack<(SyntaxNode Node, int Depth)>();
        stack.Push((root, 0));
        var nodeCount = 0;
        var emptyStatementCount = 0;
        var maxDepth = 0;
        var hasChildNodes = false;

        while (stack.Count > 0)
        {
            var (node, depth) = stack.Pop();
            nodeCount++;
            if (depth > maxDepth)
            {
                maxDepth = depth;
            }
            if (node is EmptyStatementSyntax)
            {
                emptyStatementCount++;
            }
            var childDepth = depth + 1;
            foreach (var child in node.ChildNodes())
            {
                if (depth == 0)
                {
                    hasChildNodes = true;
                }
                stack.Push((child, childDepth));
            }
        }

        return new TreeMetrics(nodeCount, emptyStatementCount, maxDepth, hasChildNodes);
    }

    [TestCase(8)]
    [TestCase(16)]
    public async Task ActualUnusedCompilationGraphRetainsBudgetHeadroom(int leafCount)
    {
        await MeasureGraphAsync("empty", leafCount, 0);
    }

    [TestCase(512)]
    [TestCase(1024)]
    public async Task ActualFlatMethodGraphRetainsSharedBudgetHeadroom(int statementsPerLeaf)
    {
        await MeasureGraphAsync("flat", 16, statementsPerLeaf);
    }

    [TestCase(4095, false)]
    [TestCase(4096, true)]
    public async Task ActualUnusedCompilationGraphRespectsDistinctCompilationBoundary(int leafCount, bool exceedsBudget)
    {
        await MeasureGraphAsync("empty", leafCount, 0, exceedsBudget);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task ActualFlatMethodGraphRespectsSharedSyntaxReferenceBoundary(bool exceedsBudget)
    {
        await MeasureGraphAsync("flat", 16, 65521, exceedsBudget, sharedSyntaxBoundary: true);
    }

    private async Task MeasureGraphAsync(
        string shape,
        int leafCount,
        int statementsPerLeaf,
        bool exceedsBudget = false,
        bool sharedSyntaxBoundary = false
    )
    {
        ArgumentNullException.ThrowIfNull(shape);
        var totalClock = Stopwatch.StartNew();
        var phaseClock = Stopwatch.StartNew();
        var suffix =
            shape + "_" + leafCount.ToString(CultureInfo.InvariantCulture) + "_" + statementsPerLeaf.ToString(CultureInfo.InvariantCulture);
        if (sharedSyntaxBoundary)
        {
            suffix += exceedsBudget ? "_outside" : "_inside";
        }
        var leafStatementCounts = Enumerable
            .Range(0, leafCount)
            .Select(index => sharedSyntaxBoundary ? 65521 + (index < 7 ? 1 : 0) + (exceedsBudget && index == 0 ? 1 : 0) : statementsPerLeaf)
            .ToImmutableArray();
        var leafArtifacts = Enumerable
            .Range(0, leafCount)
            .Select(index => GetOrCreateLeaf(shape, index, leafStatementCounts[index]))
            .ToImmutableArray();
        var leaves = leafArtifacts.Select(static artifact => artifact.Compilation).ToImmutableArray();
        var references = leafArtifacts.Select(static artifact => artifact.Reference).ToImmutableArray();
        var callerSource =
            statementsPerLeaf == 0
                ? "public static class BudgetRoot { public static int Read() => 7; }"
                : "public static class BudgetRoot { public static int Read() { "
                    + string.Join(
                        " ",
                        Enumerable
                            .Range(0, leafCount)
                            .Select(index => "BudgetLeaf" + index.ToString(CultureInfo.InvariantCulture) + ".Touch();")
                    )
                    + " return 7; } }";
        var caller = AnalyzerTestHost
            .CreateCompilation(callerSource, [], filePath: "BudgetRoot.cs")
            .WithAssemblyName("BudgetShapeRoot_" + suffix)
            .WithReferences(TestMetadataReferences.CoreLibraryOnly.Concat(references));
        var compilations = leaves.Append(caller).ToImmutableArray();
        var creationMilliseconds = phaseClock.Elapsed.TotalMilliseconds;
        phaseClock.Restart();
        CompilationAssert.NoErrors(caller);
        var diagnosticsMilliseconds = phaseClock.Elapsed.TotalMilliseconds;
        phaseClock.Restart();
        var leafNodeCounts = leafArtifacts.Select(static artifact => artifact.Metrics.NodeCount).ToImmutableArray();
        var rootMetrics = InspectTree(await caller.SyntaxTrees.Single().GetRootAsync(TestContext.CurrentContext.CancellationToken));
        var rootNodeCount = rootMetrics.NodeCount;
        var maximumDepth = Math.Max(rootMetrics.MaxDepth, leafArtifacts.Max(static artifact => artifact.Metrics.MaxDepth));
        var traversedReferences = compilations.Sum(static compilation => compilation.References.Count());
        using (Assert.EnterMultipleScope())
        {
            Assert.That(TestMetadataReferences.CoreLibraryOnly, Has.Length.EqualTo(1));
            Assert.That(leaves.Select(static leaf => leaf.References.Count()), Is.All.EqualTo(1));
            Assert.That(caller.References.OfType<CompilationReference>().Count(), Is.EqualTo(leafCount));
            Assert.That(caller.References.Count(), Is.EqualTo(leafCount + 1));
            Assert.That(
                compilations.SelectMany(static compilation => compilation.SyntaxTrees).Distinct().Count(),
                Is.EqualTo(leafCount + 1)
            );
            Assert.That(
                references.Select(reference => ((IAssemblySymbol)caller.GetAssemblyOrModuleSymbol(reference)!).Name),
                Is.EqualTo(leaves.Select(static leaf => leaf.AssemblyName))
            );
            Assert.That(
                leafArtifacts.Select(static artifact => artifact.Metrics.EmptyStatementCount),
                Is.EqualTo(leafStatementCounts)
            );
            if (statementsPerLeaf == 0)
            {
                Assert.That(leafArtifacts.Select(static artifact => artifact.Metrics.HasChildNodes), Is.All.False);
            }
            Assert.That(maximumDepth, Is.LessThan(128));
            Assert.That(traversedReferences, Is.EqualTo(leafCount * 2 + 1));
            if (sharedSyntaxBoundary)
            {
                Assert.That(rootNodeCount, Is.EqualTo(104));
                Assert.That(leafNodeCounts, Is.EqualTo(leafStatementCounts.Select(static count => count + 6)));
                Assert.That(leafNodeCounts, Is.All.LessThanOrEqualTo(65536));
                Assert.That(maximumDepth, Is.EqualTo(7));
                Assert.That(rootNodeCount + leafNodeCounts.Sum() + traversedReferences, Is.EqualTo(1_048_576 + (exceedsBudget ? 1 : 0)));
            }
            if (shape == "empty")
            {
                Assert.That(rootNodeCount, Is.EqualTo(7));
                Assert.That(leafNodeCounts, Is.All.EqualTo(1));
            }
        }
        var inspectionMilliseconds = phaseClock.Elapsed.TotalMilliseconds;
        phaseClock.Restart();
        var rootImage = AnalyzerTestHost.EmitImage(caller);
        var emitMilliseconds = phaseClock.Elapsed.TotalMilliseconds;
        phaseClock.Restart();
        var loadContext = new AssemblyLoadContext("BudgetShapeControl_" + suffix, isCollectible: true);
        try
        {
            for (var index = 0; index < leaves.Length; index++)
            {
                using var stream = new MemoryStream(leafArtifacts[index].Image.ToArray(), writable: false);
                var loaded = loadContext.LoadFromStream(stream);
                Assert.That(loaded.GetName().Name, Is.EqualTo(leaves[index].AssemblyName));
            }
            using var rootStream = new MemoryStream(rootImage.ToArray(), writable: false);
            var runtimeRoot = loadContext.LoadFromStream(rootStream);
            Assert.That(runtimeRoot.GetType("BudgetRoot", throwOnError: true)!.GetMethod("Read")!.Invoke(null, []), Is.EqualTo(7));
        }
        finally
        {
            loadContext.Unload();
        }
        var clrMilliseconds = phaseClock.Elapsed.TotalMilliseconds;
        phaseClock.Restart();
        var inventory = new ClaimManifestBuilder(caller).BuildPotentialCallShadow();
        using (Assert.EnterMultipleScope())
        {
            if (exceedsBudget)
            {
                Assert.That(inventory.Owners, Is.Empty);
                Assert.That(inventory.Gaps, Has.Length.EqualTo(1));
                Assert.That(inventory.Gaps.Single().Reason, Is.EqualTo("ReferenceBudget"));
                Assert.That(
                    inventory.Gaps.Single().ReferenceAssemblyName,
                    Is.EqualTo(sharedSyntaxBoundary ? leaves[0].AssemblyName : leaves[^1].AssemblyName)
                );
            }
            else
            {
                Assert.That(inventory.Gaps, Is.Empty);
                Assert.That(inventory.Owners, Has.Length.EqualTo(1));
                Assert.That(inventory.Owners.Single().Method.Name, Is.EqualTo("Read"));
                Assert.That(inventory.Owners.Single().DiscoveryComplete, Is.True);
            }
        }
        TestContext.Out.WriteLine(
            JsonSerializer.Serialize(
                new
                {
                    shape,
                    leafCount,
                    statementsPerLeaf,
                    exceedsBudget,
                    sharedSyntaxBoundary,
                    leafStatementCounts,
                    rootNodeCount,
                    leafNodeCounts,
                    maximumDepth,
                    traversedReferences,
                    countedInputSyntaxNodesAndReferenceSlots = rootNodeCount + leafNodeCounts.Sum() + traversedReferences,
                    creationMilliseconds,
                    diagnosticsMilliseconds,
                    inspectionMilliseconds,
                    emitMilliseconds,
                    clrMilliseconds,
                    censusMilliseconds = phaseClock.Elapsed.TotalMilliseconds,
                    totalMilliseconds = totalClock.Elapsed.TotalMilliseconds,
                }
            )
        );
    }
}
