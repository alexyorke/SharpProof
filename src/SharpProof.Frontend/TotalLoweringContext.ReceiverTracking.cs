namespace SharpProof.Frontend;

internal sealed partial class TotalLoweringContext
{
    private HashSet<ISymbol>? _entryNullableDefaultComparers;
    private HashSet<ISymbol>? _nullableDefaultComparers;
    private HashSet<CaptureId>? _nullableDefaultComparerCaptures;

    private Dictionary<ISymbol, IArrayTypeSymbol>? _arrayReceivers;
    private Dictionary<CaptureId, IArrayTypeSymbol>? _arrayCaptures;
    private Dictionary<ITypeSymbol, ITypeSymbol>? _receiverElements;
    private Dictionary<ITypeParameterSymbol, ITypeSymbol>? _runtimeTypeArguments;

    private List<ISymbol>? _entryNullableDefaultComparerOrder;
    private List<ITypeSymbol>? _receiverElementOrder;

    internal bool HasCallerSpecialization { get; private set; }

    internal void TrackArrayReceivers(ControlFlowGraph graph)
    {
        graph = RepositoryParameterGuard.NotNull(graph, nameof(graph));
        if (!TrackingBases(graph).Arrays && (_arrayReceivers == null || _arrayReceivers.Count == 0) &&
            (_arrayCaptures == null || _arrayCaptures.Count == 0))
        { return; }
        var inventory = CollectReceiverDefinitions(FactsOf(graph), excludeRefDeclarators: false);
        var definitions = inventory.Definitions;
        var definitionOrder = inventory.DefinitionOrder;
        var captures = inventory.Captures;
        var captureOrder = inventory.CaptureOrder;
        var excluded = inventory.Excluded;
        var remaining = 4096;
        foreach (var definitionKey in definitionOrder)
        {
            var pair = new KeyValuePair<ISymbol, ImmutableArray<IOperation>.Builder>(definitionKey, definitions[definitionKey]);
            if (pair.Key is ILocalSymbol { RefKind: RefKind.None } local && IsArrayInterface(local.Type) &&
                !excluded.Contains(local) && ResolveDefinitions(pair.Value, 0) is { } array)
            { (_arrayReceivers ??= new Dictionary<ISymbol, IArrayTypeSymbol>(SymbolEqualityComparer.Default))[local] = array; }
        }
        foreach (var captureKey in captureOrder)
        {
            var pair = new KeyValuePair<CaptureId, ImmutableArray<IOperation>.Builder>(captureKey, captures[captureKey]);
            if (ResolveDefinitions(pair.Value, 0) is { } array)
            { (_arrayCaptures ??= [])[pair.Key] = array; }
        }

        IArrayTypeSymbol? ResolveDefinitions(ImmutableArray<IOperation>.Builder values, int depth)
        {
            IArrayTypeSymbol? result = null;
            foreach (var value in values)
            {
                var array = Resolve(value, depth + 1);
                if (array == null || result != null && !SymbolEqualityComparer.Default.Equals(result, array))
                { return null; }
                result = array;
            }
            return result;
        }

        IArrayTypeSymbol? Resolve(IOperation operation, int depth)
        {
            if (depth > 64 || --remaining < 0)
            { return null; }
            if (operation is IConversionOperation { OperatorMethod: null } conversion &&
                (conversion.Conversion.IsIdentity || conversion.Conversion.IsReference && IsArrayInterface(conversion.Type)))
            {
                var array = Resolve(conversion.Operand, depth + 1);
                return conversion.Conversion.IsIdentity || MatchesInterface(conversion.Type, array) ? array : null;
            }
            if (Symbol(operation) is { } symbol)
            {
                if (excluded.Contains(symbol))
                { return null; }
                if (symbol is IParameterSymbol)
                { return ConcreteArray(operation); }
                if (definitions.TryGetValue(symbol, out var values))
                { return ResolveDefinitions(values, depth + 1); }
            }
            if (operation is IFlowCaptureReferenceOperation capture && captures.TryGetValue(capture.Id, out var captured))
            { return ResolveDefinitions(captured, depth + 1); }
            return ConcreteArray(operation);
        }
    }

    private HashSet<ISymbol>? _defaultComparers;
    private HashSet<CaptureId>? _defaultComparerCaptures;

