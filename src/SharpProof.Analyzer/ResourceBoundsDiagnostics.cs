using System.Linq;

namespace SharpProof.Analyzer;

internal static class ResourceBoundsDiagnostics
{
    private static readonly ImmutableArray<SyntaxKind> DeclarationKinds =
    [
        SyntaxKind.MethodDeclaration, SyntaxKind.ConstructorDeclaration, SyntaxKind.GetAccessorDeclaration, SyntaxKind.SetAccessorDeclaration,
        SyntaxKind.AddAccessorDeclaration, SyntaxKind.RemoveAccessorDeclaration, SyntaxKind.OperatorDeclaration, SyntaxKind.ConversionOperatorDeclaration, SyntaxKind.DestructorDeclaration,
        SyntaxKind.LocalFunctionStatement
    ];

    internal static void Register(CompilationStartAnalysisContext context)
    {
        context = RepositoryParameterGuard.ValidateInitialized(context, context.Compilation is null, nameof(context), "Value must be initialized.");
        var enabledTrees = new HashSet<SyntaxTree>(ReferenceComparer<SyntaxTree>.Instance);
        foreach (var tree in context.Compilation.SyntaxTrees)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            if (IsEnabled(tree, context.Compilation.Options.SyntaxTreeOptionsProvider, context.Options.AnalyzerConfigOptionsProvider,
                context.Compilation, context.CancellationToken))
            {
                enabledTrees.Add(tree);
            }
        }
        if (enabledTrees.Count == 0)
        {
            return;
        }

        void AnalyzeEnabled(SyntaxNodeAnalysisContext nodeContext)
        {
            if (enabledTrees.Contains(nodeContext.Node.SyntaxTree)) { Analyze(nodeContext); }
        }

