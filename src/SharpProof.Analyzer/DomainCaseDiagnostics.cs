namespace SharpProof.Analyzer;

internal static class DomainCaseDiagnostics
{
    // Roslyn 5 exposes source and metadata features as symbol properties.
    // Older hosts lack these public members, so bind them once at load time.
    private static readonly System.Reflection.PropertyInfo? Closed = SymbolProperty("IsClosed");
    internal static readonly System.Reflection.PropertyInfo? Union = SymbolProperty("IsUnion");

    private static System.Reflection.PropertyInfo? SymbolProperty(string name)
    {
        name = ArgumentNullGuard.NotNull(name, nameof(name));
        return typeof(INamedTypeSymbol).GetProperty(name) ?? typeof(ITypeSymbol).GetProperty(name);
    }

    internal static readonly DiagnosticDescriptor Rule = new(
        "SP0080", AnalyzerResources.Localizable(nameof(AnalyzerResources.SP0080_Title)),
        "{0}", "Safety", DiagnosticSeverity.Error, isEnabledByDefault: true,
        description: AnalyzerResources.Localizable(nameof(AnalyzerResources.SP0080_Description)),
        helpLinkUri: "https://github.com/alexyorke/SharpProof/blob/master/docs/diagnostic-examples.md#sp0080");

    internal static void Register(CompilationStartAnalysisContext context)
    {
        context = RepositoryParameterGuard.ValidateInitialized(context, context.Compilation is null, nameof(context), "Value must be initialized.");
        var children = new ConcurrentDictionary<INamedTypeSymbol, ImmutableArray<INamedTypeSymbol>>(SymbolEqualityComparer.Default);
        if (Closed == null)
        { return; }
        context.RegisterSymbolAction(action =>
        {
            if (action.Symbol is not INamedTypeSymbol { TypeKind: TypeKind.Class, IsSealed: false, BaseType: { IsAbstract: true } parent } type ||
                Closed.GetValue(parent) is not true || Closed.GetValue(type) is true ||
                type.Locations.FirstOrDefault(static location => location.IsInSource) is not { SourceTree: { } tree } location ||
                AnalyzerGeneratedCodePolicy.IsGenerated(type, tree, action.Compilation, action.CancellationToken))
            { return; }
            action.ReportDiagnostic(Create(location, "ReopenedHierarchy", type.Name));
        }, SymbolKind.NamedType);
        context.RegisterOperationAction(action =>
        {
            var value = action.Operation is ISwitchOperation statement
                ? statement.Value : ((ISwitchExpressionOperation)action.Operation).Value;
            if (value.Type is not INamedTypeSymbol { TypeKind: TypeKind.Class, IsAbstract: true } type ||
                Closed.GetValue(type) is not true ||
                AnalyzerGeneratedCodePolicy.IsGenerated(action.ContainingSymbol, value.Syntax.SyntaxTree,
                    action.Compilation, action.CancellationToken))
            { return; }
            var cases = children.GetOrAdd(type, root => DirectChildren(root, action.CancellationToken));
            Check(action, cases);
        }, OperationKind.Switch, OperationKind.SwitchExpression);
    }

    private static ImmutableArray<INamedTypeSymbol> DirectChildren(INamedTypeSymbol root, CancellationToken cancellationToken)
    {
        root = ArgumentNullGuard.NotNull(root, nameof(root));
        var pending = new Stack<INamespaceOrTypeSymbol>();
        var cases = ImmutableArray.CreateBuilder<INamedTypeSymbol>();
        pending.Push(root.ContainingAssembly.GlobalNamespace);
        while (pending.Count != 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var member in pending.Pop().GetMembers().OfType<INamespaceOrTypeSymbol>())
            {
                pending.Push(member);
                if (member is INamedTypeSymbol { BaseType: { } parent } child &&
                    SymbolEqualityComparer.Default.Equals(parent.OriginalDefinition, root.OriginalDefinition))
                { cases.Add(child); }
            }
        }
        return cases.ToImmutable();
    }

    internal static void Check(OperationAnalysisContext context, IEnumerable<ITypeSymbol> cases)
    {
        context = RepositoryParameterGuard.ValidateInitialized(context, context.Operation is null, nameof(context), "Value must be initialized.");
        cases = ArgumentNullGuard.NotNull(cases, nameof(cases));
        var missing = new HashSet<ITypeSymbol>(cases, SymbolEqualityComparer.Default);
        var patterns = new Stack<IPatternOperation>();
        var wildcard = false;
        if (context.Operation is ISwitchExpressionOperation expression)
        {
            foreach (var arm in expression.Arms)
            {
                if (arm.Guard == null)
                { patterns.Push(arm.Pattern); }
            }
        }
        else if (context.Operation is ISwitchOperation statement)
        {
            foreach (var clause in statement.Cases.SelectMany(static section => section.Clauses))
            {
                wildcard |= clause is IDefaultCaseClauseOperation;
                if (clause is IPatternCaseClauseOperation { Guard: null } pattern)
                { patterns.Push(pattern.Pattern); }
            }
        }
        while (patterns.Count != 0)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            switch (patterns.Pop())
            {
                case IDiscardPatternOperation or IDeclarationPatternOperation { MatchesNull: true }:
                    wildcard = true;
                    break;
                case IDeclarationPatternOperation { MatchedType: { } declared }:
                    missing.Remove(declared);
                    break;
                case ITypePatternOperation type:
                    missing.Remove(type.MatchedType);
                    break;
                case IBinaryPatternOperation { OperatorKind: BinaryOperatorKind.Or } either:
                    patterns.Push(either.LeftPattern);
                    patterns.Push(either.RightPattern);
                    break;
            }
        }
        if (!wildcard && missing.Count == 0)
        { return; }
        var names = string.Join(", ", missing.Select(static item => item.MetadataName).OrderBy(static name => name, StringComparer.Ordinal));
        context.ReportDiagnostic(Create(context.Operation.Syntax.GetLocation(), wildcard ? "WildcardDomainCase" : "MissingDomainCases", names));
    }

    private static Diagnostic Create(Location location, string reason, string names)
    {
        location = ArgumentNullGuard.NotNull(location, nameof(location));
        reason = ArgumentNullGuard.NotNull(reason, nameof(reason));
        names = ArgumentNullGuard.NotNull(names, nameof(names));
        var properties = ImmutableDictionary<string, string?>.Empty.Add("Reason", reason).Add("MissingMembers", names)
            .Add("Status", reason == "MissingDomainCases" ? "Unknown" : "Refuted");
        return Diagnostic.Create(Rule, location, properties, names.Length == 0 ? reason : reason + " (" + names + ")");
    }
}