    internal void TrackDefaultComparers(ControlFlowGraph graph)
    {
        graph = RepositoryParameterGuard.NotNull(graph, nameof(graph));
        if ((_defaultComparers == null || _defaultComparers.Count == 0) &&
            (_entryNullableDefaultComparers == null || _entryNullableDefaultComparers.Count == 0) &&
            !TrackingBases(graph).Comparers)
        { return; }
        var inventory = CollectReceiverDefinitions(FactsOf(graph), excludeRefDeclarators: true);
        var definitions = inventory.Definitions;
        var definitionOrder = inventory.DefinitionOrder;
        var captures = inventory.Captures;
        var captureOrder = inventory.CaptureOrder;
        var excluded = inventory.Excluded;
        var remaining = 4096;
        foreach (var definitionKey in definitionOrder)
        {
            var pair = new KeyValuePair<ISymbol, ImmutableArray<IOperation>.Builder>(definitionKey, definitions[definitionKey]);
            if (pair.Key is ILocalSymbol { RefKind: RefKind.None } local &&
                !excluded.Contains(local) && ResolveDefinitions(pair.Value, 0))
            { (_defaultComparers ??= new HashSet<ISymbol>(SymbolEqualityComparer.Default)).Add(local); }
        }
        foreach (var captureKey in captureOrder)
        {
            var pair = new KeyValuePair<CaptureId, ImmutableArray<IOperation>.Builder>(captureKey, captures[captureKey]);
            if (ResolveDefinitions(pair.Value, 0))
            { (_defaultComparerCaptures ??= []).Add(pair.Key); }
        }

        var resolvingNullable = EmptySymbolSet.Default.ToBuilder();
        if (_entryNullableDefaultComparerOrder != null)
        {
            foreach (var parameter in _entryNullableDefaultComparerOrder)
            {
                if (ResolveNullableSymbol(parameter, 0))
                { (_nullableDefaultComparers ??= new HashSet<ISymbol>(SymbolEqualityComparer.Default)).Add(parameter); }
            }
        }
        foreach (var definitionKey in definitionOrder)
        {
            var pair = new KeyValuePair<ISymbol, ImmutableArray<IOperation>.Builder>(definitionKey, definitions[definitionKey]);
            if (pair.Key is ILocalSymbol { RefKind: RefKind.None } local && IsIntegerComparerType(local.Type) &&
                ResolveNullableSymbol(local, 0))
            { (_nullableDefaultComparers ??= new HashSet<ISymbol>(SymbolEqualityComparer.Default)).Add(local); }
        }
        foreach (var captureKey in captureOrder)
        {
            var pair = new KeyValuePair<CaptureId, ImmutableArray<IOperation>.Builder>(captureKey, captures[captureKey]);
            if (ResolveNullableDefinitions(pair.Value, 0))
            { (_nullableDefaultComparerCaptures ??= []).Add(pair.Key); }
        }

        bool ResolveNullableSymbol(ISymbol symbol, int depth)
        {
            if (depth > 64 || --remaining < 0 || excluded.Contains(symbol))
            { return false; }
            var entryKnown = _entryNullableDefaultComparers != null && _entryNullableDefaultComparers.Contains(symbol);
            if (symbol is IParameterSymbol && !entryKnown)
            { return false; }
            if (!resolvingNullable.Add(symbol))
            { return entryKnown; }
            var result = definitions.TryGetValue(symbol, out var writes)
                ? ResolveNullableDefinitions(writes, depth + 1) : entryKnown;
            resolvingNullable.Remove(symbol);
            return result;
        }

        bool ResolveNullableDefinitions(ImmutableArray<IOperation>.Builder values, int depth)
        {
            return values.Count != 0 && values.All(value => ResolveNullable(value, depth + 1));
        }

        bool ResolveNullable(IOperation operation, int depth)
        {
            if (depth > 64 || --remaining < 0)
            { return false; }
            if (operation.ConstantValue is { HasValue: true, Value: null })
            { return true; }
            if (operation is IConversionOperation { OperatorMethod: null, IsTryCast: false } conversion &&
                (conversion.Conversion.IsIdentity || conversion.Conversion is { IsReference: true, IsImplicit: true }))
            { return ResolveNullable(conversion.Operand, depth + 1); }
            if (operation is ICoalesceOperation coalesce)
            { return ResolveNullable(coalesce.Value, depth + 1) && ResolveNullable(coalesce.WhenNull, depth + 1); }
            if (operation is IConditionalOperation { WhenFalse: { } otherwise } conditional)
            { return ResolveNullable(conditional.WhenTrue, depth + 1) && ResolveNullable(otherwise, depth + 1); }
            if (Symbol(operation) is { } symbol)
            { return ResolveNullableSymbol(symbol, depth + 1); }
            if (operation is IFlowCaptureReferenceOperation capture && captures.TryGetValue(capture.Id, out var values))
            { return ResolveNullableDefinitions(values, depth + 1); }
            return IsDefaultIntegerComparer(operation);
        }

        bool ResolveDefinitions(ImmutableArray<IOperation>.Builder values, int depth)
        {
            var result = values.Count != 0;
            foreach (var value in values)
            {
                var resolved = Resolve(value, depth + 1);
                if (!resolved)
                { return false; }
                result = resolved;
            }
            return result;
        }

        bool Resolve(IOperation operation, int depth)
        {
            if (depth > 64 || --remaining < 0)
            { return false; }
            if (operation is IConversionOperation { OperatorMethod: null, IsTryCast: false, Conversion.IsIdentity: true } conversion)
            { return Resolve(conversion.Operand, depth + 1); }
            if (Symbol(operation) is { } symbol)
            {
                if (excluded.Contains(symbol))
                { return false; }
                if (symbol is IParameterSymbol)
                { return IsDefaultIntegerComparer(operation); }
                if (definitions.TryGetValue(symbol, out var values))
                { return ResolveDefinitions(values, depth + 1); }
            }
            if (operation is IFlowCaptureReferenceOperation capture && captures.TryGetValue(capture.Id, out var captured))
            { return ResolveDefinitions(captured, depth + 1); }
            return IsDefaultIntegerComparer(operation);
        }
    }

