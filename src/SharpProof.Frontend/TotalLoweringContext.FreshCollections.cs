namespace SharpProof.Frontend;

internal sealed partial class TotalLoweringContext
{
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<ControlFlowGraph, GraphFacts> s_graphFacts = new();

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<ControlFlowGraph, System.Runtime.CompilerServices.StrongBox<bool>> s_iterators = new();

    private sealed class GraphFacts
    {
        internal GraphFacts(ControlFlowGraph graph)
        {
            graph = RepositoryParameterGuard.NotNull(graph, nameof(graph));
            var originalBuilder = ImmutableArray.CreateBuilder<IOperation>();
            var invocations = 0;
            Collect(null, graph.OriginalOperation, originalBuilder, ref invocations);
            Original = originalBuilder.ToImmutable();
            for (var index = 0; index < graph.Blocks.Length; index++)
            {
                var block = graph.Blocks[index];
                for (var opIndex = 0; opIndex < block.Operations.Length; opIndex++)
                { Collect(block, block.Operations[opIndex], null, ref invocations); }
                if (block.BranchValue != null)
                { Collect(block, block.BranchValue, null, ref invocations); }
            }
            All = Original.AddRange(Flow.Keys);
            Bases = BasesOf(All);
            BlockOrder = BlockOrderOf(graph);
            Invocations = invocations;
        }

        private void Collect(BasicBlock? block, IOperation operation, ImmutableArray<IOperation>.Builder? destination, ref int invocations)
        {
            if (block == null)
            {
                destination!.Add(operation);
            }
            else
            {
                var core = CoreOperation.Project(operation);
                Flow[operation] = core;
                if (core.Kind == CoreKind.Call)
                { invocations++; }
                if (operation is IFlowCaptureReferenceOperation reference)
                { RecordUse(block, reference); }
            }
            foreach (var child in operation.ChildOperations)
            { Collect(block, child, destination, ref invocations); }
        }

        internal int Invocations { get; }

        internal (ImmutableArray<BasicBlock> Selected, int Steps) BlockOrder { get; }

        internal ImmutableArray<IOperation> Original { get; }

        internal Dictionary<IOperation, CoreOperation> Flow { get; } = [];

        internal ImmutableArray<IOperation> All { get; }

        internal (bool Arrays, bool Dictionaries, bool HashSets, bool Lists, bool Comparers, bool CapturedReceiver) Bases { get; }

        internal Dictionary<CaptureId, CoreKind> Uses { get; } = [];
        internal HashSet<CaptureId>? Readbacks { get; private set; }

        private void RecordUse(BasicBlock block, IFlowCaptureReferenceOperation reference)
        {
            var id = reference.Id;
            if (reference.Parent is IFlowCaptureOperation copy && copy.Value == reference && FollowsCapture(block, copy, id))
            {
                (Readbacks ??= []).Add(id);
                return;
            }
            var role = IsDynamicReferenceArgument(reference) ? CoreKind.Address : CoreKind.Special;
            if (reference.Parent is { } parent && Flow.TryGetValue(parent, out var target) &&
                target.First == reference && target.Kind is CoreKind.Store or CoreKind.Update)
            { role = target.Kind; }
            Uses[id] = Uses.TryGetValue(id, out var existing) && existing != role ? CoreKind.Special : role;
        }
    }

    private static GraphFacts FactsOf(ControlFlowGraph graph)
    {
        return s_graphFacts.GetValue(graph, static created => new GraphFacts(created));
    }

    internal static bool IsIteratorGraph(ControlFlowGraph graph)
    {
        graph = RepositoryParameterGuard.NotNull(graph, nameof(graph));
        return s_iterators.GetValue(graph, static created => new(OwnBodyYields(created.OriginalOperation))).Value;
    }

    private static bool OwnBodyYields(IOperation root)
    {
        // Yields inside nested local/anonymous functions belong to those
        // bodies, not to this one, so they do not count here. The root
        // itself is exempt: a local function lowered as its own body
        // still counts its own yields.
        return root.DescendantsAndSelf().Any(operation =>
        {
            if (operation.Kind is not (OperationKind.YieldBreak or OperationKind.YieldReturn))
            { return false; }
            for (var ancestor = operation.Parent; ancestor != null && ancestor != root; ancestor = ancestor.Parent)
            {
                if (ancestor is ILocalFunctionOperation or IAnonymousFunctionOperation)
                { return false; }
            }
            return true;
        });
    }

    internal static int InvocationsIn(ControlFlowGraph graph)
    {
        graph = RepositoryParameterGuard.NotNull(graph, nameof(graph));
        return FactsOf(graph).Invocations;
    }

    internal static (ImmutableArray<BasicBlock> Selected, int Steps) OrdinaryBlockOrder(ControlFlowGraph graph)
    {
        graph = RepositoryParameterGuard.NotNull(graph, nameof(graph));
        return FactsOf(graph).BlockOrder;
    }

