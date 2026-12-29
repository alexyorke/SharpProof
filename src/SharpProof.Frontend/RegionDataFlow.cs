using System.Runtime.CompilerServices;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace SharpProof.Frontend;

internal static class RegionDataFlow
{
    private static readonly ConditionalWeakTable<SemanticModel, ConditionalWeakTable<SyntaxNode, StrongBox<DataFlowAnalysis?>>> s_analyses = new();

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