    private sealed class ReceiverDefinitionInventory
    {
        internal ImmutableDictionary<ISymbol, ImmutableArray<IOperation>.Builder>.Builder Definitions { get; } =
            ImmutableDictionary.CreateBuilder<ISymbol, ImmutableArray<IOperation>.Builder>(SymbolEqualityComparer.Default);

        internal ImmutableArray<ISymbol>.Builder DefinitionOrder { get; } = ImmutableArray.CreateBuilder<ISymbol>();

        internal ImmutableDictionary<CaptureId, ImmutableArray<IOperation>.Builder>.Builder Captures { get; } =
            ImmutableDictionary.CreateBuilder<CaptureId, ImmutableArray<IOperation>.Builder>();

        internal ImmutableArray<CaptureId>.Builder CaptureOrder { get; } = ImmutableArray.CreateBuilder<CaptureId>();

        internal ImmutableHashSet<ISymbol>.Builder Excluded { get; } = EmptySymbolSet.Default.ToBuilder();

        internal ImmutableHashSet<CaptureId>.Builder ExcludedCaptures { get; } = ImmutableHashSet.CreateBuilder<CaptureId>();
    }

    // Receiver-kind-independent inventory shared by array, comparer, and fresh
    // collection tracking: assignment definitions and flow captures, minus symbols
    // whose storage may be aliased or mutated elsewhere. Kind-specific resolution
    // (array element type, default comparer, collection origin) stays with each
    // caller. excludeRefDeclarators preserves the comparer pass's ref-declarator
    // exclusion. deepExclusions (fresh collections) selects the divergent semantics
    // behind opt-in flags: one pass over all operations, simple/coalesce-only
    // definitions, deep exclusion with excluded captures and escape propagation;
    // identityOnly gates three exclusion triggers and isIndexerStateMember is the
    // indexer-state skip predicate. The shallow two-pass mode is unchanged.
    private ReceiverDefinitionInventory CollectReceiverDefinitions(GraphFacts facts, bool excludeRefDeclarators,
        bool deepExclusions = false, bool identityOnly = false, Func<IMethodSymbol, bool>? isIndexerStateMember = null)
    {
        facts = RepositoryParameterGuard.NotNull(facts, nameof(facts));
        var inventory = new ReceiverDefinitionInventory();
        var definitions = inventory.Definitions;
        var definitionOrder = inventory.DefinitionOrder;
        var captures = inventory.Captures;
        var captureOrder = inventory.CaptureOrder;
        var excluded = inventory.Excluded;
        var excludedCaptures = inventory.ExcludedCaptures;
        var escapedSymbols = ImmutableQueue<ISymbol>.Empty;
        var escapedCaptures = ImmutableQueue<CaptureId>.Empty;
        if (deepExclusions)
        {
            foreach (var operation in facts.All)
            {
                if (operation is IAssignmentOperation assignment &&
                    assignment is ISimpleAssignmentOperation or ICoalesceAssignmentOperation)
                {
                    if (Symbol(assignment.Target) is { } target)
                    { AddDefinition(target, assignment.Value); }
                    else if (!identityOnly && assignment.Target is not IFlowCaptureReferenceOperation &&
                        !CSharpOperationSemantics.IsScalar(assignment.Value.Type))
                    { ExcludeDeep(assignment.Value); }
                }
                if (operation is IFlowCaptureOperation capture)
                { AddCapture(capture.Id, capture.Value); }
                if (operation is IArgumentOperation argument && !CSharpOperationSemantics.IsScalar(argument.Value.Type) &&
                    (!identityOnly || argument.Parameter?.RefKind != RefKind.None))
                { ExcludeDeep(argument.Value); }
                if (IsDynamicReferenceArgument(operation))
                { ExcludeDeep(operation); }
                if (operation is ISimpleAssignmentOperation { IsRef: true } referenceAssignment)
                { ExcludeDeep(referenceAssignment.Value); }
                if (operation is IConditionalOperation { IsRef: true } conditional)
                { ExcludeDeep(conditional); }
                if (operation is IVariableDeclaratorOperation { Symbol.RefKind: not RefKind.None, Initializer: { } initializer })
                { ExcludeDeep(initializer.Value); }
                if (operation is IDeconstructionAssignmentOperation deconstruction)
                {
                    ExcludeDeep(deconstruction.Target);
                    if (!identityOnly || deconstruction.Value.Type?.IsTupleType != true)
                    { ExcludeDeep(deconstruction.Value); }
                }
                if (operation is IAnonymousFunctionOperation ||
                    operation is ILocalFunctionOperation local &&
                    !SymbolEqualityComparer.Default.Equals(local.Symbol, Target))
                { ExcludeDeep(operation, capturesReceiver: true); }
            }
            while (!escapedSymbols.IsEmpty || !escapedCaptures.IsEmpty)
            {
                if (!escapedSymbols.IsEmpty)
                {
                    escapedSymbols = escapedSymbols.Dequeue(out var symbol);
                    if (definitions.TryGetValue(symbol, out var values))
                    {
                        foreach (var value in values)
                        { ExcludeDeep(value); }
                    }
                }
                else
                {
                    escapedCaptures = escapedCaptures.Dequeue(out var capture);
                    if (captures.TryGetValue(capture, out var values))
                    {
                        foreach (var value in values)
                        { ExcludeDeep(value); }
                    }
                }
            }
            return inventory;
        }
        foreach (var operation in facts.Original)
        {
            if (operation is IConditionalOperation { IsRef: true } conditional)
            {
                foreach (var reference in conditional.DescendantsAndSelf())
                { Exclude(reference); }
            }
            else if (operation is IDeconstructionAssignmentOperation deconstruction)
            {
                foreach (var reference in deconstruction.Target.DescendantsAndSelf())
                { Exclude(reference); }
            }
            else if (operation is IAssignmentOperation assignment && Symbol(assignment.Target) is { } target)
            {
                if (!definitions.TryGetValue(target, out var values))
                { definitions.Add(target, values = ImmutableArray.CreateBuilder<IOperation>()); definitionOrder.Add(target); }
                values.Add(assignment.Value);
            }
            if (excludeRefDeclarators &&
                operation is IVariableDeclaratorOperation { Symbol.RefKind: not RefKind.None, Initializer: { } initializer })
            { Exclude(initializer.Value); }
            if (operation is IArgumentOperation { Parameter.RefKind: not RefKind.None } argument)
            { Exclude(argument.Value); }
            if (IsDynamicReferenceArgument(operation))
            { Exclude(operation); }
            if (operation is IAnonymousFunctionOperation ||
                operation is ILocalFunctionOperation localFunction && !SymbolEqualityComparer.Default.Equals(localFunction.Symbol, Target))
            {
                foreach (var reference in operation.Descendants())
                { Exclude(reference); }
            }
        }
        foreach (var operation in facts.Flow)
        {
            if (operation is ISimpleAssignmentOperation assignment && Symbol(assignment.Target) is { } target)
            {
                if (!definitions.TryGetValue(target, out var values))
                { definitions.Add(target, values = ImmutableArray.CreateBuilder<IOperation>()); definitionOrder.Add(target); }
                values.Add(assignment.Value);
            }
            if (operation is IFlowCaptureOperation capture)
            {
                if (!captures.TryGetValue(capture.Id, out var values))
                { captures.Add(capture.Id, values = ImmutableArray.CreateBuilder<IOperation>()); captureOrder.Add(capture.Id); }
                values.Add(capture.Value);
            }
        }
        return inventory;

        void Exclude(IOperation operation)
        {
            if (Symbol(operation) is { } symbol)
            { excluded.Add(symbol); }
        }

        void ExcludeDeep(IOperation operation, bool capturesReceiver = false)
        {
            var pending = ImmutableStack<IOperation>.Empty.Push(operation);
            while (!pending.IsEmpty)
            {
                pending = pending.Pop(out var child);
                if (!capturesReceiver && isIndexerStateMember != null &&
                    child is IPropertyReferenceOperation { Property: { IsIndexer: true, GetMethod: { } getter } } &&
                    isIndexerStateMember(getter))
                { continue; }
                if (Symbol(child) is { } symbol && excluded.Add(symbol))
                { escapedSymbols = escapedSymbols.Enqueue(symbol); }
                if (child is IFlowCaptureReferenceOperation capture && excludedCaptures.Add(capture.Id))
                { escapedCaptures = escapedCaptures.Enqueue(capture.Id); }
                foreach (var nested in child.ChildOperations)
                { pending = pending.Push(nested); }
            }
        }

        void AddDefinition(ISymbol target, IOperation value)
        {
            if (!definitions.TryGetValue(target, out var values))
            { definitions.Add(target, values = ImmutableArray.CreateBuilder<IOperation>()); definitionOrder.Add(target); }
            values.Add(value);
        }

        void AddCapture(CaptureId id, IOperation value)
        {
            if (!captures.TryGetValue(id, out var values))
            { captures.Add(id, values = ImmutableArray.CreateBuilder<IOperation>()); captureOrder.Add(id); }
            values.Add(value);
        }
    }

