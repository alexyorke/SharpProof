namespace SharpProof.Analyzer;

internal static class ResourceBoundsDiagnostics
{
    internal static DiagnosticDescriptor Rule => GeneratedDiagnosticDescriptors.ResourceBoundsRule;

    internal static void Register(CompilationStartAnalysisContext context)
    {
        context = RepositoryParameterGuard.ValidateInitialized(context, context.Compilation is null, nameof(context), "Value must be initialized.");
        // Registering even a no-op node action makes Roslyn walk declarations.
        // SP0060 is opt-in and its effective severity is constant within a tree.
        var options = context.Compilation.Options;
        var enabledByDefault = options.SpecificDiagnosticOptions.TryGetValue("SP0060", out var severity) &&
            severity is not (ReportDiagnostic.Suppress or ReportDiagnostic.Default);
        var enabledTrees = new HashSet<SyntaxTree>(ReferenceComparer<SyntaxTree>.Instance);
        var treeCount = 0;
        foreach (var tree in context.Compilation.SyntaxTrees)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            treeCount++;
            if (IsEnabled(tree, options.SyntaxTreeOptionsProvider, context.Options.AnalyzerConfigOptionsProvider,
                enabledByDefault, context.CancellationToken))
            {
                enabledTrees.Add(tree);
            }
        }
        if (enabledTrees.Count == 0)
        {
            return;
        }
        if (enabledTrees.Count == treeCount)
        {
            context.RegisterSyntaxNodeAction(Analyze, SyntaxKind.MethodDeclaration);
            return;
        }
        context.RegisterSyntaxNodeAction(nodeContext =>
        {
            if (enabledTrees.Contains(nodeContext.Node.SyntaxTree))
            {
                Analyze(nodeContext);
            }
        }, SyntaxKind.MethodDeclaration);
    }

    private static bool IsEnabled(SyntaxTree tree, SyntaxTreeOptionsProvider? treeOptions,
        AnalyzerConfigOptionsProvider options, bool enabledByDefault, CancellationToken cancellationToken)
    {
        const string key = "dotnet_diagnostic.SP0060.severity";
        // Compiler hosts consume diagnostic severities into the syntax-tree
        // provider; they need not retain those reserved keys in generic options.
        if (treeOptions is not null &&
            (treeOptions.TryGetDiagnosticValue(tree, "SP0060", cancellationToken, out var treeSeverity) ||
                treeOptions.TryGetGlobalDiagnosticValue("SP0060", cancellationToken, out treeSeverity)))
        {
            return treeSeverity is not (ReportDiagnostic.Suppress or ReportDiagnostic.Default);
        }
        if (options.GetOptions(tree).TryGetValue(key, out var configured) ||
            options.GlobalOptions.TryGetValue(key, out configured))
        {
            return configured.Equals("suggestion", StringComparison.OrdinalIgnoreCase) ||
                configured.Equals("warning", StringComparison.OrdinalIgnoreCase) ||
                configured.Equals("error", StringComparison.OrdinalIgnoreCase) ||
                configured.Equals("silent", StringComparison.OrdinalIgnoreCase);
        }
        return enabledByDefault;
    }

    private static void Analyze(SyntaxNodeAnalysisContext context)
    {
        context = RepositoryParameterGuard.ValidateInitialized(context, context.Node is null, nameof(context), "Value must be initialized.");
        var declaration = (MethodDeclarationSyntax)context.Node;
        AnalyzeBoundDeclaration(context, context.SemanticModel.GetDeclaredSymbol(declaration, context.CancellationToken));
    }

    internal static void AnalyzeBoundDeclaration(SyntaxNodeAnalysisContext context, ISymbol? binding)
    {
        context = RepositoryParameterGuard.ValidateInitialized(context, context.Node is null, nameof(context), "Value must be initialized.");
        var declaration = (MethodDeclarationSyntax)context.Node;
        if (binding is not IMethodSymbol method)
        { return; }
        if (AnalyzerGeneratedCodePolicy.IsGenerated(method, declaration.SyntaxTree, context.Compilation, context.CancellationToken))
        { return; }
        var body = declaration.Body is { } block
            ? context.SemanticModel.GetOperation(block, context.CancellationToken)
            : declaration.ExpressionBody is { } arrow
                ? context.SemanticModel.GetOperation(arrow.Expression, context.CancellationToken) : null;
        var result = ResourceBoundsAnalysis.Analyze(method, body, context.CancellationToken);
        var properties = ImmutableDictionary<string, string?>.Empty
            .Add("ResourceStatus", result.Proven ? "Proven" : "Unknown")
            .Add("ResourceCostModel", "loop-entries-and-primitive-array-elements-v3");
        string message;
        if (result.Bounds is { } bounds)
        {
            properties = properties.Add("LoopIterationsUpperBound", bounds.LoopIterations.Text)
                .Add("ArrayAllocationsUpperBound", bounds.Arrays.Text)
                .Add("AllocatedElementsUpperBound", bounds.Elements.Text);
            properties = properties.Add("ResourceAsymptoticModel", ResourceAsymptoticGrowth.ModelId);
            properties = AddAsymptotic(properties, "LoopIterations", bounds.LoopIterations.Expression, context.CancellationToken);
            properties = AddAsymptotic(properties, "ArrayAllocations", bounds.Arrays.Expression, context.CancellationToken);
            properties = AddAsymptotic(properties, "AllocatedElements", bounds.Elements.Expression, context.CancellationToken);
            properties = properties.Add("ResourceExpressionModel", ResourceExpression.ModelVersion.ToString(CultureInfo.InvariantCulture));
            properties = properties.Add("ResourceProofBasis", result.Assumptions.IsEmpty ? "Structural" : "ConditionalOnMetadataSpecifications");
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
        context.ReportDiagnostic(Diagnostic.Create(Rule, declaration.Identifier.GetLocation(), properties, method.Name, message));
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
