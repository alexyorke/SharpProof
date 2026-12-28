namespace SharpProof.Frontend;

internal sealed partial class TotalLoweringContext
{
    // A graph is immutable compiler input that every frame of a callee, and every attempt
    // at a body, reads again. What the tracking passes ask of it depends on the graph alone.
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<ControlFlowGraph, GraphFacts> s_graphFacts = new();

    // Kept apart from the facts below, which an iterator's graph never needs.
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<ControlFlowGraph, System.Runtime.CompilerServices.StrongBox<bool>> s_iterators = new();

    private sealed class GraphFacts
    {
        internal GraphFacts(ControlFlowGraph graph)
        {
            graph = RepositoryParameterGuard.NotNull(graph, nameof(graph));
            var originalBuilder = ImmutableArray.CreateBuilder<IOperation>();
            CollectOperations(graph.OriginalOperation, originalBuilder);
            Original = originalBuilder.ToImmutable();
            var flowBuilder = ImmutableArray.CreateBuilder<IOperation>();
            var invocations = 0;
            for (var index = 0; index < graph.Blocks.Length; index++)
            {
                var block = graph.Blocks[index];
                for (var opIndex = 0; opIndex < block.Operations.Length; opIndex++)
                { CollectFlowOperations(block.Operations[opIndex], flowBuilder, ref invocations); }
                if (block.BranchValue != null)
                { CollectFlowOperations(block.BranchValue, flowBuilder, ref invocations); }
            }
            Flow = flowBuilder.ToImmutable();
            All = Original.AddRange(Flow);
            Bases = BasesOf(All);
            StoreTargets = StoreTargetCapturesOf(graph);
            BlockOrder = BlockOrderOf(graph);
            Invocations = invocations;
        }

        private static void CollectOperations(IOperation operation, ImmutableArray<IOperation>.Builder destination)
        {
            destination.Add(operation);
            foreach (var child in operation.ChildOperations)
            { CollectOperations(child, destination); }
        }

        private static void CollectFlowOperations(IOperation operation, ImmutableArray<IOperation>.Builder destination, ref int invocations)
        {
            destination.Add(operation);
            if (operation is IInvocationOperation)
            { invocations++; }
            foreach (var child in operation.ChildOperations)
            { CollectFlowOperations(child, destination, ref invocations); }
        }

        // The calls in the blocks, each of which keeps room to run unexpanded.
        internal int Invocations { get; }

        // The blocks an ordinary body runs, in order, or default when one needs
        // the region route, and the region steps finding this costs each frame.
        internal (ImmutableArray<BasicBlock> Selected, int Steps) BlockOrder { get; }

        // The operations of the original tree.
        internal ImmutableArray<IOperation> Original { get; }

        // The operations of every block, each with its descendants, the branch value last.
        internal ImmutableArray<IOperation> Flow { get; }

        // The original operations, then the flow ones.
        internal ImmutableArray<IOperation> All { get; }

        internal (bool Arrays, bool Dictionaries, bool HashSets, bool Lists, bool Comparers, bool CapturedReceiver) Bases { get; }

        internal ImmutableArray<CaptureId> StoreTargets { get; }
    }

    private static GraphFacts FactsOf(ControlFlowGraph graph)
    {
        return s_graphFacts.GetValue(graph, static created => new GraphFacts(created));
    }

    // Whether the body itself, and not a function nested in it, yields.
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
            // Ordinary scalar cycles remain owned original IR. The worker
            // derives loop proof/search encodings; region cycles stay closed.
            if (visited[block.Ordinal])
            { continue; }
            visited[block.Ordinal] = true;
            pending.Push((block, true));
            // LIFO reproduces the old fall-through-then-conditional DFS order.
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