    private static (ImmutableArray<BasicBlock> Selected, int Steps) BlockOrderOf(ControlFlowGraph graph)
    {
        var count = graph.Blocks.Length;
        var visited = new bool[count];
        var order = new List<BasicBlock>(count);
        var pending = new Stack<(BasicBlock Block, bool Exit)>(count);
        pending.Push((graph.Blocks[0], false));
        var steps = 0;
        while (pending.Count != 0)
        {
            steps++;
            var (block, exit) = pending.Pop();
            if (exit)
            {
                order.Add(block);
                continue;
            }
            if (visited[block.Ordinal])
            { continue; }
            visited[block.Ordinal] = true;
            pending.Push((block, true));
            foreach (var branch in new[] { block.ConditionalSuccessor, block.FallThroughSuccessor })
            {
                if (branch == null)
                { continue; }
                if (!branch.FinallyRegions.IsEmpty || branch.Semantics is not (ControlFlowBranchSemantics.Regular or ControlFlowBranchSemantics.Return))
                { return (default, steps); }
                if (branch.Destination is { } destination)
                { pending.Push((destination, false)); }
            }
        }
        order.Reverse();
        return ([.. order], steps);
    }

    private static (bool Arrays, bool Dictionaries, bool HashSets, bool Lists, bool Comparers, bool CapturedReceiver) TrackingBases(ControlFlowGraph graph)
    {
        return FactsOf(graph).Bases;
    }

    private static (bool Arrays, bool Dictionaries, bool HashSets, bool Lists, bool Comparers, bool CapturedReceiver) BasesOf(ImmutableArray<IOperation> all)
    {
        bool arrays = false, dictionaries = false, hashSets = false, lists = false;
        bool comparers = false, capturedReceiver = false;
        bool hasNull = false, hasRefNull = false, hasHashSetType = false, hasComparerType = false;
        foreach (var operation in all)
        {
            var type = operation.Type;
            arrays |= type is IArrayTypeSymbol { IsSZArray: true } array && CSharpOperationSemantics.IsScalar(array.ElementType);
            dictionaries |= IsFreshCollectionCreation(operation, CollectionOriginKind.DefaultMapOrigin);
            hashSets |= IsFreshCollectionCreation(operation, CollectionOriginKind.DefaultSetOrigin);
            lists |= IsFreshCollectionCreation(operation, CollectionOriginKind.ExactSequence);
            comparers |= CSharpOperationSemantics.DefaultComparerElement(operation) != null;
            capturedReceiver |= operation is IInvocationOperation { Instance: IFlowCaptureReferenceOperation };
            hasNull |= operation.ConstantValue is { HasValue: true, Value: null };
            hasRefNull |= operation.ConstantValue is { HasValue: true, Value: null } && type?.IsReferenceType == true;
            if (type is INamedTypeSymbol named)
            {
                hasHashSetType |= IsHashSetReceiverType(named);
                hasComparerType |= CSharpOperationSemantics.IsFrameworkComparerType(named);
            }
        }
        hashSets |= hasRefNull && hasHashSetType;
        comparers |= hasNull && hasComparerType;
        return (arrays, dictionaries, hashSets, lists, comparers, capturedReceiver);
    }

    private sealed class CollectionOriginState
    {
        internal Dictionary<ISymbol, bool>? Symbols;
        internal Dictionary<CaptureId, bool>? Captures;
    }

    private Dictionary<CollectionOriginKind, CollectionOriginState>? _collectionOrigins;

    private CollectionOriginState? CollectionOriginStateOrNull(CollectionOriginKind kind)
    {
        return TryGetStoredValue(_collectionOrigins, kind, out var state) ? state : null;
    }

    private CollectionOriginState GetOrCreateCollectionOriginState(CollectionOriginKind kind)
    {
        _collectionOrigins ??= [];
        if (CollectionOriginStateOrNull(kind) is { } existing)
        { return existing; }
        var state = new CollectionOriginState();
        _collectionOrigins[kind] = state;
        return state;
    }

    private bool IsTrackedCollection(IOperation operation, CollectionOriginKind kind)
    {
        if (CollectionOriginStateOrNull(kind) is not { } state)
        { return false; }
        return Symbol(operation) is { } symbol && TryGetStoredValue(state.Symbols, symbol, out _) ||
            operation is IFlowCaptureReferenceOperation capture && TryGetStoredValue(state.Captures, capture.Id, out _);
    }

