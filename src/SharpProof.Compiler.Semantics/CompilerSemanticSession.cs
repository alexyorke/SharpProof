using System.Collections.Concurrent;
using SharpProof.Frontend.Host;

namespace SharpProof.Compiler.Semantics;

// Compilation-bound facts shared by diagnostics and final-compilation capture.
// This session has no activation policy, diagnostic state, or advisory execution.
internal sealed class CompilerSemanticSession
{
    private readonly CancellationToken _cancellationToken;
    private readonly Lazy<ContractSelectionInventory> _attributes;
    private readonly Lazy<ResolvedApiSpecTable> _apiSpecs;
    private readonly Lazy<ExternalEffectResolver> _effectContracts;
    private readonly Lazy<ContractBinder> _contractBinder;
    private readonly Lazy<ContractClauseInventoryBuilder> _contractClauses;
    private readonly Lazy<EffectiveContractSourceResolver> _contractSources;
    private readonly Lazy<ContractIntrinsicValidator> _contractIntrinsics;
    private readonly ConcurrentDictionary<IMethodSymbol, bool> _potentialCallPreconditions =
        new(SymbolEqualityComparer.Default);
    private readonly ConcurrentDictionary<IMethodSymbol, bool> _mayReachCallPrecondition =
        new(SymbolEqualityComparer.Default);
    private readonly ConcurrentDictionary<IMethodSymbol, Lazy<DirectCallReachability>> _directCallReachability =
        new(SymbolEqualityComparer.Default);
    private readonly ConcurrentDictionary<INamedTypeSymbol, DirectCallReachability> _typeInitializerReachability =
        new(SymbolEqualityComparer.Default);
    private readonly bool _hasContractApi;

    internal CompilerSemanticSession(Compilation compilation, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Compilation = ArgumentNullGuard.NotNull(compilation, nameof(compilation));
        _cancellationToken = cancellationToken;
        _hasContractApi = ContractApiSymbols.TryCreate(compilation) != null;
        _attributes = CreateLazy(() => ContractSelectionInventory.ForCompilation(compilation));
        _apiSpecs = CreateLazy(() => new ApiSpecResolver(ApiSpecTable.Default).Resolve(compilation));
        _effectContracts = CreateLazy(() => new ExternalEffectResolver(compilation, ApiSpecs));
        _contractClauses = CreateLazy(() => ContractClauseInventoryBuilder.ForCompilation(compilation));
        _contractSources = CreateLazy(() => EffectiveContractSourceResolver.ForCompilation(compilation, cancellationToken));
        _contractIntrinsics = CreateLazy(() => new ContractIntrinsicValidator(compilation));
        _contractBinder = CreateLazy(() => ContractBinder.CreateWithContractSources(compilation,
            GetValue(_contractClauses), GetValue(_contractSources)));
    }

    internal Compilation Compilation { get; }
    internal ContractSelectionInventory Attributes => GetValue(_attributes);
    internal ResolvedApiSpecTable ApiSpecs => GetValue(_apiSpecs);
    internal bool HasCreatedApiSpecs => _apiSpecs.IsValueCreated;

    internal static IMethodSymbol NormalizeMethod(IMethodSymbol method)
    {
        method = ArgumentNullGuard.NotNull(method, nameof(method));
        var normalized = method.ReducedFrom ?? method;
        return (normalized.PartialImplementationPart ?? normalized).OriginalDefinition;
    }

    internal EffectContractResolution ResolveEffectContract(IMethodSymbol method)
    {
        method = RepositoryParameterGuard.NotNull(method, nameof(method));
        return GetValue(_effectContracts).ResolveContract(method);
    }

    internal bool HasPotentialCallPreconditions(
        IMethodSymbol method)
    {
        method = RepositoryParameterGuard.NotNull(method, nameof(method));
        method = NormalizeMethod(method);
        return _potentialCallPreconditions.GetOrAdd(method, ComputeHasPotentialCallPreconditions);
    }