    // Only the presence of possible inputs depends on the graph alone.
    // Every frame still resolves definitions with its own argument facts.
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
                hasHashSetType |= named is { Name: "HashSet" or "ICollection", Arity: 1 };
                hasComparerType |= named is { Name: "Comparer", Arity: 1 };
            }
        }
        hashSets |= hasRefNull && hasHashSetType;
        comparers |= hasNull && hasComparerType;
        return (arrays, dictionaries, hashSets, lists, comparers, capturedReceiver);
    }

    private void TrackFreshCollections(ControlFlowGraph graph, bool lists, bool dictionaryOrigins = false, bool hashSetOrigins = false)
    {
        var identityOnly = lists || dictionaryOrigins || hashSetOrigins;
        var existingTracked = hashSetOrigins ? _defaultHashSetOrigins : lists ? _exactLists : dictionaryOrigins ? _defaultDictionaryOrigins : _defaultDictionaries;
        // Every proof ends at a base case or, by identity, at a parameter the
        // caller already proved. Without either, the pass would track nothing.
        var bases = TrackingBases(graph);
        if (!(hashSetOrigins ? bases.HashSets : lists ? bases.Lists : bases.Dictionaries) &&
            !(identityOnly && existingTracked != null && existingTracked.Count != 0 && existingTracked.Any(static symbol => symbol is IParameterSymbol)))
        { return; }
        var tracked = hashSetOrigins ? (_defaultHashSetOrigins ??= new HashSet<ISymbol>(SymbolEqualityComparer.Default))
            : lists ? (_exactLists ??= new HashSet<ISymbol>(SymbolEqualityComparer.Default))
            : dictionaryOrigins ? (_defaultDictionaryOrigins ??= new HashSet<ISymbol>(SymbolEqualityComparer.Default))
            : (_defaultDictionaries ??= new HashSet<ISymbol>(SymbolEqualityComparer.Default));
        var trackedCaptures = hashSetOrigins ? (_defaultHashSetOriginCaptures ??= [])
            : lists ? (_exactListCaptures ??= [])
            : dictionaryOrigins ? (_defaultDictionaryOriginCaptures ??= [])
            : (_defaultDictionaryCaptures ??= []);
        var definitions = ImmutableDictionary.CreateBuilder<ISymbol, ImmutableArray<IOperation>.Builder>(SymbolEqualityComparer.Default);
        var captures = ImmutableDictionary.CreateBuilder<CaptureId, ImmutableArray<IOperation>.Builder>();
        var definitionOrder = ImmutableArray.CreateBuilder<ISymbol>();
        var captureOrder = ImmutableArray.CreateBuilder<CaptureId>();
        var excluded = EmptySymbolSet.Default.ToBuilder();
        var excludedCaptures = ImmutableHashSet.CreateBuilder<CaptureId>();
        var escapedSymbols = ImmutableQueue<ISymbol>.Empty;
        var escapedCaptures = ImmutableQueue<CaptureId>.Empty;
        foreach (var operation in FactsOf(graph).All)
        {
            // A ??= can supply another implementation or publish a local.
            // Its flow graph writes through a capture, so keep the source target.
            if (operation is IAssignmentOperation assignment &&
                assignment is ISimpleAssignmentOperation or ICoalesceAssignmentOperation)
            {
                if (Symbol(assignment.Target) is { } target)
                {
                    if (!definitions.TryGetValue(target, out var values))
                    {
                        values = ImmutableArray.CreateBuilder<IOperation>();
                        definitions.AddUnique(target, values);
                        definitionOrder.Add(target);
                    }
                    values.Add(assignment.Value);
                }
                else if (!identityOnly && assignment.Target is not IFlowCaptureReferenceOperation &&
                    !CSharpOperationSemantics.IsScalar(assignment.Value.Type))
                { Exclude(assignment.Value); }
            }
            if (operation is IFlowCaptureOperation capture)
            {
                if (!captures.TryGetValue(capture.Id, out var values))
                {
                    values = ImmutableArray.CreateBuilder<IOperation>();
                    captures.AddUnique(capture.Id, values);
                    captureOrder.Add(capture.Id);
                }
                values.Add(capture.Value);
            }
            // Ownership rejects publication of comparer/deserialization state.
            // Allocation lineage survives by-value publication;
            // opaque heap effects separately invalidate its content knowledge.
            if (operation is IArgumentOperation argument && !CSharpOperationSemantics.IsScalar(argument.Value.Type) &&
                (!identityOnly || argument.Parameter?.RefKind != RefKind.None))
            { Exclude(argument.Value); }
            if (operation is ISimpleAssignmentOperation { IsRef: true } referenceAssignment)
            { Exclude(referenceAssignment.Value); }
            if (operation is IConditionalOperation { IsRef: true } conditional)
            { Exclude(conditional); }
            if (operation is IVariableDeclaratorOperation { Symbol.RefKind: not RefKind.None, Initializer: { } initializer })
            { Exclude(initializer.Value); }
            if (operation is IDeconstructionAssignmentOperation deconstruction)
            {
                Exclude(deconstruction.Target);
                // A tuple can introduce aliases outside the tracked definitions.
                // Keep allocation lineage, but relinquish exclusive ownership.
                if (!identityOnly || deconstruction.Value.Type?.IsTupleType != true)
                { Exclude(deconstruction.Value); }
            }
            if (operation is IAnonymousFunctionOperation || operation is ILocalFunctionOperation local &&
                !SymbolEqualityComparer.Default.Equals(local.Symbol, Target))
            { Exclude(operation, capturesReceiver: true); }
        }
        // Escape is an identity property, not a property of one local spelling.
        // Walk every definition backward once, including CFG captures and joins.
        // The deduplicated queues also terminate on cyclic alias definitions.
        while (!escapedSymbols.IsEmpty || !escapedCaptures.IsEmpty)
        {
            if (!escapedSymbols.IsEmpty)
            {
                escapedSymbols = escapedSymbols.Dequeue(out var symbol);
                if (definitions.TryGetValue(symbol, out var values))
                {
                    foreach (var value in values)
                    { Exclude(value); }
                }
            }
            else
            {
                escapedCaptures = escapedCaptures.Dequeue(out var capture);
                if (captures.TryGetValue(capture, out var values))
                {
                    foreach (var value in values)
                    { Exclude(value); }
                }
            }
        }
        var remaining = 4096;
        foreach (var key in definitionOrder)
        {
            var pair = new KeyValuePair<ISymbol, ImmutableArray<IOperation>.Builder>(key, definitions[key]);
            if (pair.Key is ILocalSymbol { RefKind: RefKind.None } && !excluded.Contains(pair.Key) && All(pair.Value, 0))
            {
                tracked.Add(pair.Key);
            }
        }
        foreach (var key in captureOrder)
        {
            var pair = new KeyValuePair<CaptureId, ImmutableArray<IOperation>.Builder>(key, captures[key]);
            if (!excludedCaptures.Contains(pair.Key) && All(pair.Value, 0))
            {
                trackedCaptures.Add(pair.Key);
            }
        }

        void Exclude(IOperation operation, bool capturesReceiver = false)
        {
            var pending = ImmutableStack<IOperation>.Empty.Push(operation);
            while (!pending.IsEmpty)
            {
                pending = pending.Pop(out var child);
                // A framework indexer publishes its stored value, not its owner.
                // A closure still captures the receiver used to perform that read.
                if (!capturesReceiver && child is IPropertyReferenceOperation
                    { Property: { IsIndexer: true, GetMethod: { } getter } } && (lists ? CSharpOperationSemantics.IsListStateMember(getter) : CSharpOperationSemantics.IsDefaultDictionaryStateMember(getter)))
                { continue; }
                if (Symbol(child) is { } symbol && excluded.Add(symbol))
                { escapedSymbols = escapedSymbols.Enqueue(symbol); }
                if (child is IFlowCaptureReferenceOperation capture && excludedCaptures.Add(capture.Id))
                { escapedCaptures = escapedCaptures.Enqueue(capture.Id); }
                foreach (var nested in child.ChildOperations)
                { pending = pending.Push(nested); }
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
            // A null alternative cannot dispatch to a different implementation.
            // HashSet body operations check the receiver after argument evaluation
            // and before accessing comparer or membership state.
            if (hashSetOrigins && operation.Type?.IsReferenceType == true && operation.ConstantValue is { HasValue: true, Value: null })
            { return true; }
            if (operation is IConversionOperation { OperatorMethod: null } conversion &&
                (conversion.Conversion.IsIdentity || identityOnly && conversion.Conversion.IsReference && conversion.Conversion.IsImplicit))
            { return Resolve(conversion.Operand, depth + 1); }
            if (identityOnly && operation is ISimpleAssignmentOperation { IsRef: false } assignment)
            { return Resolve(assignment.Value, depth + 1); }
            if (Symbol(operation) is { } symbol)
            {
                return !excluded.Contains(symbol) && (identityOnly && symbol is IParameterSymbol && tracked.Contains(symbol) ||
                    symbol is ILocalSymbol && definitions.TryGetValue(symbol, out var values) && All(values, depth + 1));
            }
            if (operation is IFlowCaptureReferenceOperation capture && !excludedCaptures.Contains(capture.Id) && captures.TryGetValue(capture.Id, out var captured))
            { return All(captured, depth + 1); }
            return hashSetOrigins ? CSharpOperationSemantics.IsEmptyDefaultHashSetCreation(operation) :
                lists ? CSharpOperationSemantics.IsEmptyListCreation(operation) || IsListRangeAllocation(operation) : CSharpOperationSemantics.IsEmptyDefaultDictionaryCreation(operation);
        }
    }

}