    private bool IsTrackedCollectionOrigin(IOperation operation, CollectionOriginKind kind, Func<IOperation, bool> isDirectCreation)
    {
        operation = RepositoryParameterGuard.NotNull(operation, nameof(operation));
        while (true)
        {
            if (operation is IConversionOperation { OperatorMethod: null } conversion &&
                (conversion.Conversion.IsIdentity || conversion.Conversion.IsReference && conversion.Conversion.IsImplicit))
            { operation = conversion.Operand; continue; }
            if (operation is ISimpleAssignmentOperation { IsRef: false } assignment)
            { operation = assignment.Value; continue; }
            break;
        }
        return isDirectCreation(operation) || IsTrackedCollection(operation, kind);
    }

    private void SpecializeCollectionOriginParameter(CollectionOriginKind kind, IParameterSymbol parameter)
    {
        parameter = RepositoryParameterGuard.NotNull(parameter, nameof(parameter));
        HasCallerSpecialization = true;
        (GetOrCreateCollectionOriginState(kind).Symbols ??= new(SymbolEqualityComparer.Default))[parameter] = true;
    }

    private bool HasCollectionOriginSpecialization()
    {
        return _collectionOrigins?.Values.Any(static state => state.Symbols is { Count: > 0 }) == true;
    }

    internal static bool IsCollectionReceiverType(ITypeSymbol? type)
    {
        return IsListReceiverType(type) || IsDictionaryReceiverType(type) ||
            IsStackReceiverType(type) || IsHashSetReceiverType(type) || IsQueueReceiverType(type);
    }

    // Fresh allocations are empty/default creations, list GetRange results,
    // and list copies from a List-typed source (contents copied slot by
    // slot); dictionary/HashSet copies stay opaque (keyed contents).
    internal static bool IsFreshCollectionCreation(IOperation operation, CollectionOriginKind kind)
    {
        return kind switch
        {
            CollectionOriginKind.ExactSequence => CSharpOperationSemantics.IsEmptyListCreation(operation) ||
                IsListRangeAllocation(operation) || IsListCopyCreation(operation),
            CollectionOriginKind.DefaultSetOrigin => CSharpOperationSemantics.IsEmptyDefaultHashSetCreation(operation),
            _ => CSharpOperationSemantics.IsEmptyDefaultDictionaryCreation(operation)
        };
    }

    private static bool IsListCopyCreation(IOperation operation)
    {
        if (operation is not IObjectCreationOperation { Initializer: null, Constructor: { } constructor } creation ||
            constructor.Parameters is not { Length: 1 } parameters || parameters[0].RefKind != RefKind.None ||
            !CSharpOperationSemantics.IsFrameworkSequenceType(constructor.ContainingType) ||
            !CSharpOperationSemantics.IsFrameworkGenericInterface(parameters[0].Type, "IEnumerable`1", 1) ||
            constructor.ContainingType is not INamedTypeSymbol { TypeArguments: { Length: 1 } arguments } ||
            parameters[0].Type is not INamedTypeSymbol { TypeArguments: { Length: 1 } elements } ||
            !SymbolEqualityComparer.Default.Equals(elements[0], arguments[0]))
        { return false; }
        var value = creation.Arguments.FirstOrDefault()?.Value;
        while (value is IConversionOperation { OperatorMethod: null, IsImplicit: true } conversion)
        { value = conversion.Operand; }
        return CSharpOperationSemantics.IsFrameworkSequenceType(value?.Type);
    }

    private void TrackFreshCollections(ControlFlowGraph graph, CollectionOriginKind kind)
    {
        var lists = kind == CollectionOriginKind.ExactSequence;
        var existing = CollectionOriginStateOrNull(kind)?.Symbols;
        var hasBase = kind == CollectionOriginKind.DefaultSetOrigin ? TrackingBases(graph).HashSets
            : kind == CollectionOriginKind.ExactSequence ? TrackingBases(graph).Lists : TrackingBases(graph).Dictionaries;
        if (!hasBase && existing?.Keys.Any(static symbol => symbol is IParameterSymbol) != true)
        { return; }
        var state = GetOrCreateCollectionOriginState(kind);
        TrackReceiverOrigins(graph, hasWork: true, ref state.Symbols, ref state.Captures,
            static _ => true,
            (operation, _) => operation.Type?.IsReferenceType == true && operation.ConstantValue is { HasValue: true, Value: null } ||
                IsFreshCollectionCreation(operation, kind) ? (true, true) : default,
            static conversion => !(conversion.Type?.IsReferenceType == true && conversion.ConstantValue is { HasValue: true, Value: null }) &&
                (conversion.Conversion.IsIdentity || conversion.Conversion.IsReference && conversion.Conversion.IsImplicit),
            null,
            static (left, right, _) => left && right ? (true, true) : default,
            parameter => TryGetStoredValue(state.Symbols, parameter, out _) ? (true, true) : default,
            isIndexerStateMember: getter => lists ? CSharpOperationSemantics.IsListStateMember(getter) : CSharpOperationSemantics.IsDefaultDictionaryStateMember(getter));
    }

}