    internal bool IsDefaultIntegerComparer(IOperation operation, int depth = 0)
    {
        operation = RepositoryParameterGuard.NotNull(operation, nameof(operation));
        if (depth > 64)
        { return false; }
        if (operation is IConversionOperation { OperatorMethod: null, IsTryCast: false, Conversion.IsIdentity: true } conversion)
        { return IsDefaultIntegerComparer(conversion.Operand, depth + 1); }
        return CSharpOperationSemantics.DefaultComparerElement(operation) is { } element &&
            CSharpOperationSemantics.IsComparisonIntegerType(SpecializeReceiverElement(element)) ||
            _defaultComparers != null && Symbol(operation) is { } symbol && _defaultComparers.Contains(symbol) ||
            _defaultComparerCaptures != null && operation is IFlowCaptureReferenceOperation capture && _defaultComparerCaptures.Contains(capture.Id);
    }

    internal bool IsConstrainedIntegerComparable(IInvocationOperation invocation)
    {
        invocation = RepositoryParameterGuard.NotNull(invocation, nameof(invocation));
        if (invocation.Instance?.Type is not ITypeParameterSymbol receiver ||
            !CSharpOperationSemantics.IsGenericComparableDeclaration(invocation.TargetMethod) ||
            CSharpOperationSemantics.HasRefComparableReceiver(invocation))
        { return false; }
        var element = KnownScalarType(receiver);
        return CSharpOperationSemantics.IsComparisonIntegerType(element) &&
            SymbolEqualityComparer.Default.Equals(element, KnownScalarType(invocation.TargetMethod.ContainingType.TypeArguments[0]));
    }

