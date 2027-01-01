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
            CollectOperations(graph.OriginalOperation, originalBuilder);
            Original = originalBuilder.ToImmutable();
            var invocations = 0;
            for (var index = 0; index < graph.Blocks.Length; index++)
            {
                var block = graph.Blocks[index];
                for (var opIndex = 0; opIndex < block.Operations.Length; opIndex++)
                { CollectFlowOperations(block, block.Operations[opIndex], ref invocations); }
                if (block.BranchValue != null)
                { CollectFlowOperations(block, block.BranchValue, ref invocations); }
            }
            All = Original.AddRange(Flow.Keys);
            Bases = BasesOf(All);
            BlockOrder = BlockOrderOf(graph);
            Invocations = invocations;
        }

        private static void CollectOperations(IOperation operation, ImmutableArray<IOperation>.Builder destination)
        {
            destination.Add(operation);
            foreach (var child in operation.ChildOperations)
            { CollectOperations(child, destination); }
        }

        private void CollectFlowOperations(BasicBlock block, IOperation operation, ref int invocations)
        {
            var core = CoreOperation.Project(operation);
            Flow[operation] = core;
            if (core.Kind == CoreKind.Call)
            { invocations++; }
            if (operation is IFlowCaptureReferenceOperation reference)
            { RecordUse(block, reference); }
            foreach (var child in operation.ChildOperations)
            { CollectFlowOperations(block, child, ref invocations); }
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
        var pending = new Stack<IOperation>();
        pending.Push(root);
        while (pending.Count != 0)
        {
            var operation = pending.Pop();
            if (operation != root &&
                (operation is ILocalFunctionOperation or IAnonymousFunctionOperation))
            { continue; }
            if (operation.Kind is OperationKind.YieldBreak or OperationKind.YieldReturn)
            { return true; }
            foreach (var child in operation.ChildOperations)
            {
                pending.Push(child);
            }
        }
        return false;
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
            if (!PushBranch(block.ConditionalSuccessor, pending) ||
                !PushBranch(block.FallThroughSuccessor, pending))
            { return (default, steps); }
        }
        order.Reverse();
        return ([.. order], steps);

        static bool PushBranch(ControlFlowBranch? branch, Stack<(BasicBlock Block, bool Exit)> stack)
        {
            if (branch == null)
            { return true; }
            if (!branch.FinallyRegions.IsEmpty || branch.Semantics is not (ControlFlowBranchSemantics.Regular or ControlFlowBranchSemantics.Return))
            { return false; }
            if (branch.Destination is { } destination)
            { stack.Push((destination, false)); }
            return true;
        }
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
            dictionaries |= CSharpOperationSemantics.IsEmptyDefaultDictionaryCreation(operation);
            hashSets |= CSharpOperationSemantics.IsEmptyDefaultHashSetCreation(operation);
            lists |= CSharpOperationSemantics.IsEmptyListCreation(operation) || IsListRangeAllocation(operation);
            comparers |= CSharpOperationSemantics.DefaultComparerElement(operation) != null;
            capturedReceiver |= operation is IInvocationOperation { Instance: IFlowCaptureReferenceOperation };
            if (operation.ConstantValue is { HasValue: true, Value: null })
            {
                hasNull = true;
                hasRefNull |= type?.IsReferenceType == true;
            }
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
        internal HashSet<ISymbol> Symbols { get; } = new(SymbolEqualityComparer.Default);
        internal HashSet<CaptureId> Captures { get; } = [];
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
        return IsTrackedSymbolOrCapture(operation, state.Symbols, state.Captures);
    }

    private bool IsTrackedCollectionOrigin(IOperation operation, CollectionOriginKind kind, Func<IOperation, bool> isDirectCreation)
    {
        operation = RepositoryParameterGuard.NotNull(operation, nameof(operation));
        while (true)
        {
            if (operation is IConversionOperation { OperatorMethod: null } conversion &&
                (conversion.Conversion.IsIdentity || conversion.Conversion.IsReference && conversion.Conversion.IsImplicit))
            { operation = conversion.Operand; }
            else if (operation is ISimpleAssignmentOperation { IsRef: false } assignment)
            { operation = assignment.Value; }
            else
            { break; }
        }
        return isDirectCreation(operation) || IsTrackedCollection(operation, kind);
    }

    private void SpecializeCollectionOriginParameter(CollectionOriginKind kind, IParameterSymbol parameter)
    {
        parameter = RepositoryParameterGuard.NotNull(parameter, nameof(parameter));
        HasCallerSpecialization = true;
        GetOrCreateCollectionOriginState(kind).Symbols.Add(parameter);
    }

    private bool HasCollectionOriginSpecialization()
    {
        if (_collectionOrigins == null)
        { return false; }
        foreach (var pair in _collectionOrigins)
        {
            if (pair.Key != CollectionOriginKind.DefaultMap && pair.Value.Symbols.Count > 0)
            { return true; }
        }
        return false;
    }

    internal static bool IsCollectionReceiverType(ITypeSymbol? type)
    {
        return IsListReceiverType(type) || IsDictionaryReceiverType(type) ||
            IsStackReceiverType(type) || IsHashSetReceiverType(type) || IsQueueReceiverType(type);
    }

    private void TrackFreshCollections(ControlFlowGraph graph, CollectionOriginKind kind)
    {
        var identityOnly = kind != CollectionOriginKind.DefaultMap;
        var lists = kind == CollectionOriginKind.ExactSequence;
        var hashSetOrigins = kind == CollectionOriginKind.DefaultSetOrigin;
        var existingTracked = CollectionOriginStateOrNull(kind)?.Symbols;
        var bases = TrackingBases(graph);
        var hasBase = kind switch
        {
            CollectionOriginKind.DefaultSetOrigin => bases.HashSets,
            CollectionOriginKind.ExactSequence => bases.Lists,
            _ => bases.Dictionaries
        };
        if (!hasBase &&
            !(identityOnly && existingTracked != null && existingTracked.Count != 0 && existingTracked.Any(static symbol => symbol is IParameterSymbol)))
        { return; }
        var state = GetOrCreateCollectionOriginState(kind);
        var tracked = state.Symbols;
        var trackedCaptures = state.Captures;
        var inventory = CollectReceiverDefinitions(FactsOf(graph), excludeRefDeclarators: true, deepExclusions: true,
            identityOnly: identityOnly,
            isIndexerStateMember: getter => lists ? CSharpOperationSemantics.IsListStateMember(getter) : CSharpOperationSemantics.IsDefaultDictionaryStateMember(getter));
        var definitions = inventory.Definitions;
        var captures = inventory.Captures;
        var definitionOrder = inventory.DefinitionOrder;
        var captureOrder = inventory.CaptureOrder;
        var excluded = inventory.Excluded;
        var excludedCaptures = inventory.ExcludedCaptures;
        var remaining = 4096;
        foreach (var key in definitionOrder)
        {
            if (!TryGetStoredValue(definitions, key, out var values))
            { continue; }
            if (key is ILocalSymbol { RefKind: RefKind.None } && !Contains(excluded, key) && All(values, 0))
            {
                tracked.Add(key);
            }
        }
        foreach (var key in captureOrder)
        {
            if (!TryGetStoredValue(captures, key, out var capturedValues))
            { continue; }
            if (!Contains(excludedCaptures, key) && All(capturedValues, 0))
            {
                trackedCaptures.Add(key);
            }
        }

        bool All(ImmutableArray<IOperation>.Builder values, int depth)
        {
            return values.Count != 0 && values.All(value => Resolve(value, depth + 1));
        }
        bool Resolve(IOperation operation, int depth)
        {
            if (depth > 64 || --remaining < 0)
            { return false; }
            if (hashSetOrigins && operation.Type?.IsReferenceType == true && operation.ConstantValue is { HasValue: true, Value: null })
            { return true; }
            if (operation is IConversionOperation { OperatorMethod: null } conversion &&
                (conversion.Conversion.IsIdentity || identityOnly && conversion.Conversion.IsReference && conversion.Conversion.IsImplicit))
            { return Resolve(conversion.Operand, depth + 1); }
            if (identityOnly && operation is ISimpleAssignmentOperation { IsRef: false } assignment)
            { return Resolve(assignment.Value, depth + 1); }
            if (Symbol(operation) is { } symbol)
            {
                return !Contains(excluded, symbol) && (identityOnly && symbol is IParameterSymbol && Contains(tracked, symbol) ||
                    symbol is ILocalSymbol && TryGetStoredValue(definitions, symbol, out var values) && All(values, depth + 1));
            }
            if (operation is IFlowCaptureReferenceOperation capture && !Contains(excludedCaptures, capture.Id) && TryGetStoredValue(captures, capture.Id, out var captured))
            { return All(captured, depth + 1); }
            return hashSetOrigins ? CSharpOperationSemantics.IsEmptyDefaultHashSetCreation(operation) :
                lists ? CSharpOperationSemantics.IsEmptyListCreation(operation) || IsListRangeAllocation(operation) : CSharpOperationSemantics.IsEmptyDefaultDictionaryCreation(operation);
        }
    }

}
