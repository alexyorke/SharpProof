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

    internal CompilerSemanticSession(Compilation compilation, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Compilation = ArgumentNullGuard.NotNull(compilation, nameof(compilation));
        _cancellationToken = cancellationToken;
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
        if (method.Parameters.Any(parameter => parameter.GetAttributes().Any(attribute =>
                attribute is null ? throw new System.ArgumentNullException(nameof(attribute)) : (Attributes.IsClosedContract(attribute) || Attributes.IsRejectedClosedContract(attribute)))))
        {
            return true;
        }

        var binding = BindRequires(method);
        return !binding.IsSuccess ||
            binding.Contracts is not { } contracts ||
            contracts.Clauses.Any(static clause =>
                clause.Kind == BoundContractKind.Requires);
    }

    // Whether the callable or any same-assembly source body it may inline
    // reaches a callee with potential preconditions. False proves advisory
    // lowering cannot emit any SP0027 call precondition markers.
    internal bool MayReachCallPrecondition(
        IMethodSymbol method,
        SyntaxNode declaration,
        CancellationToken cancellationToken)
    {
        method = RepositoryParameterGuard.NotNull(method, nameof(method));
        declaration = RepositoryParameterGuard.NotNull(declaration, nameof(declaration));
        cancellationToken.ThrowIfCancellationRequested();
        var normalized = NormalizeMethod(method);
        if (_mayReachCallPrecondition.TryGetValue(normalized, out var cached))
        { return cached; }
        var visiting = new HashSet<IMethodSymbol>(SymbolEqualityComparer.Default) { normalized };
        return ComputeMayReachCallPrecondition(normalized, declaration, visiting, out _, cancellationToken);
    }

    private bool ComputeMayReachCallPrecondition(
        IMethodSymbol normalized,
        SyntaxNode declaration,
        HashSet<IMethodSymbol> visiting,
        out bool sawCycle,
        CancellationToken cancellationToken)
    {
        sawCycle = false;
        cancellationToken.ThrowIfCancellationRequested();
        var result = ScanDeclarationForPreconditions(declaration, visiting, ref sawCycle, cancellationToken);
        if (result || !sawCycle)
        { _mayReachCallPrecondition[normalized] = result; }
        return result;
    }

    private bool ScanDeclarationForPreconditions(
        SyntaxNode declaration,
        HashSet<IMethodSymbol> visiting,
        ref bool sawCycle,
        CancellationToken cancellationToken)
    {
        if (!Compilation.ContainsSyntaxTree(declaration.SyntaxTree))
        { return false; }
        var model = CompilationModelProvider.GetSemanticModel(Compilation, declaration.SyntaxTree);
        var root = model.GetOperation(declaration, cancellationToken);
        return root != null && ScanOperationForPreconditions(root, visiting, ref sawCycle, cancellationToken);
    }

    private bool ScanOperationForPreconditions(
        IOperation root,
        HashSet<IMethodSymbol> visiting,
        ref bool sawCycle,
        CancellationToken cancellationToken)
    {
        foreach (var operation in root.DescendantsAndSelf())
        {
            cancellationToken.ThrowIfCancellationRequested();
            switch (operation)
            {
                case IInvocationOperation invocation:
                    if (MayTargetReachPrecondition(invocation.TargetMethod, visiting, ref sawCycle, cancellationToken))
                    { return true; }
                    break;
                case IObjectCreationOperation { Constructor: { } constructor }:
                    if (MayTargetReachPrecondition(constructor, visiting, ref sawCycle, cancellationToken) ||
                        MayTypeInitializersReachPrecondition(constructor.ContainingType, visiting, ref sawCycle, cancellationToken))
                    { return true; }
                    break;
                case IPropertyReferenceOperation { Property: var property }:
                    if (property.GetMethod is { } getter && MayTargetReachPrecondition(getter, visiting, ref sawCycle, cancellationToken) ||
                        property.SetMethod is { } setter && MayTargetReachPrecondition(setter, visiting, ref sawCycle, cancellationToken))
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
                    if (opMethod != null && MayTargetReachPrecondition(opMethod, visiting, ref sawCycle, cancellationToken))
                    { return true; }
                    break;
            }
        }
        return false;
    }

    private bool MayTargetReachPrecondition(
        IMethodSymbol candidate,
        HashSet<IMethodSymbol> visiting,
        ref bool sawCycle,
        CancellationToken cancellationToken)
    {
        var target = NormalizeMethod(candidate);
        if (HasPotentialCallPreconditions(target))
        { return true; }
        if (_mayReachCallPrecondition.TryGetValue(target, out var known))
        { return known; }
        if (!SymbolEqualityComparer.Default.Equals(target.ContainingAssembly, Compilation.Assembly) ||
            target.DeclaringSyntaxReferences.Length != 1)
        { return false; }
        if (!visiting.Add(target))
        {
            sawCycle = true;
            return false;
        }
        try
        {
            var reference = target.DeclaringSyntaxReferences[0];
            var reached = ComputeMayReachCallPrecondition(target, reference.GetSyntax(cancellationToken), visiting, out var childCycle, cancellationToken);
            sawCycle |= childCycle;
            return reached;
        }
        finally
        {
            visiting.Remove(target);
        }
    }

    private bool MayTypeInitializersReachPrecondition(
        INamedTypeSymbol type,
        HashSet<IMethodSymbol> visiting,
        ref bool sawCycle,
        CancellationToken cancellationToken)
    {
        if (!SymbolEqualityComparer.Default.Equals(type.ContainingAssembly, Compilation.Assembly))
        { return false; }
        foreach (var member in type.GetMembers())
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
                if (initializer != null && ScanDeclarationForPreconditions(initializer, visiting, ref sawCycle, cancellationToken))
                { return true; }
            }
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