    private bool ComputeHasPotentialCallPreconditions(IMethodSymbol method)
    {
        var parameters = method.Parameters;
        for (var index = 0; index < parameters.Length; index++)
        {
            var attributes = parameters[index].GetAttributes();
            for (var attrIndex = 0; attrIndex < attributes.Length; attrIndex++)
            {
                var attribute = attributes[attrIndex];
                if (Attributes.IsClosedContract(attribute) || Attributes.IsRejectedClosedContract(attribute))
                {
                    return true;
                }
            }
        }

        if (method.MethodKind is not (
                MethodKind.Ordinary or
                MethodKind.Constructor or
                MethodKind.StaticConstructor or
                MethodKind.PropertyGet or
                MethodKind.PropertySet or
                MethodKind.EventAdd or
                MethodKind.EventRemove or
                MethodKind.LocalFunction or
                MethodKind.ExplicitInterfaceImplementation or
                MethodKind.UserDefinedOperator or
                MethodKind.Conversion))
        {
            return false;
        }

        if (method.DeclaringSyntaxReferences.IsEmpty && _hasContractApi && !GetValue(_contractSources).HasCompanions)
        {
            return false;
        }

        var binding = BindRequires(method);
        if (!binding.IsSuccess || binding.Contracts is not { } contracts)
        {
            return true;
        }

        var clauses = contracts.Clauses;
        for (var index = 0; index < clauses.Length; index++)
        {
            if (clauses[index].Kind == BoundContractKind.Requires)
            {
                return true;
            }
        }

        return false;
    }

    private readonly struct DirectCallReachability
    {
        internal DirectCallReachability(
            bool hasDirectPrecondition,
            ImmutableArray<IMethodSymbol> /* SPINT001: all values valid - callers pass initialized arrays */ sourceCallees)
        {
            HasDirectPrecondition = hasDirectPrecondition;
            SourceCallees = sourceCallees;
        }

        internal bool HasDirectPrecondition { get; }
        internal ImmutableArray<IMethodSymbol> SourceCallees { get; }
    }

    // Whether the callable or any same-assembly source body it may inline
    // reaches a callee with potential preconditions. False proves advisory
    // lowering cannot emit any SP0027 call precondition markers.
    internal bool MayReachCallPrecondition(
        IMethodSymbol method,
        SyntaxNode declaration,
        CancellationToken cancellationToken,
        ImmutableArray<IOperation> /* SPINT001: all values valid - default falls back to SemanticModel.GetOperation */ operationBlocks = default)
    {
        method = RepositoryParameterGuard.NotNull(method, nameof(method));
        declaration = RepositoryParameterGuard.NotNull(declaration, nameof(declaration));
        cancellationToken.ThrowIfCancellationRequested();
        var normalized = NormalizeMethod(method);
        if (_mayReachCallPrecondition.TryGetValue(normalized, out var cached))
        { return cached; }
        var visited = new HashSet<IMethodSymbol>(SymbolEqualityComparer.Default) { normalized };
        var direct = GetDirectCallReachability(normalized, declaration, operationBlocks, cancellationToken);
        var reached = direct.HasDirectPrecondition ||
            MaySourceCalleesReachPrecondition(direct.SourceCallees, visited, cancellationToken);
        if (reached)
        {
            _mayReachCallPrecondition[normalized] = true;
            return true;
        }
        // Every node in visited was explored completely without reaching any
        // precondition, so the entire closed subgraph is precondition-free.
        foreach (var item in visited)
        { _mayReachCallPrecondition[item] = false; }
        return false;
    }