    internal bool IsIntegerComparerType(ITypeSymbol? type)
    {
        return type is INamedTypeSymbol { TypeArguments.Length: 1 } named &&
            CSharpOperationSemantics.IsFrameworkComparerType(named) &&
            CSharpOperationSemantics.IsComparisonIntegerType(SpecializeReceiverElement(named.TypeArguments[0])) &&
            named.GetMembers("Compare").OfType<IMethodSymbol>().Any(CSharpOperationSemantics.IsIntegerComparerDeclaration);
    }

    internal bool IsNullableDefaultIntegerComparer(IOperation operation)
    {
        operation = RepositoryParameterGuard.NotNull(operation, nameof(operation));
        return operation.ConstantValue is { HasValue: true, Value: null } || IsDefaultIntegerComparer(operation) ||
            _nullableDefaultComparers != null && Symbol(operation) is { } symbol && _nullableDefaultComparers.Contains(symbol) ||
            _nullableDefaultComparerCaptures != null && operation is IFlowCaptureReferenceOperation capture && _nullableDefaultComparerCaptures.Contains(capture.Id);
    }

    internal void SpecializeNullableDefaultComparerParameter(IParameterSymbol parameter)
    {
        parameter = RepositoryParameterGuard.NotNull(parameter, nameof(parameter));
        HasCallerSpecialization = true;
        if ((_entryNullableDefaultComparers ??= new HashSet<ISymbol>(SymbolEqualityComparer.Default)).Add(parameter))
        {
            (_entryNullableDefaultComparerOrder ??= []).Add(parameter);
        }
    }

    internal bool IsDefaultIntegerComparison(IInvocationOperation invocation)
    {
        invocation = RepositoryParameterGuard.NotNull(invocation, nameof(invocation));
        return CSharpOperationSemantics.IsIntegerComparerDeclaration(invocation.TargetMethod) &&
            invocation.Instance != null && IsIntegerComparerType(invocation.Instance.Type) && IsNullableDefaultIntegerComparer(invocation.Instance);
    }

    internal void SpecializeDefaultComparerParameter(IParameterSymbol parameter)
    {
        parameter = RepositoryParameterGuard.NotNull(parameter, nameof(parameter));
        HasCallerSpecialization = true;
        (_defaultComparers ??= new HashSet<ISymbol>(SymbolEqualityComparer.Default)).Add(parameter);
    }
    internal IArrayTypeSymbol? ConcreteArray(IOperation operation, int depth = 0)
    {
        operation = RepositoryParameterGuard.NotNull(operation, nameof(operation));
        if (depth > 64)
        { return null; }
        if (operation.Type is IArrayTypeSymbol { IsSZArray: true } array && CSharpOperationSemantics.IsScalar(array.ElementType))
        { return array; }
        if (operation is IConversionOperation { OperatorMethod: null } conversion &&
            (conversion.Conversion.IsIdentity || conversion.Conversion.IsReference && IsArrayInterface(conversion.Type)))
        {
            var converted = ConcreteArray(conversion.Operand, depth + 1);
            return conversion.Conversion.IsIdentity || MatchesInterface(conversion.Type, converted) ? converted : null;
        }
        if (_arrayReceivers != null && Symbol(operation) is { } symbol && _arrayReceivers.TryGetValue(symbol, out var known))
        { return known; }
        return _arrayCaptures != null && operation is IFlowCaptureReferenceOperation capture && _arrayCaptures.TryGetValue(capture.Id, out var captured)
            ? captured : null;
    }

    private bool MatchesInterface(ITypeSymbol? type, IArrayTypeSymbol? array)
    {
        return type is INamedTypeSymbol named && array != null &&
            Type(named.TypeArguments[0]) == Type(array.ElementType);
    }

    private static INamedTypeSymbol SameMember(INamedTypeSymbol owner, INamedTypeSymbol member)
    {
        return owner.GetTypeMembers(member.Name, member.Arity).Single(candidate =>
            SymbolEqualityComparer.Default.Equals(candidate.OriginalDefinition, member.OriginalDefinition));
    }

    internal ITypeSymbol? SpecializeSourceType(ITypeSymbol? type)
    { return SubstituteSourceType(type, runtimeIdentity: false); }

    internal void BindRuntimeTypeArgument(ITypeParameterSymbol parameter, ITypeSymbol argument)
    {
        parameter = RepositoryParameterGuard.NotNull(parameter, nameof(parameter));
        argument = RepositoryParameterGuard.NotNull(argument, nameof(argument));
        (_runtimeTypeArguments ??= new(SymbolEqualityComparer.Default))[parameter] = argument;
    }

