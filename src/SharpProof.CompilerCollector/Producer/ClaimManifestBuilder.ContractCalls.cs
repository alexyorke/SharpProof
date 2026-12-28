// This census runs only in the build-time compiler collector.
namespace SharpProof.CompilerCollector;

// Finds the source calls whose callee declares a precondition the compiler can
// see: the callers that may need a claim, and the sites a pass does not cover.
// Where every such callee can only be called by spelling its name, only those
// nodes are bound and a body that names none stays unbound. Otherwise every
// operation is examined (see ClaimManifestBuilder.UnspelledCalls.cs).
internal sealed partial class ClaimManifestBuilder
{
    private sealed record PreconditionCallNames(ImmutableHashSet<string> Names, bool Constructors, bool Unspelled,
        ImmutableHashSet<IMethodSymbol> BinaryOperators)
    {
        public ImmutableHashSet<string> Names { get; init; } = Names ?? throw new ArgumentNullException(nameof(Names));
        public ImmutableHashSet<IMethodSymbol> BinaryOperators { get; init; } = BinaryOperators ?? throw new ArgumentNullException(nameof(BinaryOperators));
    }

    private ClaimManifestBuildResult WithContractCalls(ClaimManifestBuildResult result)
    {
        if (!ContractsEnabled || CollectPreconditionCallNames(result.Targets) is not { } calls)
        { return result; }
        var preconditions = ImmutableDictionary.CreateBuilder<IMethodSymbol, bool>(SymbolEqualityComparer.Default);
        var seen = ImmutableHashSet.CreateBuilder<IMethodSymbol>(SymbolEqualityComparer.Default);
        var callers = ImmutableArray.CreateBuilder<ManifestCallableTarget>();
        var sites = ImmutableHashSet.CreateBuilder<WorkerSourceLocation>();
        var bound = ImmutableArray.CreateBuilder<SyntaxNode>();
        foreach (var tree in _compilation.SyntaxTrees)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var remainingNodes = int.MaxValue;
            // Semantic-model creation binds every nested local function; a tree
            // too deep to walk here would exhaust Roslyn's binder stack there.
            if (!TryCollectPotentialSyntax(tree.GetRoot(cancellationToken), ref remainingNodes, out var nodes, maximumNodes: int.MaxValue))
            { continue; }
            SemanticModel? model = null;
            var walked = new HashSet<SyntaxNode>();
            foreach (var node in nodes)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var visualBasic = tree.Options.Language == LanguageNames.VisualBasic;
                if (visualBasic ? !SharpProof.Compiler.Semantics.VisualBasicBinding.IsOperationRoot(node) : !calls.Unspelled && !MayCallPrecondition(node, calls))
                { continue; }
                model ??= SharpProof.Frontend.Host.CompilationModelProvider.GetSemanticModel(_compilation, tree);
                bound.Add(node);
                if (model.GetOperation(node, cancellationToken) is not { } operation)
                { continue; }
                if (!visualBasic && !calls.Unspelled)
                {
                    if (CallsPrecondition(operation, calls, preconditions))
                    { Record(model, operation); }
                    continue;
                }
                while (operation.Parent is { } parent)
                { operation = parent; }
                if (!walked.Add(operation.Syntax))
                { continue; }
                foreach (var child in operation.DescendantsAndSelf())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (CallsPrecondition(child, calls, preconditions) ||
                        !visualBasic && UnspelledCallees(child, model).Any(callee => Has(callee, calls, preconditions)))
                    { Record(model, child); }
                }
            }
        }
        return result with
        {
            ContractCallers = callers.ToImmutable(),
            PreconditionCallSites = [.. sites],
            BoundCallSyntax = bound.ToImmutable()
        };

        void Record(SemanticModel model, IOperation operation)
        {
            sites.Add(CallSite(operation));
            // Converting a method group calls nothing, so no claim can check it and its
            // body needs no lowering for one.
            if (operation is not IMethodReferenceOperation && CallRoot(model, operation.Syntax) is { } root &&
                !result.Targets.ContainsKey(root) && seen.Add(root) && IsCallRoot(root))
            { callers.Add(CreateContractCaller(root)); }
        }
    }

    // Null when nothing the compiler can see declares a precondition.
    private PreconditionCallNames? CollectPreconditionCallNames(ImmutableDictionary<IMethodSymbol, ManifestCallableTarget> selected)
    {
        var names = ImmutableHashSet.CreateBuilder<string>(StringComparer.Ordinal);
        var constructors = false;
        var unspelled = false;
        var operators = ImmutableHashSet.CreateBuilder<IMethodSymbol>(SymbolEqualityComparer.Default);
        var callees = selected.Values
            .Where(static target => target.Entry.Assumptions.Any(static assumption => assumption.Kind == WorkerAssumptionKind.Precondition))
            .Select(static target => target.Method);
        foreach (var callee in callees.Concat(MetadataPreconditionCallees()).Concat(ContractExports.Callees(_compilation, cancellationToken)))
        {
            cancellationToken.ThrowIfCancellationRequested();
            unspelled |= MayBeCalledUnspelled(callee);
            if (callee.MethodKind == MethodKind.Constructor)
            {
                constructors = true;
                names.Add(callee.ContainingType.Name);
            }
            else if (callee is { MethodKind: MethodKind.UserDefinedOperator, Parameters.Length: 2, DeclaringSyntaxReferences.IsEmpty: true })
            { operators.Add(callee.OriginalDefinition); }
            else
            { names.Add(callee.AssociatedSymbol?.Name ?? callee.Name); }
        }
        if (names.Count == 0 && !unspelled)
        { return null; }
        // An alias renames a constructor's type at the call.
        foreach (var tree in _compilation.SyntaxTrees)
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var alias in tree.GetRoot(cancellationToken).DescendantNodes(static node => node is CompilationUnitSyntax or BaseNamespaceDeclarationSyntax).OfType<UsingDirectiveSyntax>())
            {
                if (alias.Alias is { } declared && alias.Name is { } target && names.Contains(RightmostName(target)))
                { names.Add(declared.Name.Identifier.ValueText); }
            }
        }
        return new(names.ToImmutable(), constructors, unspelled, operators.ToImmutable());
    }

    // Parameter attributes are all a referenced assembly keeps: the compiler
    // removes its Contract.Requires calls from the binary.
    private IEnumerable<IMethodSymbol> MetadataPreconditionCallees()
    {
        foreach (var assembly in _compilation.SourceModule.ReferencedAssemblySymbols)
        {
            if (!assembly.Modules.Any(static module => module.ReferencedAssemblySymbols.Any(static reference => reference.Identity.Name == "SharpProof.Attributes")))
            { continue; }
            var pending = ImmutableStack<INamespaceOrTypeSymbol>.Empty.Push(assembly.GlobalNamespace);
            while (!pending.IsEmpty)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var owner = pending.Peek();
                pending = pending.Pop();
                foreach (var member in owner.GetMembers())
                {
                    if (member is INamespaceOrTypeSymbol nested)
                    { pending = pending.Push(nested); }
                    else if (member is IMethodSymbol method && method.Parameters.Any(parameter => parameter.GetAttributes().Any(_attributes.IsClosedContract)))
                    { yield return method; }
                }
            }
        }
    }

    private static bool MayCallPrecondition(SyntaxNode node, PreconditionCallNames calls)
    {
        return node switch
        {
            InvocationExpressionSyntax invocation => invocation.Expression switch
            {
                SimpleNameSyntax name => calls.Names.Contains(name.Identifier.ValueText),
                MemberAccessExpressionSyntax access => calls.Names.Contains(access.Name.Identifier.ValueText),
                var called => called is MemberBindingExpressionSyntax binding && calls.Names.Contains(binding.Name.Identifier.ValueText)
            },
            ObjectCreationExpressionSyntax { Type: NameSyntax type } => calls.Names.Contains(RightmostName(type)),
            ImplicitObjectCreationExpressionSyntax or ConstructorInitializerSyntax => calls.Constructors,
            // `?.Name`: the name alone binds to no property reference.
            MemberBindingExpressionSyntax property => calls.Names.Contains(property.Name.Identifier.ValueText) && property.Parent is not InvocationExpressionSyntax,
            MemberAccessExpressionSyntax property => calls.Names.Contains(property.Name.Identifier.ValueText) && property.Parent is not InvocationExpressionSyntax,
            SimpleNameSyntax property => calls.Names.Contains(property.Identifier.ValueText) &&
                property.Parent is not (InvocationExpressionSyntax or MemberAccessExpressionSyntax or MemberBindingExpressionSyntax),
            _ => false
        };
    }

    private static string RightmostName(NameSyntax name)
    {
        return name switch
        {
            QualifiedNameSyntax qualified => qualified.Right.Identifier.ValueText,
            AliasQualifiedNameSyntax alias => alias.Name.Identifier.ValueText,
            // Every other name is a simple one.
            _ => ((SimpleNameSyntax)name).Identifier.ValueText
        };
    }

    private bool CallsPrecondition(IOperation operation, PreconditionCallNames calls, ImmutableDictionary<IMethodSymbol, bool>.Builder known)
    {
        return operation switch
        {
            IInvocationOperation invocation => Has(invocation.TargetMethod, calls, known),
            // A delegate made from the method can be invoked where no claim is raised.
            IMethodReferenceOperation reference => Has(reference.Method, calls, known),
            // Overloads share a token. Count only the bound member, including
            // a lifted use that lowering will leave unchecked.
            IBinaryOperation { OperatorMethod: { } method } => calls.BinaryOperators.Contains(method.OriginalDefinition) || Has(method, calls, known),
            IObjectCreationOperation { Constructor: { } constructor } => Has(constructor, calls, known),
            IPropertyReferenceOperation property => property.Property.GetMethod is { } getter && Has(getter, calls, known) ||
                property.Property.SetMethod is { } setter && Has(setter, calls, known),
            _ => false
        };
    }

    private bool Has(IMethodSymbol method, PreconditionCallNames calls, ImmutableDictionary<IMethodSymbol, bool>.Builder known)
    {
        // The session answers "may have one" for a call it cannot bind, such as a
        // delegate's Invoke. Only a callee named like a known one is asked.
        if (calls.Unspelled && !calls.BinaryOperators.Contains(method.OriginalDefinition) && !calls.Names.Contains(method.MethodKind == MethodKind.Constructor
                ? method.ContainingType.Name : method.AssociatedSymbol?.Name ?? method.Name))
        { return false; }
        if (!known.TryGetValue(method, out var result))
        {
            result = HasPotentialCallPreconditions(method);
            known.Add(method, result);
        }
        return result;
    }

    // A callee whose preconditions the compiler can see, or whose project
    // exported Requires for it. A call to an exported callee that attaches no
    // claim (dispatched, incomplete or not importable) is counted unchecked.
    private bool HasPotentialCallPreconditions(IMethodSymbol method)
    {
        return _effectSession.HasPotentialCallPreconditions(method) || ContractExports.Covers(method);
    }

    // Matches the site a call-precondition claim records, which for a setter
    // is the assignment.
    private WorkerSourceLocation CallSite(IOperation operation)
    {
        var site = operation.Parent is ISimpleAssignmentOperation assignment && ReferenceEquals(assignment.Target, operation)
            ? assignment.Syntax : operation.Syntax;
        return ToSourceLocation(site.GetLocation());
    }

    private IMethodSymbol? CallRoot(SemanticModel model, SyntaxNode node)
    {
        var symbol = model.GetEnclosingSymbol(node.SpanStart, cancellationToken);
        while (symbol is IMethodSymbol { MethodKind: MethodKind.AnonymousFunction or MethodKind.LocalFunction })
        { symbol = symbol.ContainingSymbol; }
        return symbol is IMethodSymbol method ? ContractClauseInventoryBuilder.NormalizeCallable(method) : null;
    }

    // Lambdas and local functions are not roots: giving them manifest identity
    // would renumber their siblings.
    private bool IsCallRoot(IMethodSymbol method)
    {
        var seed = CreateSeed(method);
        return method.MethodKind is MethodKind.Ordinary or MethodKind.Constructor or MethodKind.ExplicitInterfaceImplementation &&
            seed.Declaration is { } declaration &&
            (declaration is MethodDeclarationSyntax or ConstructorDeclarationSyntax &&
             declaration is BaseMethodDeclarationSyntax member && (member.Body != null || member.ExpressionBody != null) ||
             declaration.Language == LanguageNames.VisualBasic && method.MethodKind == MethodKind.Ordinary &&
             seed.Model?.GetOperation(declaration, cancellationToken) is IBlockOperation) &&
            CallableSubset.IsSupported(method, declaration, allowAsync: true, allowRefLikeInputs: true) &&
            !ContractForSymbolMatcher.IsCompanionType(_contractSources.Companions, method.ContainingType);
    }

    private ManifestCallableTarget CreateContractCaller(IMethodSymbol method)
    {
        var seed = CreateSeed(method);
        var entry = new WorkerCallableManifestEntry
        {
            CallableId = SemanticClaimIdentity.CreateCallableId(seed.Method),
            SelectedFeatures = [WorkerSelectedFeature.Contracts],
            SelectionReasons = [WorkerSelectionReason.DiscoveredCallPrecondition],
            Location = ToSourceLocation(CallableLocation(seed.Method, seed.Declaration))
        };
        return new ManifestCallableTarget(seed.Method, seed.Declaration, seed.Model, entry, [], [], true);
    }
}