        context.RegisterSyntaxNodeAction(AnalyzeEnabled, DeclarationKinds);
    }

    private static bool IsEnabled(SyntaxTree tree, SyntaxTreeOptionsProvider? treeOptions,
        AnalyzerConfigOptionsProvider options, Compilation compilation, CancellationToken cancellationToken)
    {
        const string key = "dotnet_diagnostic.SP0060.severity";
        if (treeOptions is not null &&
            (treeOptions.TryGetDiagnosticValue(tree, "SP0060", cancellationToken, out var treeSeverity) ||
                treeOptions.TryGetGlobalDiagnosticValue("SP0060", cancellationToken, out treeSeverity)))
        {
            return treeSeverity is not (ReportDiagnostic.Suppress or ReportDiagnostic.Default);
        }
        if (options.GetOptions(tree).TryGetValue(key, out var configured) ||
            options.GlobalOptions.TryGetValue(key, out configured))
        {
            return configured.ToLowerInvariant() is "suggestion" or "warning" or "error" or "silent";
        }
        return compilation.Options.SpecificDiagnosticOptions.TryGetValue("SP0060", out var severity) &&
            severity is not (ReportDiagnostic.Suppress or ReportDiagnostic.Default);
    }

    private static void Analyze(SyntaxNodeAnalysisContext context)
    {
        context = RepositoryParameterGuard.ValidateInitialized(context, context.Node is null, nameof(context), "Value must be initialized.");
        AnalyzeBoundDeclaration(context, context.SemanticModel.GetDeclaredSymbol(context.Node, context.CancellationToken));
    }

    internal static void AnalyzeBoundDeclaration(SyntaxNodeAnalysisContext context, ISymbol? binding)
    {
        context = RepositoryParameterGuard.ValidateInitialized(context, context.Node is null, nameof(context), "Value must be initialized.");
        var declaration = context.Node;
        if (binding is not IMethodSymbol method)
        { return; }
        if (AnalyzerGeneratedCodePolicy.IsGenerated(method, declaration.SyntaxTree, context.Compilation, context.CancellationToken))
        { return; }
        var block = declaration.ChildNodes().OfType<BlockSyntax>().FirstOrDefault();
        var arrow = declaration.ChildNodes().OfType<ArrowExpressionClauseSyntax>().FirstOrDefault();
        var body = block is { } blockSyntax
            ? context.SemanticModel.GetOperation(blockSyntax, context.CancellationToken)
            : arrow is { } arrowClause
                ? context.SemanticModel.GetOperation(arrowClause.Expression, context.CancellationToken) : null;
        var result = ResourceBoundsAnalysis.Analyze(method, body, context.CancellationToken);
        var properties = ImmutableDictionary<string, string?>.Empty
            .Add("ResourceStatus", result.Proven ? "Proven" : "Unknown")
            .Add("ResourceCostModel", "loop-entries-and-primitive-array-elements-v3");
        string message;
        if (result.Bounds is { } bounds)
        {
            foreach (var (metric, upper) in new[] { ("LoopIterations", bounds.LoopIterations), ("ArrayAllocations", bounds.Arrays), ("AllocatedElements", bounds.Elements) })
            {
                properties = properties.Add(metric + "UpperBound", upper.Text);
                properties = AddAsymptotic(properties, metric, upper.Expression, context.CancellationToken);
            }
            properties = properties.Add("ResourceAsymptoticModel", ResourceAsymptoticGrowth.ModelId)
                .Add("ResourceExpressionModel", ResourceExpression.ModelVersion.ToString(CultureInfo.InvariantCulture))
                .Add("ResourceProofBasis", result.Assumptions.IsEmpty ? "Structural" : "ConditionalOnMetadataSpecifications");
            if (!result.Assumptions.IsEmpty)
            {
                properties = properties.Add("ResourceAssumptions", string.Join("\n", result.Assumptions))
                    .Add("ResourceMetadataCatalogSha256", ResourceMetadataCostCatalog.ContentSha256);
            }
            var qualification = result.Assumptions.IsEmpty ? "" : " under recorded metadata assumptions";
            message = $"Proven upper bounds{qualification}: loop iterations <= {bounds.LoopIterations.Text}; cumulative arrays <= {bounds.Arrays.Text}; cumulative elements <= {bounds.Elements.Text}";
            message += "; asymptotic upper bounds of the unbounded formula extension: loops " +
                OrderText(properties, "LoopIterations") + "; arrays " + OrderText(properties, "ArrayAllocations") +
                "; elements " + OrderText(properties, "AllocatedElements");
        }
        else
        {
            properties = properties.Add("UnknownReason", result.UnknownReason);
            message = "Unknown resource bounds: " + result.UnknownReason;
        }
        context.ReportDiagnostic(Diagnostic.Create(GeneratedDiagnosticDescriptors.ResourceBoundsRule, declaration.GetLocation(), properties, method.Name, message));
    }

    private static string OrderText(ImmutableDictionary<string, string?> properties, string metric)
    {
        properties = ArgumentNullGuard.NotNull(properties, nameof(properties));
        metric = ArgumentNullGuard.NotNull(metric, nameof(metric));
        if (!properties.TryGetValue(metric + "AsymptoticUpperBound", out var order))
        { return "Unknown"; }
        return properties.TryGetValue(metric + "AsymptoticInputName", out var name)
            ? order + " [n=" + properties[metric + "AsymptoticInputKind"] + "(" + name + ")]" : order!;
    }

    private static ImmutableDictionary<string, string?> AddAsymptotic(ImmutableDictionary<string, string?> properties,
        string metric, ResourceExpression upper, CancellationToken cancellation)
    {
        properties = ArgumentNullGuard.NotNull(properties, nameof(properties));
        metric = ArgumentNullGuard.NotNull(metric, nameof(metric));
        upper = ArgumentNullGuard.NotNull(upper, nameof(upper));
        var growth = ResourceAsymptoticGrowth.Analyze(upper, cancellation);
        if (growth.Order is not { } order)
        { return properties.Add(metric + "AsymptoticUnknownReason", growth.UnknownReason); }
        properties = properties.Add(metric + "AsymptoticUpperBound", "O(" + order + ")");
        if (growth.Input is { } input)
        {
            properties = properties.Add(metric + "AsymptoticInputOrdinal", input.Ordinal.ToString(CultureInfo.InvariantCulture))
                .Add(metric + "AsymptoticInputKind", input.Kind.ToString())
                .Add(metric + "AsymptoticInputName", input.DisplayName);
        }
        return properties;
    }
}
