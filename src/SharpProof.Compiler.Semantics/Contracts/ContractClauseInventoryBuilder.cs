using System.Collections.Concurrent;

namespace SharpProof.Compiler.Semantics;

internal sealed class ContractClauseInventoryBuilder(Compilation compilation)
{
    private static readonly ConditionalWeakTable<Compilation, ContractClauseInventoryBuilder> Cache = new();
    private readonly Compilation _compilation =
        ArgumentNullGuard.NotNull(compilation, nameof(compilation));
    private readonly ContractApiIdentityResolver _identity =
        ContractApiIdentityResolver.ForCompilation(compilation);
    private readonly ContractClauseSymbols? _api = ContractClauseSymbols.TryCreate(compilation);
    private readonly ImmutableDictionary<SyntaxTree, int> _treeOrdinals = compilation.SyntaxTrees
        .Select(static (tree, ordinal) => tree is null ? throw new System.ArgumentNullException(nameof(tree)) : ((tree, ordinal)))
        .ToImmutableDictionary(static item => item.tree, static item => item.ordinal);
    private readonly ConcurrentDictionary<IMethodSymbol, ContractClauseInventory> _cache =
        new(Environment.ProcessorCount, Math.Max(31, compilation.SyntaxTrees.Count() * 4), SymbolEqualityComparer.IncludeNullability);

    internal int TreeCount => _treeOrdinals.Count;

    internal static ContractClauseInventoryBuilder ForCompilation(Compilation compilation)
    {
        compilation = RepositoryParameterGuard.NotNull(compilation, nameof(compilation));
        return Cache.GetValue(compilation, static value => new(value));
    }

    internal int GetTreeOrdinal(SyntaxTree tree)
    {
        tree = RepositoryParameterGuard.NotNull(tree, nameof(tree));
        return _treeOrdinals.TryGetValue(tree, out var ordinal) ? ordinal : int.MaxValue;
    }