    private bool MaySourceCalleesReachPrecondition(
        ImmutableArray<IMethodSymbol> callees,
        HashSet<IMethodSymbol> visited,
        CancellationToken cancellationToken)
    {
        for (var index = 0; index < callees.Length; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var target = callees[index];
            if (_mayReachCallPrecondition.TryGetValue(target, out var known))
            {
                if (known)
                { return true; }
                continue;
            }
            if (!visited.Add(target))
            { continue; }
            var direct = GetDirectCallReachability(target, target.DeclaringSyntaxReferences[0].GetSyntax(cancellationToken), default, cancellationToken);
            if (direct.HasDirectPrecondition ||
                MaySourceCalleesReachPrecondition(direct.SourceCallees, visited, cancellationToken))
            {
                _mayReachCallPrecondition[target] = true;
                return true;
            }
        }
        return false;
    }

    private DirectCallReachability GetDirectCallReachability(
        IMethodSymbol normalized,
        SyntaxNode declaration,
        ImmutableArray<IOperation> operationBlocks,
        CancellationToken cancellationToken)
    {
        if (_directCallReachability.TryGetValue(normalized, out var existing))
        { return existing.Value; }
        var created = new Lazy<DirectCallReachability>(() =>
        {
            HashSet<IMethodSymbol>? seen = null;
            ImmutableArray<IMethodSymbol>.Builder? callees = null;
            var hasDirect = !operationBlocks.IsDefaultOrEmpty
                ? CollectOperationBlocksReachability(operationBlocks, ref seen, ref callees, cancellationToken)
                : CollectDeclarationReachability(declaration, ref seen, ref callees, cancellationToken);
            return hasDirect
                ? new DirectCallReachability(hasDirectPrecondition: true, [])
                : new DirectCallReachability(hasDirectPrecondition: false, callees == null ? [] : callees.ToImmutable());
        }, LazyThreadSafetyMode.ExecutionAndPublication);
        return _directCallReachability.GetOrAdd(normalized, created).Value;
    }

    private bool CollectOperationBlocksReachability(
        ImmutableArray<IOperation> operationBlocks,
        ref HashSet<IMethodSymbol>? seen,
        ref ImmutableArray<IMethodSymbol>.Builder? callees,
        CancellationToken cancellationToken)
    {
        for (var index = 0; index < operationBlocks.Length; index++)
        {
            if (CollectOperationNodeReachability(operationBlocks[index], ref seen, ref callees, cancellationToken))
            { return true; }
        }
        return false;
    }

    private bool CollectDeclarationReachability(
        SyntaxNode declaration,
        ref HashSet<IMethodSymbol>? seen,
        ref ImmutableArray<IMethodSymbol>.Builder? callees,
        CancellationToken cancellationToken,
        bool includeTypeInitializers = true)
    {
        if (!Compilation.ContainsSyntaxTree(declaration.SyntaxTree))
        { return false; }
        var model = CompilationModelProvider.GetSemanticModel(Compilation, declaration.SyntaxTree);
        var root = model.GetOperation(declaration, cancellationToken);
        return root != null && CollectOperationNodeReachability(root, ref seen, ref callees, cancellationToken, includeTypeInitializers);
    }

    private bool CollectOperationNodeReachability(
        IOperation operation,
        ref HashSet<IMethodSymbol>? seen,
        ref ImmutableArray<IMethodSymbol>.Builder? callees,
        CancellationToken cancellationToken,
        bool includeTypeInitializers = true)
    {
        cancellationToken.ThrowIfCancellationRequested();
        switch (operation)
        {
            case IInvocationOperation invocation:
                if (RecordDirectTarget(invocation.TargetMethod, ref seen, ref callees))
                { return true; }
                break;
            case IObjectCreationOperation { Constructor: { } constructor }:
                if (RecordDirectTarget(constructor, ref seen, ref callees) ||
                    includeTypeInitializers && CollectTypeInitializersReachability(constructor.ContainingType, ref seen, ref callees, cancellationToken))
                { return true; }
                break;
            case IPropertyReferenceOperation { Property: var property }:
                if (property.GetMethod is { } getter && RecordDirectTarget(getter, ref seen, ref callees) ||
                    property.SetMethod is { } setter && RecordDirectTarget(setter, ref seen, ref callees))
                { return true; }
                break;
            default:
                var opMethod = operation switch
                {
                    IBinaryOperation binary => binary.OperatorMethod,
                    IUnaryOperation unary => unary.OperatorMethod,
                    IConversionOperation conversion => conversion.OperatorMethod,
                    IIncrementOrDecrementOperation increment => increment.OperatorMethod,
                    ICompoundAssignmentOperation compound => compound.OperatorMethod,
                    _ => null
                };
                if (opMethod != null && RecordDirectTarget(opMethod, ref seen, ref callees))
                { return true; }
                break;
        }
        foreach (var child in operation.ChildOperations)
        {
            if (CollectOperationNodeReachability(child, ref seen, ref callees, cancellationToken, includeTypeInitializers))
            { return true; }
        }
        return false;
    }