    internal ITypeSymbol RuntimeType(ITypeSymbol type)
    {
        type = RepositoryParameterGuard.NotNull(type, nameof(type));
        return SubstituteSourceType(type, runtimeIdentity: true)!;
    }

    private ITypeSymbol? SubstituteSourceType(ITypeSymbol? type, bool runtimeIdentity)
    {
        if (type == null || ((_receiverElements == null || _receiverElements.Count == 0) &&
            (!runtimeIdentity || _runtimeTypeArguments == null)))
        { return type; }
        var remaining = 4096;
        return Substitute(type, 0);

        ITypeSymbol Substitute(ITypeSymbol value, int depth)
        {
            if (depth > 64 || --remaining < 0)
            { throw new FrontendLoweringRejectionException(FrontendAbstention.UnsupportedType); }
            var direct = runtimeIdentity && value is not ITypeParameterSymbol ? value :
                runtimeIdentity && value is ITypeParameterSymbol parameter &&
                    _runtimeTypeArguments != null && _runtimeTypeArguments.TryGetValue(parameter, out var actual)
                ? actual : SpecializeReceiverElementCore(value)!;
            if (!SymbolEqualityComparer.Default.Equals(value, direct))
            { return Substitute(direct, depth + 1); }
            if (value is IArrayTypeSymbol array && Substitute(array.ElementType, depth + 1) is { } element &&
                !SymbolEqualityComparer.Default.Equals(element, array.ElementType))
            { return array.IsSZArray || array.Rank != 1 ? (Compilation ?? _sourceTypeCompilation)?.CreateArrayTypeSymbol(element, array.Rank, array.NullableAnnotation) ?? throw new FrontendLoweringRejectionException(FrontendAbstention.UnsupportedType) : throw new FrontendLoweringRejectionException(FrontendAbstention.UnsupportedType); }
            if (value is INamedTypeSymbol named)
            {
                var definition = named.ConstructedFrom;
                if (named.ContainingType is { } owner && Substitute(owner, depth + 1) is INamedTypeSymbol actualOwner &&
                    !SymbolEqualityComparer.Default.Equals(owner, actualOwner))
                {
                    definition = SameMember(actualOwner, named);
                }
                var typeArguments = named.TypeArguments;
                ITypeSymbol[]? substituted = null;
                for (var index = 0; index < typeArguments.Length; index++)
                {
                    var argument = Substitute(typeArguments[index], depth + 1);
                    if (substituted == null && !SymbolEqualityComparer.Default.Equals(argument, typeArguments[index]))
                    {
                        substituted = new ITypeSymbol[typeArguments.Length];
                        typeArguments.CopyTo(0, substituted, 0, index);
                    }
                    if (substituted != null)
                    { substituted[index] = argument; }
                }
                if (!SymbolEqualityComparer.Default.Equals(definition, named.ConstructedFrom) || substituted != null)
                {
                    var arguments = substituted == null ? typeArguments : ImmutableArray.Create(substituted);
                    var annotations = arguments.Select(static argument => argument.NullableAnnotation).ToImmutableArray();
                    return arguments.Length == 0 ? definition : definition.Construct(arguments, annotations);
                }
            }
            return value;
        }
    }

    private ITypeSymbol? SpecializeReceiverElement(ITypeSymbol? type)
    { return SpecializeSourceType(type); }

    private ITypeSymbol? SpecializeReceiverElementCore(ITypeSymbol? type)
    {
        if (type == null || _receiverElements == null || _receiverElements.Count == 0)
        { return type; }
        if (_receiverElements.TryGetValue(type, out var concrete))
        { return concrete; }
        if (type is not ITypeParameterSymbol { TypeParameterKind: TypeParameterKind.Method } parameter ||
            parameter.ContainingSymbol is not IMethodSymbol { MethodKind: MethodKind.LocalFunction, DeclaringSyntaxReferences.Length: 1 } owner ||
            _receiverElementOrder == null)
        { return type; }
        foreach (var receiverType in _receiverElementOrder)
        {
            var pair = new KeyValuePair<ITypeSymbol, ITypeSymbol>(receiverType, _receiverElements[receiverType]);
            if (pair.Key is ITypeParameterSymbol declared && declared.Ordinal == parameter.Ordinal &&
                declared.TypeParameterKind == parameter.TypeParameterKind &&
                declared.ContainingSymbol is IMethodSymbol { MethodKind: MethodKind.LocalFunction, DeclaringSyntaxReferences.Length: 1 } original &&
                SymbolEqualityComparer.Default.Equals(parameter.ContainingAssembly, declared.ContainingAssembly) &&
                ReferenceEquals(owner.DeclaringSyntaxReferences[0].SyntaxTree, original.DeclaringSyntaxReferences[0].SyntaxTree) &&
                owner.DeclaringSyntaxReferences[0].Span == original.DeclaringSyntaxReferences[0].Span)
            { return pair.Value; }
        }
        return type;
    }
    internal ITypeSymbol? KnownScalarType(ITypeSymbol? type)
    {
        if (type == null)
        { return null; }
        var known = SpecializeReceiverElement(type);
        return CSharpOperationSemantics.IsScalar(known) ? known : null;
    }

