namespace SharpProof.Analyzer;

internal static class EnumSwitchDiagnostics
{
    internal static readonly DiagnosticDescriptor Rule = new(
        "SP0075", AnalyzerResources.Localizable(nameof(AnalyzerResources.SP0075_Title)),
        "{0}", "Safety", DiagnosticSeverity.Error, isEnabledByDefault: true,
        description: AnalyzerResources.Localizable(nameof(AnalyzerResources.SP0075_Description)),
        helpLinkUri: "https://github.com/alexyorke/SharpProof/blob/master/docs/diagnostic-examples.md#sp0075");

    internal static void Register(CompilationStartAnalysisContext context)
    {
        context = RepositoryParameterGuard.ValidateInitialized(context, context.Compilation is null, nameof(context), "Value must be initialized.");
        context.RegisterOperationAction(Analyze, OperationKind.Switch, OperationKind.SwitchExpression);
    }

    private static void Analyze(OperationAnalysisContext context)
    {
        context = RepositoryParameterGuard.ValidateInitialized(context, context.Operation is null, nameof(context), "Value must be initialized.");
        var value = context.Operation is ISwitchOperation statement
            ? statement.Value : ((ISwitchExpressionOperation)context.Operation).Value;
        if (value.Type is not INamedTypeSymbol { TypeKind: TypeKind.Enum } type ||
            !SymbolEqualityComparer.Default.Equals(type.ContainingAssembly, context.Compilation.Assembly) ||
            type.GetAttributes().Any(attribute => SymbolEqualityComparer.Default.Equals(attribute.AttributeClass,
                context.Compilation.GetTypeByMetadataName("System.FlagsAttribute"))) ||
            AnalyzerGeneratedCodePolicy.IsGenerated(context.ContainingSymbol, context.Operation.Syntax.SyntaxTree,
                context.Compilation, context.CancellationToken))
        { return; }

        var covered = new HashSet<object>();
        var wildcard = false;
        if (context.Operation is ISwitchOperation statementSwitch)
        {
            foreach (var clause in statementSwitch.Cases.SelectMany(static section => section.Clauses))
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                if (clause is IDefaultCaseClauseOperation)
                { wildcard = true; }
                if (clause is ISingleValueCaseClauseOperation { Value.ConstantValue: { HasValue: true, Value: { } constant } })
                { covered.Add(constant); }
                if (clause is IPatternCaseClauseOperation pattern && pattern.Guard is null)
                { wildcard |= AddPattern(pattern.Pattern, covered); }
            }
        }
        if (context.Operation is ISwitchExpressionOperation expressionSwitch)
        {
            foreach (var arm in expressionSwitch.Arms)
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                if (arm.Guard is null)
                { wildcard |= AddPattern(arm.Pattern, covered); }
            }
        }
        var missing = type.GetMembers().OfType<IFieldSymbol>()
            .Where(field => field.HasConstantValue && field.ConstantValue is { } constant && !covered.Contains(constant))
            .Select(static field => field.Name).OrderBy(static name => name, StringComparer.Ordinal).ToArray();
        if (!wildcard && missing.Length == 0)
        { return; }
        var properties = ImmutableDictionary<string, string?>.Empty
            .Add("Reason", wildcard ? "WildcardEnumCase" : "EnumCoverageUnproved")
            .Add("MissingMembers", string.Join(", ", missing));
        context.ReportDiagnostic(Diagnostic.Create(Rule, value.Syntax.GetLocation(), properties, type.Name));
    }

    private static bool AddPattern(IPatternOperation pattern, HashSet<object> covered)
    {
        pattern = ArgumentNullGuard.NotNull(pattern, nameof(pattern));
        covered = ArgumentNullGuard.NotNull(covered, nameof(covered));
        var pending = new Stack<IPatternOperation>();
        pending.Push(pattern);
        while (pending.Count != 0)
        {
            var current = pending.Pop();
            if (current is IDiscardPatternOperation or IDeclarationPatternOperation { MatchesNull: true })
            { return true; }
            if (current is IConstantPatternOperation { Value.ConstantValue: { HasValue: true, Value: { } constant } })
            { covered.Add(constant); }
            if (current is IBinaryPatternOperation { OperatorKind: BinaryOperatorKind.Or } either)
            {
                pending.Push(either.LeftPattern);
                pending.Push(either.RightPattern);
            }
        }
        return false;
    }
}