    private bool RecordDirectTarget(
        IMethodSymbol candidate,
        ref HashSet<IMethodSymbol>? seen,
        ref ImmutableArray<IMethodSymbol>.Builder? callees)
    {
        var target = NormalizeMethod(candidate);
        if (HasPotentialCallPreconditions(target))
        { return true; }
        if (SymbolEqualityComparer.Default.Equals(target.ContainingAssembly, Compilation.Assembly) &&
            target.DeclaringSyntaxReferences.Length == 1 &&
            (seen ??= new HashSet<IMethodSymbol>(SymbolEqualityComparer.Default)).Add(target))
        { (callees ??= ImmutableArray.CreateBuilder<IMethodSymbol>()).Add(target); }
        return false;
    }

    private bool CollectTypeInitializersReachability(
        INamedTypeSymbol type,
        ref HashSet<IMethodSymbol>? seen,
        ref ImmutableArray<IMethodSymbol>.Builder? callees,
        CancellationToken cancellationToken)
    {
        if (!SymbolEqualityComparer.Default.Equals(type.ContainingAssembly, Compilation.Assembly))
        { return false; }
        var normalizedType = type.OriginalDefinition;
        if (!_typeInitializerReachability.TryGetValue(normalizedType, out var summary))
        {
            HashSet<IMethodSymbol>? typeSeen = null;
            ImmutableArray<IMethodSymbol>.Builder? typeCallees = null;
            var hasDirect = false;
            foreach (var member in normalizedType.GetMembers())
            {
                if (member.IsStatic || member is not (IFieldSymbol or IPropertySymbol))
                { continue; }
                foreach (var reference in member.DeclaringSyntaxReferences)
                {
                    var syntax = reference.GetSyntax(cancellationToken);
                    SyntaxNode? initializer = syntax switch
                    {
                        VariableDeclaratorSyntax field => field.Initializer?.Value,
                        PropertyDeclarationSyntax property => property.Initializer?.Value,
                        _ => null
                    };
                    if (initializer != null && CollectDeclarationReachability(initializer, ref typeSeen, ref typeCallees, cancellationToken, includeTypeInitializers: false))
                    {
                        hasDirect = true;
                        break;
                    }
                }
                if (hasDirect)
                { break; }
            }
            summary = hasDirect
                ? new DirectCallReachability(hasDirectPrecondition: true, [])
                : new DirectCallReachability(hasDirectPrecondition: false, typeCallees == null ? [] : typeCallees.ToImmutable());
            _typeInitializerReachability.TryAdd(normalizedType, summary);
        }
        if (summary.HasDirectPrecondition)
        { return true; }
        for (var index = 0; index < summary.SourceCallees.Length; index++)
        {
            var target = summary.SourceCallees[index];
            if ((seen ??= new HashSet<IMethodSymbol>(SymbolEqualityComparer.Default)).Add(target))
            { (callees ??= ImmutableArray.CreateBuilder<IMethodSymbol>()).Add(target); }
        }
        return false;
    }