    internal ITypeSymbol? KnownValueType(ITypeSymbol? type)
    {
        if (type == null)
        { return null; }
        var known = SpecializeReceiverElement(type);
        return CSharpOperationSemantics.IsValueDomain(known) ? known : null;
    }

    internal ITypeSymbol? KnownSourceSpecialization(ITypeSymbol? type)
    {
        return (type == null ? null : SpecializeReceiverElement(type)) switch
        {
            { } known when CSharpOperationSemantics.IsScalar(known) => known,
            { SpecialType: SpecialType.System_String or SpecialType.System_Object } known => known,
            IArrayTypeSymbol { IsSZArray: true } known when CSharpOperationSemantics.IsReferenceDomain(known) => known,
            INamedTypeSymbol { IsValueType: true, IsRefLikeType: false } known when
                known.OriginalDefinition.SpecialType != SpecialType.System_Nullable_T && CSharpOperationSemantics.IsOpaqueDomain(known) => known,
            _ => null
        };
    }

    internal bool SpecializesToNullDefault(ITypeSymbol? type)
    {
        if (type is ITypeParameterSymbol && CSharpOperationSemantics.IsMixedArrayType(SpecializeReceiverElement(type)))
        { return true; }
        return type is ITypeParameterSymbol && SpecializeReceiverElement(type) is { } known &&
            !SymbolEqualityComparer.Default.Equals(known, type) &&
            (CSharpOperationSemantics.IsReferenceDomain(known) || CSharpOperationSemantics.IsNestedVector(known) ||
                CSharpOperationSemantics.IsModeledStruct(known));
    }

    internal void SpecializeTypeParameter(ITypeParameterSymbol parameter, ITypeSymbol scalar)
    {
        parameter = RepositoryParameterGuard.NotNull(parameter, nameof(parameter));
        scalar = RepositoryParameterGuard.NotNull(scalar, nameof(scalar));
        HasCallerSpecialization = true;
        var elements = _receiverElements ??= new Dictionary<ITypeSymbol, ITypeSymbol>(SymbolEqualityComparer.Default);
        if (!elements.ContainsKey(parameter))
        { (_receiverElementOrder ??= []).Add(parameter); }
        elements[parameter] = scalar;
        _types.TypeSpecializer = SpecializeReceiverElement;
        if (ReturnedType() is ITypeParameterSymbol returned && Result is { } result &&
            Factory.GetVariableInfo(result).Type != Type(returned))
        { Result = Factory.CreateVariable("result", Type(returned)); }
    }

    internal void SpecializeSourceReferenceType(ITypeSymbol declared, ITypeSymbol actual)
    {
        declared = RepositoryParameterGuard.NotNull(declared, nameof(declared));
        actual = RepositoryParameterGuard.NotNull(actual, nameof(actual));
        if (SymbolEqualityComparer.Default.Equals(declared, actual))
        {
            _ = Type(actual);
            return;
        }
        HasCallerSpecialization = true;
        (_receiverElements ??= new Dictionary<ITypeSymbol, ITypeSymbol>(SymbolEqualityComparer.Default))[declared] = actual;
        _types.TypeSpecializer = SpecializeReceiverElement;
        var type = Type(actual);
        Parameters = [.. Parameters.Select(binding => SymbolEqualityComparer.Default.Equals(binding.Parameter.Type, declared) && Factory.GetVariableInfo(binding.Entry).Type != type
                ? new TotalParameterBinding(binding.Parameter, Factory.CreateVariable(EntryName(binding.Parameter.Ordinal), type),
                    Factory.CreateVariable(CurrentName(binding.Parameter.Ordinal), type), Factory.CreateVariable(OldName(binding.Parameter.Ordinal), type)) : binding)];
        if (SymbolEqualityComparer.Default.Equals(ReturnedType(), declared) && Result is { } result && Factory.GetVariableInfo(result).Type != type)
        { Result = Factory.CreateVariable("result", type); }
    }

    internal void RefreshSourceBindingTypes()
    {
        if (!HasCallerSpecialization && _runtimeTypeArguments == null && (_arrayReceivers == null || _arrayReceivers.Count == 0))
        { return; }
        Parameters = [.. Parameters.Select(binding =>
        {
            binding = RepositoryParameterGuard.NotNull(binding, nameof(binding));
            var type = Type(_arrayReceivers != null && _arrayReceivers.TryGetValue(binding.Parameter, out var array) ? array : binding.Parameter.Type);
            return Factory.GetVariableInfo(binding.Entry).Type == type ? binding :
                new TotalParameterBinding(binding.Parameter, Factory.CreateVariable(EntryName(binding.Parameter.Ordinal), type),
                    Factory.CreateVariable(CurrentName(binding.Parameter.Ordinal), type), Factory.CreateVariable(OldName(binding.Parameter.Ordinal), type));
        })];
        if (Result is { } result && ReturnedType() is { } returned && Factory.GetVariableInfo(result).Type != Type(returned))
        { Result = Factory.CreateVariable("result", Type(returned)); }
    }

