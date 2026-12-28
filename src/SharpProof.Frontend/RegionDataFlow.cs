using System.Runtime.CompilerServices;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace SharpProof.Frontend;

// Roslyn runs a region's data-flow analysis the first time one of its results is read, and the
// analysis visits the whole region. A region of a syntax tree never changes, so every frame and
// attempt that asks about it reads the same results; one analysis per model and region answers all.
internal static class RegionDataFlow
{
    private static readonly ConditionalWeakTable<SemanticModel, ConditionalWeakTable<SyntaxNode, StrongBox<DataFlowAnalysis?>>> s_analyses = new();

    // The analysis Roslyn gives for a statement, an expression or a constructor initializer;
    // null where Roslyn gives none. The region is analyzed outside the table's lock, so a
    // failure or cancellation leaves another request free to try.
    internal static DataFlowAnalysis? Analyze(SemanticModel model, SyntaxNode region)
    {
        model = RepositoryParameterGuard.NotNull(model, nameof(model));
        region = RepositoryParameterGuard.NotNull(region, nameof(region));
        var regions = s_analyses.GetValue(model, static _ => new());
        if (regions.TryGetValue(region, out var known))
        { return known.Value; }
        var analysis = region switch
        {
            StatementSyntax statement => model.AnalyzeDataFlow(statement),
            ExpressionSyntax expression => model.AnalyzeDataFlow(expression),
            _ => model.AnalyzeDataFlow((ConstructorInitializerSyntax)region)
        };
        return regions.GetValue(region, _ => new(analysis)).Value;
    }
}