    internal ContractClauseInventory GetContractClauses(IMethodSymbol method)
    {
        method = RepositoryParameterGuard.NotNull(method, nameof(method));
        return GetValue(_contractClauses).Create(
            method,
            implementationBody: null,
            cancellationToken: _cancellationToken);
    }

    internal EffectiveContractSourceResolution ResolveContractSource(
        IMethodSymbol method)
    {
        method = RepositoryParameterGuard.NotNull(method, nameof(method));
        return GetValue(_contractSources).Resolve(
            method,
            implementationBody: null,
            cancellationToken: _cancellationToken);
    }

    // The companion member a ContractFor companion declares for method, if any.
    internal IMethodSymbol? ResolveCompanionMember(IMethodSymbol method)
    {
        method = RepositoryParameterGuard.NotNull(method, nameof(method));
        var resolution = ResolveContractSource(method);
        return resolution.UsesCompanion ? resolution.Source : null;
    }

    internal bool IsContractCompanion(IMethodSymbol method)
    {
        _cancellationToken.ThrowIfCancellationRequested();
        method = ArgumentNullGuard.NotNull(method, nameof(method));
        return ContractForSymbolMatcher.IsCompanionType(
            GetValue(_contractSources).Companions,
            method.ContainingType);
    }

    internal ContractBindingResult BindRequires(IMethodSymbol method)
    {
        method = RepositoryParameterGuard.NotNull(method, nameof(method));
        return GetValue(_contractBinder).BindRequires(
            method,
            _cancellationToken);
    }

    internal bool HasRejectedMetadataPrecondition(IMethodSymbol method)
    {
        method = RepositoryParameterGuard.NotNull(method, nameof(method));
        method = NormalizeMethod(method);
        return method.DeclaringSyntaxReferences.IsEmpty &&
            method.Parameters.Any(parameter =>
                parameter.GetAttributes().Any(attribute =>
                    attribute is null ? throw new System.ArgumentNullException(nameof(attribute)) : (Attributes.IsRejectedClosedContract(attribute))));
    }

    internal ImmutableArray<ContractIntrinsicViolation> GetContractIntrinsicViolations(
        ContractClauseInventory inventory)
    {
        inventory = ArgumentNullGuard.NotNull(inventory, nameof(inventory));
        if (inventory.HasFastEmptyOwnedBody(inventory.Callable, out _) &&
            inventory.Callable.MethodKind != MethodKind.Constructor)
        {
            return [];
        }
        var body = inventory.ImplementationBody;
        if (inventory.Callable.MethodKind == MethodKind.Constructor)
        {
            for (var operation = body; operation != null; operation = operation.Parent)
            {
                if (operation is IConstructorBodyOperation &&
                    operation.Syntax is ConstructorDeclarationSyntax { Initializer: not null })
                {
                    body = operation;
                    break;
                }
            }
        }
        return GetContractIntrinsicViolations(
            inventory.Callable,
            body);
    }

    internal ImmutableArray<ContractIntrinsicViolation> GetContractIntrinsicViolations(
        IMethodSymbol callable,
        IOperation? body)
    {
        return GetValue(_contractIntrinsics).Validate(
            callable,
            body,
            includeNestedCallables: true);
    }

    internal ImmutableArray<ContractIntrinsicViolation> GetMemberInitializerContractIntrinsicViolations(
        IOperation initializer)
    {
        return GetValue(_contractIntrinsics).ValidateMemberInitializer(initializer);
    }

    private Lazy<T> CreateLazy<T>(Func<T> valueFactory)
    {
        return new Lazy<T>(
            () =>
            {
                _cancellationToken.ThrowIfCancellationRequested();
                var value = valueFactory();
                _cancellationToken.ThrowIfCancellationRequested();
                return value;
            },
            LazyThreadSafetyMode.ExecutionAndPublication);
    }

    private T GetValue<T>(Lazy<T> value)
    {
        _cancellationToken.ThrowIfCancellationRequested();
        return value.Value;
    }
}