    internal void SpecializeScalarParameter(IParameterSymbol parameter, ITypeSymbol scalar)
    {
        parameter = RepositoryParameterGuard.NotNull(parameter, nameof(parameter));
        scalar = RepositoryParameterGuard.NotNull(scalar, nameof(scalar));
        SpecializeTypeParameter((ITypeParameterSymbol)parameter.Type, scalar);
        Parameters = [.. Parameters.Select(binding => SymbolEqualityComparer.Default.Equals(binding.Parameter, parameter)
                ? new TotalParameterBinding(parameter, Factory.CreateVariable(EntryName(parameter.Ordinal), Type(scalar)),
                    Factory.CreateVariable(CurrentName(parameter.Ordinal), Type(scalar)), Factory.CreateVariable(OldName(parameter.Ordinal), Type(scalar))) : binding)];
    }
    internal void SpecializeArrayParameter(IParameterSymbol parameter, IArrayTypeSymbol array)
    {
        parameter = RepositoryParameterGuard.NotNull(parameter, nameof(parameter));
        array = RepositoryParameterGuard.NotNull(array, nameof(array));
        HasCallerSpecialization = true;
        (_arrayReceivers ??= new Dictionary<ISymbol, IArrayTypeSymbol>(SymbolEqualityComparer.Default))[parameter] = array;
        var declaredElement = parameter.Type is IArrayTypeSymbol declaredArray ? declaredArray.ElementType :
            ((INamedTypeSymbol)parameter.Type).TypeArguments[0];
        if (declaredElement is ITypeParameterSymbol element)
        {
            SpecializeTypeParameter(element, array.ElementType);

        }
        Parameters = [.. Parameters.Select(binding => SymbolEqualityComparer.Default.Equals(binding.Parameter, parameter)
            ? new TotalParameterBinding(parameter, Factory.CreateVariable(EntryName(parameter.Ordinal), Type(array)),
                Factory.CreateVariable(CurrentName(parameter.Ordinal), Type(array)),
                Factory.CreateVariable(OldName(parameter.Ordinal), Type(array))) : binding)];
    }

    internal IOperation? ArrayCollectionReceiver(IPropertyReferenceOperation property)
    {
        property = RepositoryParameterGuard.NotNull(property, nameof(property));
        if (CSharpOperationSemantics.ArrayCollectionReceiver(property) is { } direct)
        { return direct; }
        return CSharpOperationSemantics.IsArrayCollectionDeclaration(property.Property) && property.Instance is { } receiver &&
            ConcreteArray(receiver) is { } array &&
            Type(array.ElementType) == Type(property.Property.ContainingType.TypeArguments[0])
            ? receiver : null;
    }

    internal void CertifySequenceUpcast(IrTypeId source, IrTypeId target)
    {
        RepositoryParameterGuard.ThrowIfInvalid(source.IsDefault, nameof(source));
        RepositoryParameterGuard.ThrowIfInvalid(target.IsDefault, nameof(target));
        if (source == target || target == Factory.ObjectType || Factory.GetTypeInfo(target).Kind != IrTypeKind.Reference)
        { return; }
        var sourceKind = Factory.GetTypeInfo(source).Kind;
        if (sourceKind == IrTypeKind.Sequence)
        {
            Factory.RegisterRuntimeType(source);
            Factory.RegisterRuntimeConversion(source, target, converts: true);
        }
        else if (source != Factory.ObjectType && sourceKind == IrTypeKind.Reference)
        {
            foreach (var runtime in Factory.RuntimeTypes)
            {
                if (Factory.GetTypeInfo(runtime).Kind == IrTypeKind.Sequence &&
                    Factory.TryGetRuntimeConversion(runtime, source, out var converts) && converts)
                { Factory.RegisterRuntimeConversion(runtime, target, converts: true); }
            }
        }
    }

    internal IrTerm BridgeValue(IrTerm value, IrTypeId type)
    {
        value = RepositoryParameterGuard.NotNull(value, nameof(value));
        RepositoryParameterGuard.ThrowIfInvalid(type.IsDefault, nameof(type));
        var sourceType = value.Type;
        if (Factory.GetTypeInfo(sourceType).Kind is IrTypeKind.Sequence or IrTypeKind.String &&
            Factory.GetTypeInfo(type).Kind == IrTypeKind.Reference && type != Factory.ObjectType)
        {
            value = Factory.Cast(Factory.ObjectType, value);
        }
        if (value.Type == type)
        {
            return value;
        }

        if (!Factory.CanCast(type, value))
        {
            throw new FrontendLoweringRejectionException(FrontendAbstention.UnsupportedType);
        }

        CertifySequenceUpcast(sourceType, type);
        return Factory.Cast(type, value);
    }

    internal static bool IsArrayInterface(ITypeSymbol? type)
    {
        return type is INamedTypeSymbol named &&
            (CSharpOperationSemantics.IsFrameworkGenericInterface(named, "IList`1", 1) ||
                CSharpOperationSemantics.IsFrameworkGenericInterface(named, "ICollection`1", 1)) &&
            named.GetMembers().OfType<IPropertySymbol>().Any(CSharpOperationSemantics.IsArrayCollectionDeclaration);
    }

    private static ISymbol? Symbol(IOperation operation)
    {
        return operation switch
        {
            ILocalReferenceOperation local => local.Local,
            IParameterReferenceOperation parameter => parameter.Parameter,
            _ => null
        };
    }
}