    public ContractClauseInventory Create(
        IMethodSymbol callable,
        IOperation? implementationBody = null)
    {
        callable = RepositoryParameterGuard.NotNull(callable, nameof(callable));
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMinutes(SharpProof.Ir.AnalysisDefaults.OperationTimeoutMinutes));
        return Create(callable, implementationBody, alreadyNormalized: false,
            cancellationToken: cancellation.Token);
    }

    public ContractClauseInventory Create(IMethodSymbol callable, CancellationToken cancellationToken)
    {
        callable = RepositoryParameterGuard.NotNull(callable, nameof(callable));
        return Create(callable, null, alreadyNormalized: false, cancellationToken: cancellationToken);
    }

    public ContractClauseInventory Create(
        IMethodSymbol callable,
        IOperation? implementationBody,
        CancellationToken cancellationToken)
    {
        callable = RepositoryParameterGuard.NotNull(callable, nameof(callable));
        return Create(callable, implementationBody, alreadyNormalized: false,
            cancellationToken: cancellationToken);
    }

    internal ContractClauseInventory Create(
        IMethodSymbol callable,
        IOperation? implementationBody,
        bool alreadyNormalized,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        callable = ArgumentNullGuard.NotNull(callable, nameof(callable));

        if (!alreadyNormalized)
        {
            callable = NormalizeCallable(callable);
        }
        if ((callable.DeclaringSyntaxReferences.Any(reference =>
                 _treeOrdinals.ContainsKey(reference.SyntaxTree)) &&
             !SymbolEqualityComparer.Default.Equals(callable.ContainingAssembly, _compilation.Assembly)) ||
            (implementationBody != null &&
             (!ReferenceEquals(implementationBody.SemanticModel?.Compilation, _compilation) ||
              !IsCallableBodyRoot(
                callable,
                implementationBody,
                cancellationToken))))
        {
            return new ContractClauseInventory(
                callable,
                _api != null,
                hasRejectedContractApiUsage: true,
                implementationBody: null,
                clauses: []);
        }
        // An anonymous function is not kept: its bound body holds a semantic
        // model, and with it the whole enclosing body, so a cache would grow
        // with the square of the lambdas in one method.
        return implementationBody == null && callable.MethodKind != MethodKind.AnonymousFunction
            ? _cache.GetOrAdd(callable, value => CreateUncached(value, cancellationToken))
            : CreateCore(callable, implementationBody, cancellationToken);
    }

    private ContractClauseInventory CreateUncached(
        IMethodSymbol callable,
        CancellationToken cancellationToken)
    {
        return CreateCore(callable, null, cancellationToken);
    }

    private bool IsCallableBodyRoot(
        IMethodSymbol callable,
        IOperation implementationBody,
        CancellationToken cancellationToken)
    {
        var candidate = GetBody(implementationBody.Syntax) ??
            implementationBody.Syntax;
        if (GetDeclaredBodies(callable, cancellationToken).Any(body =>
                HasSameSite(body, candidate)))
        {
            return true;
        }

        return candidate is CompilationUnitSyntax &&
            _compilation.GetEntryPoint(cancellationToken) is { } entryPoint &&
            HaveSameDefinition(callable, entryPoint) &&
            entryPoint.DeclaringSyntaxReferences.Any(reference =>
                reference.SyntaxTree == candidate.SyntaxTree &&
                reference.Span == candidate.Span);
    }

    private ContractClauseInventory CreateCore(
        IMethodSymbol callable,
        IOperation? implementationBody,
        CancellationToken cancellationToken)
    {
        // Only Requires, Ensures and Assume calls are clauses or rejected
        // clause calls, and a call to one names it. A body that names none
        // has an empty inventory; bind it only when its operation is read.
        if (implementationBody == null)
        {
            var declared = GetBodies(callable, null, cancellationToken);
            var hasClause = false;
            var hasIntrinsic = false;
            var allInCompilation = true;
            for (var index = 0; index < declared.Length; index++)
            {
                var body = declared[index];
                if (!TryGetSemanticModel(body.SyntaxTree, out _))
                {
                    allInCompilation = false;
                    break;
                }
                ScanContractTokens(body, ref hasClause, ref hasIntrinsic);
                if (hasClause)
                { break; }
            }
            if (!hasClause && allInCompilation)
            {
                var hasOwnedBlockBody = declared.Length == 1 &&
                    callable.MethodKind != MethodKind.AnonymousFunction &&
                    (declared[0] is BlockSyntax { Parent: BaseMethodDeclarationSyntax or AccessorDeclarationSyntax or LocalFunctionStatementSyntax } ||
                     declared[0] is ExpressionSyntax { IsMissing: false, Parent: ArrowExpressionClauseSyntax { Parent: BaseMethodDeclarationSyntax or AccessorDeclarationSyntax or PropertyDeclarationSyntax or IndexerDeclarationSyntax or LocalFunctionStatementSyntax } } and not AnonymousFunctionExpressionSyntax);
                return new ContractClauseInventory(
                    callable,
                    _api != null,
                    new Lazy<IOperation?>(() => BindFirstBody(declared), LazyThreadSafetyMode.ExecutionAndPublication),
                    hasIntrinsicTokens: hasIntrinsic,
                    hasOwnedBlockBody: hasOwnedBlockBody,
                    compilation: _compilation);
            }
        }
        var found = ImmutableArray.CreateBuilder<(
            ContractClauseClassification Classification,
            ContractClausePlacement Placement,
            IInvocationOperation Invocation,
            int TreeOrdinal)>();
        var directClauseCache = ImmutableDictionary.CreateBuilder<(
            SyntaxTree Tree,
            int Start,
            int Length), bool>();
        IOperation? resolvedBody = null;
        var hasRejectedContractApiUsage = false;
        foreach (var body in GetBodies(
                     callable,
                     implementationBody,
                     cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!TryGetSemanticModel(body.SyntaxTree, out var model))
            {
                hasRejectedContractApiUsage = true;
                continue;
            }

            resolvedBody ??= implementationBody;
            var root = model.GetOperation(body, cancellationToken);
            if (root == null)
            {
                continue;
            }

            resolvedBody ??= root;
            foreach (var invocation in root.DescendantsAndSelf().OfType<IInvocationOperation>())
            {
                cancellationToken.ThrowIfCancellationRequested();
                var targetMethod = invocation.TargetMethod;
                if (_api?.GetClauseClassification(targetMethod) is not { } classification)
                {
                    hasRejectedContractApiUsage |=
                        _identity.IsRejectedClauseMethod(targetMethod) &&
                        IsOwnedByCallable(
                            callable,
                            invocation,
                            model,
                            cancellationToken);
                    continue;
                }

                var ownedByCallable = IsOwnedByCallable(
                    callable,
                    invocation,
                    model,
                    cancellationToken);
                found.Add((classification, Classify(
                    invocation,
                    model,
                    body,
                    ownedByCallable,
                    directClauseCache,
                    cancellationToken), invocation,
                    GetTreeOrdinal(invocation.Syntax.SyntaxTree)));
            }
        }
        cancellationToken.ThrowIfCancellationRequested();
        var ordinals = ImmutableArray.Create(0, 0, 0).ToBuilder();
        var sourceOrdinal = 0;
        var clauses = found.ToImmutable()
            .OrderBy(static clause => clause.TreeOrdinal)
            .ThenBy(static clause => clause.Invocation.Syntax.SpanStart)
            .ThenBy(static clause => clause.Invocation.Syntax.Span.Length)
            .Select(clause =>
            {
                var ordinal = ordinals[clause.Classification.OrdinalIndex];
                ordinals[clause.Classification.OrdinalIndex] = ordinal + 1;
                return new ContractClauseOccurrence(
                    clause.Classification.Kind, clause.Placement, ordinal,
                    sourceOrdinal++, clause.Invocation);
            })
            .ToImmutableArray();
        return new ContractClauseInventory(
            callable,
            _api != null,
            hasRejectedContractApiUsage,
            resolvedBody,
            clauses);
    }

    private static void ScanContractTokens(SyntaxNode body, ref bool hasClause, ref bool hasIntrinsic)
    {
        // VB identifiers are case-insensitive. Use the bound operations for
        // this language so escaped names and aliases cannot hide a clause.
        if (body.Language == LanguageNames.VisualBasic)
        {
            hasClause = true;
            return;
        }
        foreach (var token in body.DescendantTokens())
        {
            switch (token.ValueText)
            {
                case ContractApiMetadata.RequiresMethodName:
                case ContractApiMetadata.EnsuresMethodName:
                case ContractApiMetadata.AssumeMethodName:
                    hasClause = true;
                    return;
                case ContractApiMetadata.ResultMethodName:
                case ContractApiMetadata.OldMethodName:
                case ContractApiMetadata.ValueAtReturnMethodName:
                    hasIntrinsic = true;
                    break;
            }
        }
    }

    // The operation the eager inventory records: the first body that binds.
    // A later reader may not own the creating caller's token, so binding
    // here is bounded the way other token-free contract work is.
    private IOperation? BindFirstBody(ImmutableArray<SyntaxNode> bodies)
    {
        RepositoryParameterGuard.ThrowIfInvalid(bodies.IsDefault, nameof(bodies));
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMinutes(SharpProof.Ir.AnalysisDefaults.OperationTimeoutMinutes));
        foreach (var body in bodies)
        {
            if (TryGetSemanticModel(body.SyntaxTree, out var model) &&
                model.GetOperation(body, cancellation.Token) is { } root)
            {
                return root;
            }
        }

        return null;
    }

    private bool TryGetSemanticModel(
        SyntaxTree tree,
        out SemanticModel model)
    {
        try
        {
            model = SharpProof.Frontend.Host.CompilationModelProvider
                .GetSemanticModel(_compilation, tree);
            return true;
        }
        catch (ArgumentException exception) when (exception.ParamName == "tree")
        {
            model = null!;
            return false;
        }
    }

    private ContractClausePlacement Classify(
        IInvocationOperation invocation,
        SemanticModel model,
        SyntaxNode body,
        bool ownedByCallable,
        ImmutableDictionary<(SyntaxTree Tree, int Start, int Length), bool>.Builder
            directClauseCache,
        CancellationToken cancellationToken)
    {
        if (!ownedByCallable)
        {
            return ContractClausePlacement.NestedCallable;
        }

        if (body.Language == LanguageNames.VisualBasic)
        { return ClassifyVisualBasic(invocation, body, cancellationToken); }

        if (!IsReachable(invocation.Syntax, model, cancellationToken))
        {
            return ContractClausePlacement.Unreachable;
        }

        if (TryGetDirectPlacement(
                invocation,
                model,
                body,
                directClauseCache,
                out var placement,
                cancellationToken))
        {
            return placement;
        }

        return invocation.Syntax.Ancestors()
            .TakeWhile(ancestor => !HasSameSite(ancestor, body))
            .Any(IsConditional)
            ? ContractClausePlacement.Conditional
            : ContractClausePlacement.Misplaced;
    }

    private ContractClausePlacement ClassifyVisualBasic(IInvocationOperation invocation, SyntaxNode body,
        CancellationToken cancellationToken)
    {
        if (invocation.Parent is not IExpressionStatementOperation { Parent: IBlockOperation block } statement ||
            !HasSameSite(block.Syntax, body))
        { return ContractClausePlacement.Conditional; }
        foreach (var prior in block.Operations)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (ReferenceEquals(prior, statement))
            { break; }
            // The function result has compiler-created storage at entry.
            if (prior is IVariableDeclarationGroupOperation { IsImplicit: true } ||
                prior is IExpressionStatementOperation { Operation: IInvocationOperation call } &&
                _api?.GetClauseKind(call.TargetMethod).HasValue == true)
            { continue; }
            return ContractClausePlacement.Late;
        }
        return ContractClausePlacement.ValidPrologue;
    }

    private static bool IsOwnedByCallable(
        IMethodSymbol callable,
        IInvocationOperation invocation,
        SemanticModel model,
        CancellationToken cancellationToken)
    {
        return model.GetEnclosingSymbol(
                invocation.Syntax.SpanStart,
                cancellationToken) is
                IMethodSymbol method &&
            HaveSameDefinition(callable, method);
    }

    private bool TryGetDirectPlacement(
        IInvocationOperation invocation,
        SemanticModel model,
        SyntaxNode body,
        ImmutableDictionary<(SyntaxTree Tree, int Start, int Length), bool>.Builder
            directClauseCache,
        out ContractClausePlacement placement,
        CancellationToken cancellationToken)
    {
        if (body is not BlockSyntax and not CompilationUnitSyntax)
        {
            placement = ContractClausePlacement.ValidPrologue;
            return HasSameSite(invocation.Syntax, body);
        }
        if (invocation.Syntax.Parent is not ExpressionStatementSyntax statement ||
            !TryGetStatements(body, statement, out var statements))
        {
            placement = default;
            return false;
        }
        foreach (var prior in statements)
        {
            if (HasSameSite(prior, statement))
            {
                break;
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (!IsDirectClause(
                    model,
                    prior,
                    directClauseCache,
                    cancellationToken))
            {
                placement = ContractClausePlacement.Late;
                return true;
            }
        }
        placement = ContractClausePlacement.ValidPrologue;
        return true;
    }

    private static bool TryGetStatements(
        SyntaxNode body,
        ExpressionStatementSyntax statement,
        out IEnumerable<StatementSyntax> statements)
    {
        if (body is BlockSyntax block &&
            statement.Parent is BlockSyntax parent &&
            HasSameSite(parent, block))
        {
            statements = block.Statements;
            return true;
        }
        if (body is CompilationUnitSyntax unit &&
            statement.Parent is GlobalStatementSyntax global &&
            global.Parent is { } globalParent &&
            HasSameSite(globalParent, unit))
        {
            statements = unit.Members.OfType<GlobalStatementSyntax>()
                .Select(static member => member.Statement);
            return true;
        }
        statements = [];
        return false;
    }

    private bool IsDirectClause(
        SemanticModel model,
        StatementSyntax statement,
        ImmutableDictionary<(SyntaxTree Tree, int Start, int Length), bool>.Builder
            directClauseCache,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (statement is not ExpressionStatementSyntax expression)
        {
            return false;
        }

        var key = (
            expression.SyntaxTree,
            expression.Span.Start,
            expression.Span.Length);
        if (directClauseCache.TryGetValue(key, out var cached))
        {
            return cached;
        }

        var isDirect = model.GetOperation(
                expression.Expression,
                cancellationToken) is IInvocationOperation invocation &&
            _api?.GetClauseKind(invocation.TargetMethod).HasValue == true;
        directClauseCache.AddUnique(key, isDirect);
        return isDirect;
    }

    private static bool IsReachable(
        SyntaxNode syntax,
        SemanticModel model,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var statement = syntax.AncestorsAndSelf().OfType<StatementSyntax>().FirstOrDefault();
        if (statement == null)
        {
            return true;
        }

        var flow = model.AnalyzeControlFlow(statement);
        return flow == null ||
            !flow.Succeeded ||
            flow.StartPointIsReachable;
    }

    private static bool IsConditional(SyntaxNode syntax)
    {
        return syntax is
        IfStatementSyntax or ConditionalExpressionSyntax or
        SwitchStatementSyntax or SwitchExpressionSyntax or
        WhileStatementSyntax or DoStatementSyntax or ForStatementSyntax or
        CommonForEachStatementSyntax;
    }

    private static ImmutableArray<SyntaxNode> GetBodies(
        IMethodSymbol callable,
        IOperation? implementationBody,
        CancellationToken cancellationToken)
    {
        if (implementationBody != null)
        {
            return [GetBody(implementationBody.Syntax) ?? implementationBody.Syntax];
        }

        var bodies = GetDeclaredBodies(callable, cancellationToken);
        if (!bodies.IsDefaultOrEmpty ||
            GetPartialImplementation(callable) is not { } implementation)
        {
            return bodies;
        }

        return GetDeclaredBodies(implementation, cancellationToken);
    }

    private static IMethodSymbol? GetPartialImplementation(
        IMethodSymbol callable)
    {
        if (callable.OriginalDefinition.PartialImplementationPart is
            { } methodImplementation)
        {
            return methodImplementation;
        }
        return null;
    }

    private static ImmutableArray<SyntaxNode> GetDeclaredBodies(
        IMethodSymbol callable,
        CancellationToken cancellationToken)
    {
        var references = callable.DeclaringSyntaxReferences;
        if (references.IsEmpty)
        {
            return [];
        }
        cancellationToken.ThrowIfCancellationRequested();
        var declaration = SourceBodyGraphs.Declaration(callable, references[0], cancellationToken);
        if (declaration.Language == LanguageNames.VisualBasic)
        { return [declaration]; }
        return GetBody(declaration) is { } body
            ? [body]
            : [];
    }

    internal static SyntaxNode? GetBody(SyntaxNode syntax)
    {
        syntax = RepositoryParameterGuard.NotNull(syntax, nameof(syntax));
        return syntax switch
        {
            BaseMethodDeclarationSyntax { Body: { } body } => body,
            BaseMethodDeclarationSyntax { ExpressionBody.Expression: { } expression } method =>
                GetExpressionBodyOperationRoot(method, expression),
            ArrowExpressionClauseSyntax
            {
                Parent: PropertyDeclarationSyntax or IndexerDeclarationSyntax,
                Expression: var expression
            } => GetExpressionBodyOperationRoot(null, expression),
            AccessorDeclarationSyntax { Body: { } body } => body,
            AccessorDeclarationSyntax { ExpressionBody.Expression: { } expression } => GetExpressionBodyOperationRoot(null, expression),
            PropertyDeclarationSyntax { ExpressionBody.Expression: { } expression } => expression,
            IndexerDeclarationSyntax { ExpressionBody.Expression: { } expression } => expression,
            LocalFunctionStatementSyntax { Body: { } body } => body,
            LocalFunctionStatementSyntax { ExpressionBody.Expression: { } expression } local =>
                GetExpressionBodyOperationRoot(local, expression),
            LambdaExpressionSyntax { ExpressionBody: { } expression } => GetExpressionBodyOperationRoot(null, expression),
            LambdaExpressionSyntax { Body: { } body } => body,
            AnonymousMethodExpressionSyntax { Block: { } block } => block,
            BlockSyntax or ExpressionSyntax or CompilationUnitSyntax => syntax,
            _ => null
        };
    }

    private static SyntaxNode GetExpressionBodyOperationRoot(
        SyntaxNode? declaration,
        ExpressionSyntax expression)
    {
        // These syntax wrappers have no IOperation of their own. The inner
        // operation retains Roslyn's checked arithmetic flags and body owner.
        expression = RepositoryParameterGuard.NotNull(expression, nameof(expression));
        while (true)
        {
            var inner = expression switch
            {
                ParenthesizedExpressionSyntax parenthesized => parenthesized.Expression,
                CheckedExpressionSyntax checkedExpression => checkedExpression.Expression,
                PostfixUnaryExpressionSyntax postfix when postfix.IsKind(SyntaxKind.SuppressNullableWarningExpression) => postfix.Operand,
                _ => null
            };
            if (inner == null)
            { break; }
            expression = inner;
        }
        // Roslyn exposes no operation for an isolated `ref value` syntax.
        // The declaration owns the corresponding method-body operation.
        return expression is RefExpressionSyntax ? declaration ?? expression : expression;
    }

    private static bool HasSameSite(SyntaxNode left, SyntaxNode right)
    {
        return SyntaxSite.IsSame(left, right);
    }

    internal static IMethodSymbol NormalizeCallable(IMethodSymbol method)
    {
        method = ArgumentNullGuard.NotNull(method, nameof(method));
        if (method.AssociatedSymbol is IPropertySymbol property &&
            property.PartialImplementationPart != null)
        {
            return GetPropertyAccessor(method, property, useImplementation: true) ?? method;
        }
        return method.PartialImplementationPart ?? method;
    }

    internal static bool HaveSameDefinition(
        IMethodSymbol left,
        IMethodSymbol right)
    {
        left = ArgumentNullGuard.NotNull(left, nameof(left));
        right = ArgumentNullGuard.NotNull(right, nameof(right));
        return SymbolEqualityComparer.Default.Equals(
            GetPartialDefinition(left),
            GetPartialDefinition(right));
    }

    private static IMethodSymbol GetPartialDefinition(IMethodSymbol method)
    {
        var definition = method.OriginalDefinition;
        if (definition.AssociatedSymbol is IPropertySymbol property &&
            property.PartialDefinitionPart != null)
        {
            return GetPropertyAccessor(
                definition,
                property,
                useImplementation: false) ?? definition;
        }
        return definition.PartialDefinitionPart ?? definition;
    }

    private static IMethodSymbol? GetPropertyAccessor(
        IMethodSymbol method,
        IPropertySymbol property,
        bool useImplementation)
    {
        var part = useImplementation
            ? property.PartialImplementationPart
            : property.PartialDefinitionPart;
        return method.MethodKind == MethodKind.PropertyGet
            ? part?.GetMethod
            : part?.SetMethod;
    }
}
