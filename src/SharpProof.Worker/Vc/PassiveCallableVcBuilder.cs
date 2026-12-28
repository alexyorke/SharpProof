namespace SharpProof.Worker;

// Passive scalar SSA: every constraint is derived from the owned original
// instruction, and every predecessor equation is guarded by its own edge.
internal sealed class PassiveCallableVcBuilder
{
    // A successful dereference cannot have used the null arm of an "as"
    // conversion. Both verification and replay follow the non-null owner.
    internal static IrTerm WriteOwner(IrTerm value)
    {
        ArgumentNullException.ThrowIfNull(value);
        while (true)
        {
            if (value is IrCastTerm cast)
            { value = cast.Operand; }
            else if (value is IrConditionalTerm { WhenFalse: IrNullTerm } conditional)
            { value = conditional.WhenTrue; }
            else
            { return value; }
        }
    }

    internal const int MaximumSteps = 4096;
    [SuppressMessage("Design", "CA1032", Justification = "Private construction control flow has no public exception contract.")]
    private sealed class ConstructionLimitException : Exception;
    private sealed record Edge(IrTerm Reach, Dictionary<IrVarId, IrTerm> State, IrTerm? PendingException)
    {
        public IrTerm Reach { get; init; } = Reach ?? throw new System.ArgumentNullException(nameof(Reach));
        public Dictionary<IrVarId, IrTerm> State { get; init; } = State ?? throw new System.ArgumentNullException(nameof(State));
    }
    private sealed record Exit(IrTerm Reach, Dictionary<IrVarId, IrTerm> State, IrTerm? Value, int HeapStoreCount, int BlockIndex)
    {
        public IrTerm Reach { get; init; } = Reach ?? throw new System.ArgumentNullException(nameof(Reach));
        public Dictionary<IrVarId, IrTerm> State { get; init; } = State ?? throw new System.ArgumentNullException(nameof(State));
    }
    // The element and field stores made so far in program order, each under
    // its reach, over the entry contents; forgotten contents are unknown after
    // something wrote the heap without a modeled store. A store's reach is
    // false on every path that does not execute it, and a path that executes
    // it before a read processes it first, so the latest matching store
    // decides a read.
    // Element contents can be forgotten alone: an element store never
    // changes a field.
    // A store with no value represents a fresh object's scalar field defaults.
    // A missing target represents a heap invalidation at its exact reach and
    // program position; untaken branches cannot erase another path's contents.
    private readonly record struct HeapStore(IrTerm Reach, IrTerm? Target, IrTerm? Index, IrMemberId? Field, IrTerm? Value, bool ElementsOnly, int BlockIndex, IrTerm? Length)
    {
        public IrTerm Reach { get; init; } = Reach ?? throw new ArgumentNullException(nameof(Reach));
    }
    private readonly PassiveCallableCandidate _candidate;
    private readonly IrFactory _factory;
    // Read before the builder adds facts of its own.
    private readonly bool _typeTests;
    private readonly IrProgram _program;
    private readonly ImmutableHashSet<IrInstructionId> _stops;
    private readonly ImmutableArray<Assumption>.Builder _facts = ImmutableArray.CreateBuilder<Assumption>();
    private readonly Dictionary<IrBlockId, int> _blockIndices = [];
    private ulong[] _blockAncestors = [];
    private int _ancestorWordsPerBlock;
    private int _activeBlockIndex;
    private readonly Dictionary<IrId, IrTerm> _entryFieldReferences = [];
    private readonly List<IrId> _entryFieldReferenceOrder = [];
    private readonly List<(IrTerm Reach, IrTerm Value, OperationId Site)> _freshReferences = [];
    private readonly Dictionary<ProofJustification, string> _labels = [];
    private readonly Dictionary<ProofJustification, OperationId> _assumes = [];
    private readonly List<IrVarId> _model = [];
    // The model's value for each approximated havoc, and when its path reaches it.
    private readonly ImmutableArray<(IrTerm Reach, IrVarId Variable, IrVarId Choice)>.Builder _havocChoices =
        ImmutableArray.CreateBuilder<(IrTerm Reach, IrVarId Variable, IrVarId Choice)>();
    internal ImmutableArray<(IrTerm Reach, IrVarId Variable, IrVarId Choice)> HavocChoices => _havocChoices.ToImmutable();
    private readonly Dictionary<IrBlockId, List<Edge>> _incoming = [];
    private readonly List<Exit> _returns = [];
    private readonly ImmutableArray<(IrTerm Reach, IrTerm Kind)>.Builder _exceptions = ImmutableArray.CreateBuilder<(IrTerm Reach, IrTerm Kind)>();
    private readonly ImmutableArray<(IrTerm Reach, OperationId Site, int FactCount)>.Builder _allocations = ImmutableArray.CreateBuilder<(IrTerm Reach, OperationId Site, int FactCount)>();
    private readonly ImmutableArray<(IrTerm Reach, OperationId Site, IrWriteRegion Region, bool Receiver, int FactCount)>.Builder _writes = ImmutableArray.CreateBuilder<(IrTerm Reach, OperationId Site, IrWriteRegion Region, bool Receiver, int FactCount)>();
    private readonly ImmutableArray<(IrTerm Reach, OperationId Site)>.Builder _locks = ImmutableArray.CreateBuilder<(IrTerm Reach, OperationId Site)>();
    private readonly ImmutableArray<(int Ordinal, IrTerm Reach, IrTerm Predicate, ImmutableArray<Assumption> Facts)>.Builder _callPreconditions = ImmutableArray.CreateBuilder<(int Ordinal, IrTerm Reach, IrTerm Predicate, ImmutableArray<Assumption> Facts)>();
    private readonly Dictionary<IrInstructionId, int> _callMarkers;
    private readonly ImmutableDictionary<IrInstructionId, int> _checkpointMarkers;
    private readonly ImmutableDictionary<IrInstructionId, ImmutableArray<IrThrowInstruction>> _pendingThrows;
    private readonly ImmutableArray<(int Ordinal, IrTerm Reach, IrTerm Predicate, ImmutableArray<Assumption> Facts)>.Builder _checkpoints = ImmutableArray.CreateBuilder<(int Ordinal, IrTerm Reach, IrTerm Predicate, ImmutableArray<Assumption> Facts)>();
    internal ImmutableArray<(int Ordinal, IrTerm Reach, IrTerm Predicate, ImmutableArray<Assumption> Facts)> Checkpoints =>
        _checkpoints.ToImmutable();
    private readonly ImmutableArray<IrTerm>.Builder _potentialExceptionAllocations = ImmutableArray.CreateBuilder<IrTerm>();
    private readonly List<IrTerm> _rangeGuards = [];
    // Opaque calls: each may allocate, write and synchronize.
    private readonly ImmutableArray<(IrTerm Reach, IrOpaqueCallEffects Effects)>.Builder _opaqueCalls = ImmutableArray.CreateBuilder<(IrTerm Reach, IrOpaqueCallEffects Effects)>();
    // Approximated field and element reads.
    private readonly ImmutableArray<IrTerm>.Builder _reads = ImmutableArray.CreateBuilder<IrTerm>();
    internal ImmutableArray<IrTerm> Reads => _reads.ToImmutable();
    private readonly ImmutableHashSet<IrInstructionId> _sequenceReaders;
    // Static field reads, which observable purity excludes.
    private readonly ImmutableArray<IrTerm>.Builder _ambientReads = ImmutableArray.CreateBuilder<IrTerm>();
    internal ImmutableArray<IrTerm> AmbientReads => _ambientReads.ToImmutable();
    private readonly List<(IrTerm Predicate, OperationId Site)> _exceptionFacts = [];
    private readonly Dictionary<IrVarId, IrVarId> _oldInputs = [];
    private readonly Dictionary<IrVarId, IrVarId> _inputBindings = [];
    private int _fresh;
    private bool _hasStringConcat;
    // Some string is used as an object, so the identity of a computed one shows.
    private bool _observesStringIdentity;
    private readonly List<HeapStore> _heapStores = [];
    private bool _hasUnmodeledStringAllocations;
    private readonly CancellationToken _cancellationToken;
    private int _remainingWork = MaximumSteps * WorkerBudgets.DefaultMaximumExpressionDepth;
    internal PassiveCallableCandidate Candidate => _candidate;

    // `this` is never null; an entry witness must respect it.
    internal const string ReceiverLabel = "input:receiver";

    internal static Assumption ReceiverAssumption(IrFactory factory, IrVarId receiver, OperationId site)
    {
        RepositoryParameterGuard.ThrowIfInvalid(receiver.IsDefault, nameof(receiver));
        RepositoryParameterGuard.ThrowIfInvalid(site.IsDefault, nameof(site));
        System.ArgumentNullException.ThrowIfNull(factory);
        var value = factory.Variable(receiver);
        return new(factory, factory.Unary(IrUnaryOperator.Not, factory.Binary(IrBinaryOperator.Equal, value, factory.Null(value.Type))),
            new LoweredJustification(site));
    }
    internal ImmutableArray<(IrTerm Reach, IrTerm Kind)> Exceptions => _exceptions.ToImmutable();
    // Each explicit throw site carries its own exception code, so a claim can
    // admit the sites whose static type it allows.
    internal const int ExplicitSiteCode = 1024;
    private readonly ImmutableArray<OperationId>.Builder _explicitSites = ImmutableArray.CreateBuilder<OperationId>();
    internal ImmutableArray<OperationId> ExplicitSites => _explicitSites.ToImmutable();
    internal ImmutableArray<(IrTerm Reach, OperationId Site, int FactCount)> Allocations => _allocations.ToImmutable();
    internal ImmutableArray<(IrTerm Reach, OperationId Site, IrWriteRegion Region, bool Receiver, int FactCount)> Writes => _writes.ToImmutable();
    internal ImmutableArray<(IrTerm Reach, OperationId Site)> Locks => _locks.ToImmutable();
    internal ImmutableArray<(int Ordinal, IrTerm Reach, IrTerm Predicate, ImmutableArray<Assumption> Facts)> CallPreconditions =>
        _callPreconditions.ToImmutable();
    internal ImmutableArray<IrTerm> PotentialExceptionAllocations => _potentialExceptionAllocations.ToImmutable();
    internal ImmutableArray<(IrTerm Reach, IrOpaqueCallEffects Effects)> OpaqueCalls => _opaqueCalls.ToImmutable();
    // Indices into OpaqueCalls of recursive calls into the verified root.
    private readonly ImmutableHashSet<int>.Builder _inductiveRootCalls = ImmutableHashSet.CreateBuilder<int>();
    internal ImmutableHashSet<int> InductiveRootCalls => _inductiveRootCalls.ToImmutable();
    internal bool HasUnmodeledAllocations => _hasUnmodeledStringAllocations;
    internal ImmutableArray<Assumption> Facts => _facts.ToImmutable();
    internal ImmutableArray<IrVarId> Model => [.. _model.Distinct()];
    internal ImmutableDictionary<ProofJustification, string> Labels => _labels.ToImmutableDictionary();
    internal ImmutableDictionary<ProofJustification, OperationId> Assumes => _assumes.ToImmutableDictionary();

    private PassiveCallableVcBuilder(PassiveCallableCandidate candidate, CancellationToken cancellationToken,
        PassiveLoopCutter.Encoding? encoding = null)
    {
        System.ArgumentNullException.ThrowIfNull(candidate);
        _candidate = candidate;
        _factory = candidate.Factory;
        _typeTests = _factory.HasTypeTests;
        _program = encoding?.Program ?? candidate.Program;
        _sequenceReaders = IrSequenceReads.Readers(_program, cancellationToken);
        _stops = encoding?.Stops ?? [];
        var originalMarkers = new Dictionary<IrInstructionId, int>(candidate.CallPreconditions.Length);
        for (var ordinal = 0; ordinal < candidate.CallPreconditions.Length; ordinal++)
        {
            var clause = candidate.CallPreconditions[ordinal];
            originalMarkers.Add(clause.Value is null || clause.Safe is null || clause.Marker.IsDefault
                ? throw new ArgumentException("Value must be initialized.", nameof(candidate))
                : clause.Marker, ordinal);
        }
        if (encoding == null)
        { _callMarkers = originalMarkers; }
        else
        {
            _callMarkers = new Dictionary<IrInstructionId, int>(encoding.CallMarkers.Count);
            foreach (var row in encoding.CallMarkers)
            { _callMarkers.Add(row.Key, originalMarkers[row.Value]); }
        }
        _checkpointMarkers = encoding?.Checkpoints ?? ImmutableDictionary<IrInstructionId, int>.Empty;
        _pendingThrows = encoding?.PendingThrows ?? ImmutableDictionary<IrInstructionId, ImmutableArray<IrThrowInstruction>>.Empty;
        _cancellationToken = cancellationToken;
    }

    internal static bool TryBuild(PassiveCallableCandidate candidate,
        out PassiveCallableVcPlan? plan, out WorkerClaimReason failure, CancellationToken cancellationToken)
    {
        ArgumentNullGuard.NotNull(candidate, nameof(candidate));
        cancellationToken.ThrowIfCancellationRequested();
        var builder = new PassiveCallableVcBuilder(candidate, cancellationToken);
        try
        {
            if (candidate.Program.Blocks.Length > MaximumSteps)
            { throw new ConstructionLimitException(); }
            var order = IrBlockOrder.TryCreateAcyclicOrder(candidate.Program, amount => { builder.Spend(amount); return true; }, out var orderFailure);
            if (orderFailure == IrAcyclicOrderFailure.CyclicControlFlow)
            {
                if (!PassiveLoopCutter.TryCreate(candidate, out var proof, out var search, out failure, cancellationToken))
                { plan = null; return false; }
                var searchPlan = new PassiveCallableVcBuilder(candidate, cancellationToken, search).Build(boundedSearch: true);
                plan = searchPlan == null ? null : new PassiveCallableVcBuilder(candidate, cancellationToken, proof).Build(searchPlan);
            }
            else
            { plan = order.IsDefault ? null : builder.Build(); }
        }
        catch (ConstructionLimitException)
        { plan = null; failure = WorkerClaimReason.ResourceLimit; return false; }
        failure = plan == null ? WorkerClaimReason.UnsupportedBody : WorkerClaimReason.None;
        return plan != null;
    }

    // A proof plan whose loop headers assume the given invariants.
    internal static PassiveCallableVcPlan? TryBuildWithInvariants(PassiveCallableCandidate candidate,
        ImmutableArray<PassiveLoopCutter.Invariant> invariants, CancellationToken cancellationToken)
    {
        ArgumentNullGuard.NotNull(candidate, nameof(candidate));
        if (PassiveLoopCutter.TryEncodeWithInvariants(candidate, invariants, cancellationToken) is not { } encoding)
        { return null; }
        try
        { return new PassiveCallableVcBuilder(candidate, cancellationToken, encoding).Build(); }
        catch (ConstructionLimitException)
        { return null; }
    }

    private PassiveCallableVcPlan? Build(PassiveCallableVcPlan? loopSearch = null, bool boundedSearch = false)
    {
        var program = _program;
        _hasStringConcat = _candidate.Requires.Concat(_candidate.Ensures)
            .Any(clause => HasStringConcat(clause.Value) || HasStringConcat(clause.Safe)) ||
            program.Blocks.SelectMany(block => block.Instructions).Any(instruction =>
                HasStringConcat(instruction switch
                {
                    IrAssignInstruction assign => assign.Value,
                    IrBranchInstruction branch => branch.Condition,
                    IrAssumeInstruction assume => assume.Condition,
                    IrReturnInstruction returned => returned.Value,
                    _ => null
                }));
        _observesStringIdentity = _hasStringConcat &&
            (_candidate.Requires.Concat(_candidate.Ensures)
                .Any(clause => UsesStringAsObject(clause.Value) || UsesStringAsObject(clause.Safe)) ||
            program.Blocks.SelectMany(block => block.Instructions)
                .SelectMany(IrInstructionFacts.ReadTerms).Any(UsesStringAsObject));
        var stringAllocationSites = program.Blocks.SelectMany(block => block.Instructions)
            .OfType<IrAllocationInstruction>().Where(allocation => allocation.AllocatedType == _factory.StringType)
            .Select(allocation => allocation.Operation).ToImmutableHashSet();
        _hasUnmodeledStringAllocations = _candidate.Requires.Concat(_candidate.Ensures)
            .Any(clause => HasStringConcat(clause.Value) || HasStringConcat(clause.Safe)) ||
            program.Blocks.SelectMany(block => block.Instructions).Any(instruction =>
                instruction is IrAssignInstruction assign && !_callMarkers.ContainsKey(assign.Id) &&
                    HasStringConcat(assign.Value) && !stringAllocationSites.Contains(assign.Operation) ||
                instruction is IrReturnInstruction returned && HasStringConcat(returned.Value) ||
                instruction is IrBranchInstruction branch && HasStringConcat(branch.Condition) ||
                instruction is IrAssumeInstruction assume && HasStringConcat(assume.Condition));
        var order = IrBlockOrder.TryCreateAcyclicOrder(program, amount => { Spend(amount); return true; }, out var failure);
        if (failure != IrAcyclicOrderFailure.None ||
            _candidate.Result is { } result && (!Scalar(_factory.GetVariableInfo(result).Type) ||
                !Scalar(_factory.GetVariableInfo(result).Type, arrayDepth: 1) && !program.HasFreshArrayResult(result)) ||
            _candidate.Requires.Any(clause => !Term(clause.Value, entryFields: true) || !Term(clause.Safe, entryFields: true)) ||
            _candidate.Ensures.Any(clause => !Term(clause.Value) || !Term(clause.Safe)))
        { return null; }
        if (HasStringObservationAfterWrite(program, order))
        { return null; }
        var instructions = 0;
        for (var blockIndex = 0; blockIndex < order.Length; blockIndex++)
        {
            Spend();
            var blockId = order[blockIndex];
            _blockIndices.Add(blockId, blockIndex);
            instructions += program.GetBlock(blockId).Instructions.Length;
            if (instructions > MaximumSteps)
            { throw new ConstructionLimitException(); }
        }
        // A store on a sibling CFG path cannot affect this block's reads.
        // Bitsets retain graph reachability without expanding path predicates.
        _ancestorWordsPerBlock = (order.Length >> 6) + 1;
        _blockAncestors = new ulong[order.Length * _ancestorWordsPerBlock];
        for (var blockIndex = 0; blockIndex < order.Length; blockIndex++)
        {
            Spend();
            var blockId = order[blockIndex];
            var rowOffset = blockIndex * _ancestorWordsPerBlock;
            _blockAncestors[rowOffset + (blockIndex >> 6)] |= 1UL << (blockIndex & 63);
            // The acyclic-order check already validated each reachable terminator.
            var successors = IrInstructionFacts.TryGetSuccessors(program.GetBlock(blockId).Terminator).GetValueOrDefault();
            if (successors.First is { } first)
            {
                var targetOffset = _blockIndices[first] * _ancestorWordsPerBlock;
                for (var word = 0; word < _ancestorWordsPerBlock; word++)
                { _blockAncestors[targetOffset + word] |= _blockAncestors[rowOffset + word]; }
            }
            if (successors.Second is { } second)
            {
                var targetOffset = _blockIndices[second] * _ancestorWordsPerBlock;
                for (var word = 0; word < _ancestorWordsPerBlock; word++)
                { _blockAncestors[targetOffset + word] |= _blockAncestors[rowOffset + word]; }
            }
        }
        var entry = program.GetBlock(program.Entry).Instructions[0].Operation;
        var initial = new Dictionary<IrVarId, IrTerm>(_candidate.Parameters.Length * 2);
        // Effect ownership follows the path by which the target was obtained.
        // An argument can equal this at run time and still be an argument write.
        var origins = new Dictionary<IrId, (IrTerm? ReceiverPath, bool OnlyInputs)>();
        (IrTerm? ReceiverPath, bool OnlyInputs) Origin(IrTerm owner)
        {
            return origins.GetValueOrDefault(WriteOwner(owner).Id);
        }
        foreach (var parameter in _candidate.Parameters)
        {
            Spend();
            if (!Scalar(_factory.GetVariableInfo(parameter.Entry).Type))
            { return null; }
            initial[parameter.Entry] = _factory.Variable(parameter.Entry);
            initial[parameter.Current] = _factory.Variable(parameter.Entry);
            if (_factory.GetTypeInfo(initial[parameter.Entry].Type).Kind == IrTypeKind.Reference)
            {
                var receiver = _candidate.HasReceiver && parameter.Entry == _candidate.Parameters[^1].Entry;
                origins.Add(initial[parameter.Entry].Id, (receiver ? _factory.Boolean(true) : null, true));
            }
            _oldInputs.Add(parameter.Old, parameter.Entry);
            _inputBindings.Add(parameter.Entry, parameter.Entry);
            _inputBindings.Add(parameter.Current, parameter.Entry);
            _model.Add(parameter.Entry);
            _model.Add(parameter.Current);
            // Replay initializes original current storage from this model
            // identity before running the original entry assignments.
            Fact(Equal(_factory.Variable(parameter.Current), _factory.Variable(parameter.Entry)), entry, "input");
        }

        _incoming.Add(program.Entry, [new(_factory.Boolean(true), initial, null)]);
        var freshSeen = new HashSet<IrId>();
        for (var blockIndex = 0; blockIndex < order.Length; blockIndex++)
        {
            Spend();
            var blockId = order[blockIndex];
            _activeBlockIndex = blockIndex;
            var block = program.GetBlock(blockId);
            var site = block.Instructions[0].Operation;
            var predecessors = _incoming[blockId];
            IrTerm reach = Fresh(_factory.BooleanType);
            Fact(Equal(reach, DisjoinEdges(predecessors)), site, "reach");
            var firstState = predecessors[0].State;
            var state = new Dictionary<IrVarId, IrTerm>(firstState.Count);
            var stateOrder = new List<IrVarId>(firstState.Count);
            void SetState(IrVarId variable, IrTerm replacement)
            {
                if (!state.ContainsKey(variable))
                { stateOrder.Add(variable); }
                state[variable] = replacement;
            }
            var candidateVariables = new IrVarId[firstState.Count];
            var candidatePosition = 0;
            foreach (var variable in firstState.Keys)
            { candidateVariables[candidatePosition++] = variable; }
            Array.Sort(candidateVariables, static (left, right) => left.Value.CompareTo(right.Value));
            for (var variableIndex = 0; variableIndex < candidateVariables.Length; variableIndex++)
            {
                var variable = candidateVariables[variableIndex];
                Spend(predecessors.Count);
                var incomingValue = firstState[variable];
                var allPresent = true;
                var allSame = true;
                for (var predIndex = 1; predIndex < predecessors.Count; predIndex++)
                {
                    if (!predecessors[predIndex].State.TryGetValue(variable, out var predValue))
                    { allPresent = false; break; }
                    if (predValue.Id != incomingValue.Id)
                    { allSame = false; }
                }
                if (!allPresent)
                { continue; }
                if (allSame)
                {
                    state.Add(variable, incomingValue);
                    stateOrder.Add(variable);
                    continue;
                }
                var anyConcat = false;
                for (var predIndex = 0; predIndex < predecessors.Count; predIndex++)
                {
                    if (HasStringConcat(predecessors[predIndex].State[variable]))
                    { anyConcat = true; break; }
                }
                if (anyConcat)
                {
                    // As at the assignment, keep a concatenation's value
                    // expression: SAT replay cannot reproduce the identity of a
                    // fresh SSA reference equated with a new allocation.
                    var merged = predecessors[^1].State[variable];
                    for (var index = predecessors.Count - 2; index >= 0; index--)
                    { merged = _factory.Conditional(predecessors[index].Reach, predecessors[index].State[variable], merged); }
                    state.Add(variable, merged);
                    stateOrder.Add(variable);
                    continue;
                }
                var phi = Fresh(_factory.GetVariableInfo(variable).Type);
                IrTerm? receiverPath = null;
                var onlyInputs = true;
                for (var predIndex = 0; predIndex < predecessors.Count; predIndex++)
                {
                    var predecessor = predecessors[predIndex];
                    var incoming = predecessor.State[variable];
                    Fact(Guard(predecessor.Reach, Equal(phi, incoming)), site, "phi");
                    var origin = Origin(incoming);
                    onlyInputs &= origin.OnlyInputs;
                    if (origin.ReceiverPath is { } path)
                    {
                        var viaReceiver = And(predecessor.Reach, path);
                        receiverPath = receiverPath == null ? viaReceiver : Or(receiverPath, viaReceiver);
                    }
                }
                if (receiverPath != null || onlyInputs)
                { origins.Add(phi.Id, (receiverPath, onlyInputs)); }
                state.Add(variable, phi);
                stateOrder.Add(variable);
            }
            IrTerm? pendingException = null;
            if (predecessors.All(edge => edge.PendingException != null))
            {
                pendingException = predecessors[0].PendingException!;
                if (predecessors.Any(edge => edge.PendingException!.Id != pendingException.Id))
                {
                    pendingException = Fresh(_factory.IntegerType);
                    foreach (var predecessor in predecessors)
                    {
                        Spend();
                        _exceptionFacts.Add((Guard(predecessor.Reach, Equal(pendingException, predecessor.PendingException!)), site));
                    }
                }
            }
            foreach (var instruction in block.Instructions)
            {
                Spend();
                if (_sequenceReaders.Contains(instruction.Id))
                { _reads.Add(reach); }
                switch (instruction)
                {
                    case IrAllocationInstruction allocation:
                        var stringAllocation = _factory.GetTypeInfo(allocation.AllocatedType).Kind == IrTypeKind.String;
                        IrTerm? arrayLength = null;
                        if (allocation.Length is { } dimension)
                        {
                            if (!TryRewrite(dimension, state, out arrayLength))
                            { return null; }
                            var validLength = _factory.Binary(IrBinaryOperator.GreaterThanOrEqual, arrayLength, _factory.Integer(0));
                            var invalidLength = And(reach, Not(validLength));
                            _exceptions.Add((invalidLength, _factory.Integer((int)(stringAllocation ? IrExceptionKind.ArgumentOutOfRange : IrExceptionKind.Overflow))));
                            _potentialExceptionAllocations.Add(invalidLength);
                            reach = And(reach, validLength);
                        }
                        var allocationReach = stringAllocation && arrayLength != null
                            ? And(reach, _factory.Binary(IrBinaryOperator.GreaterThan, arrayLength, _factory.Integer(0))) : reach;
                        _allocations.Add((allocationReach, allocation.Operation, _facts.Count));
                        if (allocation.Target is { } allocatedTarget)
                        {
                            if (_inputBindings.TryGetValue(allocatedTarget, out var allocatedInput) && allocatedInput == allocatedTarget)
                            { return null; }
                            var allocated = Fresh(allocation.AllocatedType);
                            Fact(Guard(reach, Not(Equal(allocated, _factory.Null(allocated.Type)))), allocation.Operation, "allocation-nonnull");
                            // The object's runtime type, when the allocation records one.
                            // Only a type test reads it; without one the fact is unused.
                            if (_typeTests && _factory.TryGetAllocationRuntimeType(allocation.Operation, out var runtimeType))
                            { Fact(Guard(reach, _factory.TypeTest(allocated, runtimeType, exact: true)), allocation.Operation, "allocation-runtime-type"); }
                            if (_factory.GetTypeInfo(allocation.AllocatedType).Kind == IrTypeKind.Reference)
                            {
                                Spend(_heapStores.Count);
                                var owner = allocated.Type == _factory.ObjectType ? allocated : _factory.Cast(_factory.ObjectType, allocated);
                                _heapStores.Add(new(reach, owner, null, null, null, false, blockIndex, null));
                            }
                            if (arrayLength != null)
                            { Fact(Guard(reach, Equal(_factory.Length(allocated), arrayLength)), allocation.Operation, "array-length"); }
                            // A default array initializes every primitive element. A
                            // heap slot with no index or field denotes that whole-array
                            // initialization; later indexed stores override it.
                            if (arrayLength != null && allocation.InitialValues.IsEmpty &&
                                _factory.GetTypeInfo(allocation.AllocatedType).ElementType is { } elementType)
                            {
                                var elementInfo = _factory.GetTypeInfo(elementType);
                                IrTerm? zero = elementInfo.Kind == IrTypeKind.Boolean ? _factory.Boolean(false)
                                    : elementInfo.Kind == IrTypeKind.Integer ? _factory.Integer(elementType, 0L) : null;
                                if (zero != null)
                                {
                                    Spend(_heapStores.Count);
                                    _heapStores.Add(new(reach, allocated, null, null, zero, false, blockIndex, null));
                                }
                            }
                            // The sequence encoder observes only scalar elements.
                            // Reference contents remain an overapproximation.
                            for (var index = 0; !stringAllocation && index < allocation.InitialValues.Length &&
                                _factory.GetTypeInfo(allocation.InitialValues[index].Type).Kind is IrTypeKind.Boolean or IrTypeKind.Integer; index++)
                            {
                                Spend();
                                Fact(Guard(reach, Equal(_factory.SequenceAccess(allocated, _factory.Integer(index)),
                                    allocation.InitialValues[index])), allocation.Operation, "array-initializer");
                                // Initialization occurs after earlier heap invalidations.
                                // Keep it in the ordered overlay, like an element store.
                                Spend(_heapStores.Count);
                                _heapStores.Add(new(reach, allocated, _factory.Integer(index), null, allocation.InitialValues[index], false, blockIndex, null));
                            }
                            var referenceObject = _factory.GetTypeInfo(allocated.Type).Kind is IrTypeKind.Reference or IrTypeKind.Sequence;
                            if (referenceObject)
                            { _freshReferences.Add((reach, allocated, allocation.Operation)); }
                            // Entry field values denote objects that existed before
                            // this allocation, even when no local holds them.
                            if (!stringAllocation)
                            {
                                freshSeen.Clear();
                                var freshOwner = referenceObject && allocated.Type != _factory.ObjectType ? _factory.Cast(_factory.ObjectType, allocated) : allocated;
                                void EmitFreshness(IrTerm existing)
                                {
                                    if (!freshSeen.Add(existing.Id) ||
                                        !(existing.Type == allocated.Type || referenceObject &&
                                            _factory.GetTypeInfo(existing.Type).Kind is IrTypeKind.Reference or IrTypeKind.Sequence or IrTypeKind.String))
                                    { return; }
                                    Spend();
                                    var existingOwner = referenceObject && existing.Type != _factory.ObjectType ? _factory.Cast(_factory.ObjectType, existing) : existing;
                                    Fact(Guard(And(reach, EntryOwnerExists(existing)), Not(Equal(freshOwner, existingOwner))), allocation.Operation, "allocation-fresh");
                                }
                                for (var stateIdx = 0; stateIdx < stateOrder.Count; stateIdx++)
                                { EmitFreshness(state[stateOrder[stateIdx]]); }
                                for (var fieldIdx = 0; fieldIdx < _entryFieldReferenceOrder.Count; fieldIdx++)
                                { EmitFreshness(_entryFieldReferences[_entryFieldReferenceOrder[fieldIdx]]); }
                            }
                            SetState(allocatedTarget, allocated);
                        }
                        break;
                    case IrLockInstruction synchronization:
                        if (!TryRewrite(synchronization.Receiver, state, out _))
                        { return null; }
                        _locks.Add((reach, synchronization.Operation));
                        break;
                    case IrWriteInstruction write:
                        IrTerm? receiverWrite = null;
                        var region = write.Region;
                        IrTerm? storedTarget = null;
                        if (write.Target is { } stored && (write.IsStore || region == IrWriteRegion.Field) &&
                            !TryRewrite(stored, state, out storedTarget))
                        { return null; }
                        if (storedTarget != null && region is IrWriteRegion.Field or IrWriteRegion.Parameter)
                        {
                            var owner = Origin(storedTarget);
                            receiverWrite = owner.ReceiverPath;
                            // The receiver can be known even when the field's
                            // value is unmodeled. A callee parameter alone
                            // cannot establish that it was an entry argument.
                            region = owner.OnlyInputs && receiverWrite is not IrBooleanTerm { Value: true }
                                ? IrWriteRegion.Parameter : IrWriteRegion.Field;
                        }
                        if (storedTarget != null && write.Value is { } storedValue)
                        {
                            IrTerm? storedPosition = null;
                            IrTerm? storedLength = null;
                            if (write.Index is { } storedIndex && !TryRewrite(storedIndex, state, out storedPosition) ||
                                write.Length is { } rangeLength && !TryRewrite(rangeLength, state, out storedLength) ||
                                !TryRewrite(storedValue, state, out var storedElement))
                            { return null; }
                            if (storedLength != null)
                            {
                                var validRange = And(Not(Equal(storedTarget, _factory.Null(storedTarget.Type))),
                                    And(_factory.Binary(IrBinaryOperator.GreaterThanOrEqual, storedPosition!, _factory.Integer(0)),
                                        And(_factory.Binary(IrBinaryOperator.GreaterThanOrEqual, storedLength, _factory.Integer(0)),
                                            And(_factory.Binary(IrBinaryOperator.LessThanOrEqual, storedPosition!, _factory.Length(storedTarget)),
                                                _factory.Binary(IrBinaryOperator.LessThanOrEqual, storedLength,
                                                    _factory.Binary(IrBinaryOperator.Subtract, _factory.Length(storedTarget), storedPosition!))))));
                                // Malformed imported IR cannot earn a proof by wrapping its
                                // end position or treating a negative range as an empty one.
                                // Prove the operational precondition on every reached write;
                                // concrete replay independently rejects invalid ranges.
                                _rangeGuards.Add(Guard(reach, validRange));
                                _opaqueCalls.Add((And(reach, Not(validRange)), IrOpaqueCallEffects.All));
                            }
                            Spend(_heapStores.Count);
                            _heapStores.Add(new(reach, storedTarget, storedPosition, write.Field, storedElement, false, blockIndex, storedLength));
                        }
                        else if (write.Region == IrWriteRegion.Element)
                        { _heapStores.Add(new(reach, null, null, null, null, true, blockIndex, null)); }
                        else if (write.Region is IrWriteRegion.Field or IrWriteRegion.Parameter or IrWriteRegion.Unknown)
                        { _heapStores.Add(new(reach, null, null, null, null, false, blockIndex, null)); }
                        if (!IrWriteSites.IsLoopCell(_factory, write))
                        {
                            region = IrWriteSites.IsObservable(_factory, write) ? region : IrWriteRegion.Local;
                            if (receiverWrite is null or IrBooleanTerm { Value: true })
                            { _writes.Add((reach, write.Operation, region, receiverWrite != null, _facts.Count)); }
                            else
                            {
                                _writes.Add((And(reach, receiverWrite), write.Operation, region, true, _facts.Count));
                                _writes.Add((And(reach, Not(receiverWrite)), write.Operation, region, false, _facts.Count));
                            }
                        }
                        break;
                    case IrCallInstruction call:
                        if (call.Receiver != null || call.Target != null)
                        { return null; }
                        foreach (var argument in call.Arguments)
                        {
                            if (!TryRewrite(argument, state, out _))
                            { return null; }
                        }
                        var effects = IrOpaqueCallSite.Effects(_factory, call.Operation);
                        if (IrOpaqueCallSite.IsInductiveRootCall(_factory, call.Operation))
                        { _inductiveRootCalls.Add(_opaqueCalls.Count); }
                        _opaqueCalls.Add((reach, effects));
                        if ((effects & IrOpaqueCallEffects.Writes) != 0)
                        { _heapStores.Add(new(reach, null, null, null, null, false, blockIndex, null)); }
                        break;
                    case IrAssignInstruction assign:
                        if (_inputBindings.TryGetValue(assign.Target, out var assignedInput) && assignedInput == assign.Target ||
                            !TryRewrite(_observesStringIdentity ? Evaluated(assign.Value) : assign.Value, state, out var value))
                        { return null; }
                        if (assign.Value is IrBinaryTerm { Operator: IrBinaryOperator.StringConcat } &&
                            value is IrBinaryTerm { Operator: IrBinaryOperator.StringConcat } concat)
                        {
                            // An executed concatenation has a representable result
                            // only on its successful path. Keep this body fact local
                            // to the capture, so untaken branches preserve inputs.
                            var wide = _factory.GetOrCreateIntegerType(64, true);
                            var sum = _factory.Binary(IrBinaryOperator.Add,
                                _factory.Cast(wide, _factory.Length(concat.Left)), _factory.Cast(wide, _factory.Length(concat.Right)));
                            Fact(Guard(reach, _factory.Binary(IrBinaryOperator.LessThanOrEqual, sum,
                                _factory.Integer(wide, int.MaxValue))), assign.Operation, "concat-length");
                        }
                        if (_callMarkers.TryGetValue(assign.Id, out var callOrdinal))
                        {
                            // Later point assumptions must not prove an earlier
                            // call obligation by excluding its execution prefix.
                            Spend(_facts.Count);
                            _callPreconditions.Add((callOrdinal, reach, value, [.. _facts]));
                        }
                        if (_checkpointMarkers.TryGetValue(assign.Id, out var invariantOrdinal))
                        {
                            Spend(_facts.Count);
                            _checkpoints.Add((invariantOrdinal, reach, value, [.. _facts]));
                        }
                        // Replay keeps array and nominal model variables separate
                        // without assignability evidence. Retain this widening of
                        // a frozen array as an expression so the interpreter can
                        // reuse the actual array identity, including null.
                        if (value is IrCastTerm { Operand: IrCastTerm { Operand: IrVariableTerm or IrEmptyArrayTerm } bridge } &&
                            bridge.Type == _factory.ObjectType && _factory.GetTypeInfo(bridge.Operand.Type).Kind == IrTypeKind.Sequence)
                        {
                            SetState(assign.Target, value);
                            break;
                        }
                        if (value is IrStringTerm or IrCastTerm { Operand: IrStringTerm } || HasStringConcat(value))
                        {
                            // This domain observes strings through nullness and
                            // length, not allocation identity. Preserve the value
                            // expression instead of asking SAT replay to reproduce
                            // a freshly allocated SSA reference or an abstract
                            // observation (such as its length) of that reference.
                            SetState(assign.Target, value);
                            break;
                        }
                        var assigned = Fresh(_factory.GetVariableInfo(assign.Target).Type);
                        Fact(Guard(reach, Equal(assigned, value)), assign.Operation, "write");
                        if (value is IrCastTerm or IrConditionalTerm)
                        {
                            var assignedOrigin = Origin(value);
                            if (assignedOrigin.OnlyInputs || assignedOrigin.ReceiverPath != null)
                            { origins.Add(assigned.Id, assignedOrigin); }
                        }
                        // Rewritten array reads already denote a fixed heap snapshot.
                        // Forward those atoms and one arithmetic term of frozen operands
                        // to avoid bit-blasting duplicate arithmetic circuits. A
                        // widened operand stays the same term as a contract's
                        // widening of that input, so equal products share one
                        // circuit instead of needing a multiplier equivalence.
                        SetState(assign.Target, value is IrVariableTerm or IrBooleanTerm or IrIntegerTerm or IrNullTerm or IrEmptyArrayTerm or
                            IrSequenceAccessTerm { Sequence: IrVariableTerm, Index: IrVariableTerm or IrIntegerTerm } ||
                            IsIntegerCastOfAtom(value) || IsConstantSumOfAtom(value) ||
                            value is IrBinaryTerm
                            {
                                Operator: IrBinaryOperator.Multiply or IrBinaryOperator.Divide or IrBinaryOperator.Remainder
                            } arithmetic && IsArithmeticOperand(arithmetic.Left) && IsArithmeticOperand(arithmetic.Right)
                            ? value : assigned);
                        break;
                    case IrHavocInstruction havoc:
                        if (havoc.HavocKind is IrHavocKind.Memory or IrHavocKind.VariablesAndMemory &&
                            havoc.Origin == IrHavocOrigin.Approximation)
                        { _heapStores.Add(new(reach, null, null, null, null, false, blockIndex, null)); }
                        else if (havoc.HavocKind != IrHavocKind.Variables ||
                            havoc.Origin is not (IrHavocOrigin.Input or IrHavocOrigin.Approximation))
                        { return null; }
                        if (havoc.Origin == IrHavocOrigin.Approximation && IrOperationSites.ReadsState(_factory, havoc.Operation))
                        {
                            _reads.Add(reach);
                            if (IrOperationSites.ReadsStaticField(_factory, havoc.Operation))
                            { _ambientReads.Add(reach); }
                        }
                        foreach (var variable in havoc.Variables)
                        {
                            Spend();
                            var type = _factory.GetVariableInfo(variable).Type;
                            if (!Scalar(type))
                            { return null; }
                            var replacement = Fresh(type);
                            if (havoc.Origin == IrHavocOrigin.Approximation)
                            { _havocChoices.Add((reach, variable, replacement.Variable)); }
                            if (havoc.Origin == IrHavocOrigin.Input)
                            {
                                if (!_inputBindings.TryGetValue(variable, out var input))
                                { return null; }
                                Fact(Guard(reach, Equal(replacement, _factory.Variable(input))), havoc.Operation, "input-havoc");
                            }
                            else if (_inputBindings.TryGetValue(variable, out var approximatedInput) && approximatedInput == variable)
                            { return null; }
                            else if (_candidate.TrustsExceptionMessages && type == _factory.BooleanType &&
                                (IrOpaqueCallSite.ExceptionInitializationKind(_factory, havoc.Operation) != null ||
                                 IrOpaqueCallSite.ScalarExceptionInitializationKind(_factory, havoc.Operation) != null ||
                                 IrOpaqueCallSite.ExceptionResourceLockKind(_factory, havoc.Operation) != null))
                            {
                                // The opted-in assumption: the framework's
                                // resource message path is not taken.
                                Fact(Not(replacement), havoc.Operation, ExceptionMessageTrust.FactLabel);
                            }
                            SetState(variable, replacement);
                        }
                        if (pendingException != null && _pendingThrows.TryGetValue(havoc.Id, out var possibleThrows))
                        {
                            var incomingException = pendingException;
                            pendingException = Fresh(_factory.IntegerType);
                            var range = Equal(pendingException, incomingException);
                            var codes = ImmutableHashSet.CreateBuilder<int>();
                            foreach (var possibleThrow in possibleThrows)
                            {
                                Spend();
                                var possibleCode = ExceptionCode(possibleThrow);
                                if (codes.Add(possibleCode))
                                { range = Or(range, Equal(pendingException, _factory.Integer(possibleCode))); }
                            }
                            _exceptionFacts.Add((Guard(reach, range), havoc.Operation));
                        }
                        break;
                    case IrAssumeInstruction assume:
                        if (!TryRewrite(assume.Condition, state, out var condition))
                        { return null; }
                        var filtered = Fresh(_factory.BooleanType);
                        Fact(Equal(filtered, And(reach, condition)), assume.Operation, "assume", userAssume: !_stops.Contains(assume.Id));
                        reach = filtered;
                        break;
                    case IrBranchInstruction branch:
                        if (!TryRewrite(branch.Condition, state, out var branchCondition))
                        { return null; }
                        AddEdge(branch.WhenTrue, And(reach, branchCondition), state, pendingException, branch.Operation);
                        AddEdge(branch.WhenFalse, And(reach, Not(branchCondition)), state, pendingException, branch.Operation);
                        break;
                    case IrGotoInstruction go:
                        AddEdge(go.Target, reach, state, pendingException, go.Operation);
                        break;
                    case IrThrowInstruction thrown:
                        // Constructing a runtime fault can allocate even when
                        // a handler prevents it from escaping the callable.
                        _potentialExceptionAllocations.Add(reach);
                        AddEdge(thrown.Target, reach, state, _factory.Integer(ExceptionCode(thrown)), thrown.Operation);
                        break;
                    case IrExceptionalExitInstruction:
                        // Never assume validity to delete an executable naked
                        // exit. Every original incoming path must carry a throw.
                        if (pendingException == null)
                        { return null; }
                        _exceptions.Add((reach, pendingException));
                        break;
                    case IrReturnInstruction returned:
                        IrTerm? returnedValue = null;
                        if (returned.Value is { } expression && !TryRewrite(expression, state, out returnedValue))
                        { return null; }
                        if (_candidate.Result is { } resultVariable
                            ? returnedValue?.Type != _factory.GetVariableInfo(resultVariable).Type
                            : returnedValue != null)
                        { return null; }
                        Spend(state.Count);
                        _returns.Add(new(reach, new Dictionary<IrVarId, IrTerm>(state), returnedValue, _heapStores.Count, blockIndex));
                        break;
                    default:
                        return null;
                }
            }
        }
        var entryAssumptions = ImmutableArray.CreateBuilder<Assumption>();
        foreach (var clause in _candidate.Requires)
        {
            Spend();
            var assumption = new Assumption(_factory, And(clause.Safe, clause.Value), new LoweredJustification(clause.Operation));
            _labels.Add(assumption.Justification, "requires:" + entryAssumptions.Count.ToString(CultureInfo.InvariantCulture));
            entryAssumptions.Add(assumption);
        }
        if (_candidate.HasReceiver)
        {
            var receiver = ReceiverAssumption(_factory, _candidate.Parameters[_candidate.Parameters.Length - 1].Entry, entry);
            _labels.Add(receiver.Justification, ReceiverLabel);
            entryAssumptions.Add(receiver);
        }
        foreach (var constraint in _candidate.EntryConstraints)
        {
            Spend();
            var assumption = new Assumption(_factory, constraint, new LoweredJustification(_factory.CreateOperation("disjoint-input")));
            _labels.Add(assumption.Justification, "input:disjoint:" + entryAssumptions.Count.ToString(CultureInfo.InvariantCulture));
            entryAssumptions.Add(assumption);
        }
        var goals = ImmutableArray.CreateBuilder<IrTerm>();
        foreach (var clause in _candidate.Ensures)
        {
            Spend();
            IrTerm goal = _factory.Boolean(true);
            foreach (var returned in _returns)
            {
                Spend();
                if (!TryRewrite(clause.Value, returned.State, out var value, returned, postcondition: true, returned.HeapStoreCount) ||
                    !TryRewrite(clause.Safe, returned.State, out var safe, returned, postcondition: true, returned.HeapStoreCount))
                { return null; }
                goal = And(goal, Guard(returned.Reach, And(safe, value)));
            }
            foreach (var rangeGuard in _rangeGuards)
            { Spend(); goal = And(goal, rangeGuard); }
            goals.Add(goal);
        }
        var frozenEntryAssumptions = entryAssumptions.ToImmutable();
        var frozenGoals = goals.ToImmutable();
        IrTerm normalCompletion = _factory.Boolean(false);
        foreach (var returned in _returns)
        {
            Spend();
            normalCompletion = _factory.Binary(IrBinaryOperator.OrElse, normalCompletion, returned.Reach);
        }
        // Retain structural absence of normal exits in the kernel proof core.
        // The fresh total definition adds no restriction on inputs or paths.
        var completionVariable = Fresh(_factory.BooleanType);
        Fact(Equal(completionVariable, normalCompletion), entry, "normal-completion");
        // Preserve existing body/core labels while adding independent kind facts.
        foreach (var fact in _exceptionFacts)
        { Fact(fact.Predicate, fact.Site, "exception-kind"); }
        return new(this, frozenEntryAssumptions, frozenGoals, completionVariable, loopSearch, boundedSearch);
    }

    private int ExceptionCode(IrThrowInstruction thrown)
    {
        if (thrown.ExceptionKind != IrExceptionKind.Explicit)
        { return (int)thrown.ExceptionKind; }
        Spend(_explicitSites.Count * 2 + 1);
        if (!_explicitSites.Contains(thrown.Operation))
        { _explicitSites.Add(thrown.Operation); }
        return ExplicitSiteCode + _explicitSites.IndexOf(thrown.Operation);
    }

    private void AddEdge(IrBlockId destination, IrTerm condition, Dictionary<IrVarId, IrTerm> state,
        IrTerm? pendingException, OperationId site)
    {
        RepositoryParameterGuard.ThrowIfInvalid(destination.IsDefault, nameof(destination));
        RepositoryParameterGuard.ThrowIfInvalid(site.IsDefault, nameof(site));
        Spend(state.Count);
        var edge = Fresh(_factory.BooleanType);
        Fact(Equal(edge, condition), site, "edge");
        if (!_incoming.TryGetValue(destination, out var predecessors))
        { _incoming.Add(destination, predecessors = []); }
        predecessors.Add(new(edge, new Dictionary<IrVarId, IrTerm>(state), pendingException));
    }

    private IrVariableTerm Fresh(IrTypeId type)
    {
        RepositoryParameterGuard.ThrowIfInvalid(type.IsDefault, nameof(type));
        Spend();
        var variable = _factory.CreateVariable("passive:" + _fresh++.ToString(CultureInfo.InvariantCulture), type);
        _model.Add(variable);
        return _factory.Variable(variable);
    }

    private void Fact(IrTerm predicate, OperationId site, string kind, bool userAssume = false)
    {
        RepositoryParameterGuard.ThrowIfInvalid(site.IsDefault, nameof(site));
        Spend();
        ProofJustification justification = userAssume
            ? new UserAssumedJustification(new SourceLocationId(site.Value)) : new LoweredJustification(site);
        _labels.Add(justification, kind + ":" + _facts.Count.ToString(CultureInfo.InvariantCulture));
        if (userAssume)
        { _assumes.Add(justification, site); }
        _facts.Add(new(_factory, predicate, justification));
    }

    private bool TryRewrite(IrTerm root, Dictionary<IrVarId, IrTerm> state, out IrTerm value,
        Exit? returned = null, bool postcondition = false, int? heapStoreCount = null)
    {
        var storeCount = heapStoreCount ?? _heapStores.Count;
        var readAncestorsOffset = (returned?.BlockIndex ?? _activeBlockIndex) * _ancestorWordsPerBlock;
        if (!Term(root))
        { value = null!; return false; }
        var substitutions = new Dictionary<IrVarId, IrTerm>();
        var variables = new HashSet<IrVarId>();
        IrTraversal.CollectVariablesInto(root, variables, [], []);
        foreach (var variable in variables)
        {
            Spend();
            IrTerm? replacement;
            if (postcondition && _oldInputs.TryGetValue(variable, out var entry))
            { replacement = _factory.Variable(entry); }
            else if (postcondition && variable == _candidate.Result)
            { replacement = returned?.Value; }
            else
            { state.TryGetValue(variable, out replacement); }
            if (replacement == null)
            { value = null!; return false; }
            substitutions.Add(variable, replacement);
        }
        var consistent = true;
        var snapshotSelectors = ImmutableDictionary<IrId, IrTerm>.Empty;
        IrTerm Snapshot(IrTerm owner, Func<IrTerm, IrTerm> rewritten)
        {
            var selection = IrSnapshotReads.TrySelector(_factory, owner, _oldInputs.ContainsKey, rewritten,
                () => { Spend(); return true; }, snapshotSelectors, _cancellationToken);
            snapshotSelectors = selection.Memo;
            if (selection.Success)
            { return selection.Selector!; }
            consistent = false;
            return _factory.Boolean(false);
        }
        IrTerm? Read(IrTerm original, Func<IrTerm, IrTerm> rewritten)
        {
            if (original is IrSequenceAccessTerm access)
            { return ElementRead(access, rewritten(access.Sequence), rewritten(access.Index), Snapshot(access.Sequence, rewritten)); }
            if (!IrFieldSites.IsFieldRead(_factory, original))
            { return null; }
            var field = (IrOpaqueTerm)original;
            var receiver = rewritten(field.Receiver!);
            Spend(storeCount);
            // A read through an Old snapshot sees the objects as the callable
            // entered, including direct owned body reads.
            var key = field.Arguments.IsEmpty ? null : rewritten(field.Arguments[0]);
            var entry = key == null ? _factory.PureOpaque(field.Member, receiver) : _factory.PureOpaque(field.Member, receiver, key);
            // Entry heap values predate every allocation, including when the
            // body first reads them after allocating. Apply this to the entry
            // seed; ordered stores still allow a field to hold the new object.
            // Only queried keyed entry cells have replay reconstruction. Do not
            // require extra cells solely to justify freshness; retain
            // an overapproximation until an ordered store supplies their value.
            if (key == null && _factory.GetTypeInfo(entry.Type).Kind is IrTypeKind.Reference or IrTypeKind.Sequence)
            {
                foreach (var fresh in _freshReferences)
                {
                    Spend();
                    Fact(Guard(And(fresh.Reach, EntryOwnerExists(entry)), Not(Equal(_factory.Cast(_factory.ObjectType, fresh.Value),
                        _factory.Cast(_factory.ObjectType, entry)))), fresh.Site, "allocation-entry-field-fresh");
                }
            }
            var snapshot = Snapshot(field.Receiver!, rewritten);
            if (snapshot is IrBooleanTerm { Value: true })
            { return entry; }
            IrTerm read = entry;
            for (var storeIndex = 0; storeIndex < storeCount; storeIndex++)
            {
                var store = _heapStores[storeIndex];
                if ((_blockAncestors[readAncestorsOffset + (store.BlockIndex >> 6)] & (1UL << (store.BlockIndex & 63))) == 0)
                { continue; }
                if (store.Target == null)
                {
                    if (!store.ElementsOnly)
                    { read = _factory.Conditional(store.Reach, Fresh(original.Type), read); }
                    continue;
                }
                if (store.Field != field.Member && store.Value != null)
                {
                    if (store.Field is { } other && MayShareStorage(other, field.Member))
                    {
                        // Receivers of different types cannot be compared, so the model is incomplete.
                        var comparable = store.Target.Type == receiver.Type;
                        consistent &= comparable;
                        read = comparable ? _factory.Conditional(And(store.Reach, Equal(receiver, store.Target)), Fresh(original.Type), read) : read;
                    }
                    continue;
                }
                var stored = store.Value;
                if (stored == null)
                {
                    var info = _factory.GetTypeInfo(original.Type);
                    stored = info.Kind == IrTypeKind.Boolean ? _factory.Boolean(false)
                        : info.Kind == IrTypeKind.Integer ? _factory.Integer(original.Type, 0L) : null;
                    if (stored == null)
                    { continue; }
                }
                if (store.Target.Type != receiver.Type || stored.Type != original.Type)
                { consistent = false; continue; }
                var matches = Equal(receiver, store.Target);
                if (store.Field != null && (key == null) != (store.Index == null))
                { continue; }
                if (store.Index is { } storedKey)
                {
                    // Both reads and stores validate the same member signature.
                    // The keyed/unkeyed mismatch was rejected above.
                    matches = And(matches, Equal(key!, storedKey));
                }
                read = _factory.Conditional(And(store.Reach, matches), stored, read);
            }
            return snapshot is IrBooleanTerm { Value: false } ? read : _factory.Conditional(snapshot, entry, read);
        }
        IrTerm ElementRead(IrSequenceAccessTerm original, IrTerm sequence, IrTerm index, IrTerm snapshot)
        {
            Spend(storeCount);
            // An old value reads the arrays as the callable entered.
            if (snapshot is IrBooleanTerm { Value: true })
            { return _factory.SequenceAccess(sequence, index); }
            IrTerm read = _factory.SequenceAccess(sequence, index);
            for (var storeIndex = 0; storeIndex < storeCount; storeIndex++)
            {
                var store = _heapStores[storeIndex];
                if ((_blockAncestors[readAncestorsOffset + (store.BlockIndex >> 6)] & (1UL << (store.BlockIndex & 63))) == 0)
                { continue; }
                if (store.Target == null)
                {
                    read = _factory.Conditional(store.Reach, Fresh(original.Type), read);
                    continue;
                }
                if (store.Value == null || store.Field != null)
                { continue; }
                var storedValue = store.Value;
                var crossView = store.Target.Type != sequence.Type;
                if (crossView)
                {
                    if (!IrArrayStorage.CompatibleIntegerViews(_factory, store.Target.Type, sequence.Type))
                    { continue; }
                    storedValue = _factory.Cast(original.Type, storedValue);
                }
                var matches = crossView
                    ? Equal(_factory.Cast(_factory.ObjectType, sequence), _factory.Cast(_factory.ObjectType, store.Target))
                    : Equal(sequence, store.Target);
                if (store.Index is { } storeIndexTerm)
                {
                    if (Position(storeIndexTerm) is not { } stored || Position(index) is not { } position)
                    { consistent = false; continue; }
                    matches = And(matches, store.Length is { } length
                        ? And(_factory.Binary(IrBinaryOperator.GreaterThanOrEqual, position, stored),
                            _factory.Binary(IrBinaryOperator.LessThan, position, _factory.Binary(IrBinaryOperator.Add, stored, length)))
                        : Equal(position, stored));
                }
                read = _factory.Conditional(And(store.Reach, matches), storedValue, read);
            }
            return snapshot is IrBooleanTerm { Value: false } ? read
                : _factory.Conditional(snapshot, _factory.SequenceAccess(sequence, index), read);
        }
        // Indexes of every modeled width compare as Int32.
        IrTerm? Position(IrTerm index)
        {
            return index.Type == _factory.IntegerType ? index
                : _factory.GetTypeInfo(index.Type) is { Kind: IrTypeKind.Integer, Width: > 0 and < 32 } ? _factory.Cast(_factory.IntegerType, index)
                : null;
        }
        value = IrSubstitution.SubstituteWithReads(_factory, root, substitutions, Read);
        return consistent;
    }

    private bool Term(IrTerm root, bool entryFields = false)
    {
        return !IrTraversal.Any(root, term =>
        {
            System.ArgumentNullException.ThrowIfNull(term);
            Spend();
            // Only unkeyed entry fields have complete replay state evidence.
            if (entryFields && IrFieldSites.IsFieldRead(_factory, term) && term is IrOpaqueTerm { Arguments.IsEmpty: true } &&
                _factory.GetTypeInfo(term.Type).Kind is IrTypeKind.Reference or IrTypeKind.Sequence)
            {
                if (!_entryFieldReferences.ContainsKey(term.Id))
                { _entryFieldReferenceOrder.Add(term.Id); }
                _entryFieldReferences[term.Id] = term;
            }
            return !Scalar(term.Type) || term is not (IrBooleanTerm or IrIntegerTerm or IrStringTerm or IrVariableTerm or IrNullTerm or IrEmptyArrayTerm or IrLengthTerm or IrSequenceAccessTerm or IrUnaryTerm or IrBinaryTerm or IrConditionalTerm or IrCastTerm or IrOpaqueTerm or IrTypeTestTerm) ||
                term is IrOpaqueTerm opaque && !IrFieldSites.IsFieldRead(_factory, term) && !IrInvariantRelations.IsRelation(_factory, term) &&
                    IrOpaqueCallSite.DefaultComparerValueKind(_factory, opaque) == null ||
                term is IrSequenceAccessTerm && _factory.GetTypeInfo(term.Type).Kind is not (IrTypeKind.Boolean or IrTypeKind.Integer) ||
                term is IrCastTerm cast && _factory.GetTypeInfo(cast.Operand.Type).Kind != IrTypeKind.Integer &&
                    !(cast.Type == _factory.ObjectType && _factory.GetTypeInfo(cast.Operand.Type).Kind is IrTypeKind.Reference or IrTypeKind.String or IrTypeKind.Sequence ||
                        _factory.GetTypeInfo(cast.Operand.Type).Kind == IrTypeKind.Reference && _factory.GetTypeInfo(cast.Type).Kind is IrTypeKind.Reference or IrTypeKind.String) ||
                term is IrBinaryTerm binary && _factory.GetTypeInfo(binary.Left.Type).Kind == IrTypeKind.String &&
                    (binary.Operator is not (IrBinaryOperator.Equal or IrBinaryOperator.NotEqual or IrBinaryOperator.StringConcat or
                        IrBinaryOperator.StringEquals) ||
                        _hasStringConcat && binary.Operator is IrBinaryOperator.Equal or IrBinaryOperator.NotEqual &&
                            binary.Left is not IrNullTerm && binary.Right is not IrNullTerm);
        });
    }
    // String observations are timeless in the current encoding. A callback
    // can mutate an aliased string, including one it receives indirectly.
    // Retain pre-write observations, but decline proofs that observe string
    // contents after a possible write until those observations carry heap state.
    private bool HasStringObservationAfterWrite(IrProgram program, ImmutableArray<IrBlockId> order)
    {
        var written = new HashSet<IrBlockId>();
        var anyWrite = false;
        foreach (var blockId in order)
        {
            Spend();
            var dirty = written.Contains(blockId);
            var block = program.GetBlock(blockId);
            foreach (var instruction in block.Instructions)
            {
                Spend();
                if (dirty && IrInstructionFacts.ReadTerms(instruction).Any(HasStringObservation))
                { return true; }
                var mayWrite = instruction is IrWriteInstruction { Region: not IrWriteRegion.Local } write &&
                    !IsFieldStoreOnKnownClass(write) ||
                    instruction is IrCallInstruction call &&
                    (IrOpaqueCallSite.Effects(_factory, call.Operation) & IrOpaqueCallEffects.Writes) != 0 ||
                    instruction is IrHavocInstruction { Origin: IrHavocOrigin.Approximation, HavocKind: IrHavocKind.Memory or IrHavocKind.VariablesAndMemory } ||
                    instruction is IrHavocInstruction effect &&
                    IrOpaqueCallSite.IsOpaqueCall(_factory, effect.Operation) &&
                    (IrOpaqueCallSite.Effects(_factory, effect.Operation) & IrOpaqueCallEffects.Writes) != 0;
                if (mayWrite)
                { dirty = true; anyWrite = true; }
            }
            if (dirty)
            {
                var successors = IrInstructionFacts.TryGetSuccessors(block.Terminator).GetValueOrDefault();
                if (successors.First is { } first)
                { written.Add(first); }
                if (successors.Second is { } second)
                { written.Add(second); }
            }
        }
        return anyWrite && _candidate.Ensures.Any(clause => HasStringObservation(clause.Value) || HasStringObservation(clause.Safe));
    }

    // A certified nominal class other than object cannot be System.String.
    // Only an explicit field store has a single known target; unknown writes
    // and stores through an erased receiver remain potentially mutating.
    private bool IsFieldStoreOnKnownClass(IrWriteInstruction write)
    {
        return write.IsFieldStore && write.Target is IrCastTerm cast &&
            _factory.TryGetClosedClassReferenceBase(cast.Operand.Type, out _);
    }
    private bool HasStringObservation(IrTerm root)
    {
        return IrTraversal.Any(root, child =>
        {
            Spend();
            return child switch
            {
                IrBinaryTerm { Operator: IrBinaryOperator.StringEquals or IrBinaryOperator.StringConcat } => true,
                IrLengthTerm length => length.Value.Type == _factory.StringType,
                IrSequenceAccessTerm access => access.Sequence.Type == _factory.StringType,
                _ => false
            };
        });
    }
    private bool HasStringConcat(IrTerm? root)
    {
        Spend();
        return root != null && IrTraversal.Any(root, term =>
        {
            System.ArgumentNullException.ThrowIfNull(term);
            Spend();
            return term is IrBinaryTerm { Operator: IrBinaryOperator.StringConcat };
        });
    }

    private bool UsesStringAsObject(IrTerm root)
    {
        return IrTraversal.Any(root, term =>
        {
            Spend();
            return term is IrCastTerm cast && cast.Operand.Type == _factory.StringType && cast.Type != _factory.StringType;
        });
    }

    // Terms are shared by structure, so two evaluations of `a + b` would be one
    // term and one object. Each executed concatenation gets its own term, which
    // copies of the value carry with them.
    private IrTerm Evaluated(IrTerm term)
    {
        Spend();
        return term is IrBinaryTerm { Operator: IrBinaryOperator.StringConcat } concat
            ? _factory.StringConcatEvaluation(Evaluated(concat.Left), Evaluated(concat.Right))
            : term;
    }

    private void Spend(int amount = 1)
    {
        _cancellationToken.ThrowIfCancellationRequested();
        if (_remainingWork < amount)
        { throw new ConstructionLimitException(); }
        _remainingWork -= amount;
    }

    // Collection contents have one member per element type, but List<T> and
    // List<int> can be one object. Two closed instantiations cannot.
    private bool MayShareStorage(IrMemberId first, IrMemberId second)
    {
        RepositoryParameterGuard.ThrowIfInvalid(first.IsDefault, nameof(first));
        RepositoryParameterGuard.ThrowIfInvalid(second.IsDefault, nameof(second));
        var left = _factory.GetMemberInfo(first);
        var right = _factory.GetMemberInfo(second);
        // A generic declaration can have distinct IR value types that
        // coincide at run time. Forget the value on the aliasing path.
        return (left.Identity == right.Identity || left.Name == right.Name && IrFieldSites.IsCollectionStorage(_factory, first)) &&
            left.ParameterTypes.Length == right.ParameterTypes.Length && MayUnify(left.ReturnType, right.ReturnType) &&
            left.ParameterTypes.Zip(right.ParameterTypes).All(pair => MayUnify(pair.First, pair.Second));
    }

    private bool MayUnify(IrTypeId first, IrTypeId second)
    {
        RepositoryParameterGuard.ThrowIfInvalid(first.IsDefault, nameof(first));
        RepositoryParameterGuard.ThrowIfInvalid(second.IsDefault, nameof(second));
        return first == second || !IsClosedElement(first) || !IsClosedElement(second);
    }

    // A type parameter maps to a reference type with no closed class facts, and
    // a reference-constrained one can map to object.
    private bool IsClosedElement(IrTypeId type)
    {
        RepositoryParameterGuard.ThrowIfInvalid(type.IsDefault, nameof(type));
        var info = _factory.GetTypeInfo(type);
        return info.Kind is IrTypeKind.Boolean or IrTypeKind.Integer or IrTypeKind.String ||
            (info.Kind == IrTypeKind.Sequence
                ? info.ElementType is { } element && IsClosedElement(element)
                : type != _factory.ObjectType && (_factory.IsClosedSealedReferenceType(type) ||
                    _factory.TryGetClosedClassReferenceBase(type, out _)));
    }

    private bool Scalar(IrTypeId type, int arrayDepth = 2)
    {
        RepositoryParameterGuard.ThrowIfInvalid(type.IsDefault, nameof(type));
        var info = _factory.GetTypeInfo(type);
        return type == _factory.BooleanType || info is { Kind: IrTypeKind.Integer, Width: 8 or 16 or 32 or 64 } ||
            info.Kind == IrTypeKind.Reference || type == _factory.StringType || info.Kind == IrTypeKind.Sequence &&
                arrayDepth > 0 && info.ElementType is { } element && Scalar(element, arrayDepth - 1);
    }
    private IrTerm Equal(IrTerm left, IrTerm right)
    { return _factory.Binary(IrBinaryOperator.Equal, left, right); }
    private IrTerm And(IrTerm left, IrTerm right)
    { return _factory.Binary(IrBinaryOperator.AndAlso, left, right); }
    private IrTerm Or(IrTerm left, IrTerm right)
    { return _factory.Binary(IrBinaryOperator.OrElse, left, right); }
    private IrTerm Not(IrTerm value)
    { return _factory.Unary(IrUnaryOperator.Not, value); }
    private IrTerm Guard(IrTerm reach, IrTerm predicate)
    { return Or(Not(reach), predicate); }

    // An integer conversion of a frozen value, or of a frozen value plus or
    // minus a constant, has no effect and no fault. The SMT encoding keeps
    // such a widened sum linear in the widened value.
    private bool IsIntegerCastOfAtom(IrTerm value)
    {
        value = RepositoryParameterGuard.NotNull(value, nameof(value));
        return value is IrCastTerm cast && (cast.Operand is IrVariableTerm or IrIntegerTerm || IsConstantSumOfAtom(cast.Operand)) &&
            _factory.GetTypeInfo(cast.Type).Kind == IrTypeKind.Integer &&
            _factory.GetTypeInfo(cast.Operand.Type).Kind == IrTypeKind.Integer;
    }

    // A frozen integer plus or minus a constant. A later widening of it then
    // sees the sum, which the SMT encoding keeps linear in the operand.
    private bool IsConstantSumOfAtom(IrTerm value)
    {
        value = RepositoryParameterGuard.NotNull(value, nameof(value));
        return value is IrBinaryTerm
        {
            Operator: IrBinaryOperator.Add or IrBinaryOperator.Subtract, Left: IrVariableTerm, Right: IrIntegerTerm
        } or IrBinaryTerm { Operator: IrBinaryOperator.Add, Left: IrIntegerTerm, Right: IrVariableTerm } &&
            _factory.GetTypeInfo(value.Type).Kind == IrTypeKind.Integer;
    }

    private bool IsArithmeticOperand(IrTerm operand)
    {
        operand = RepositoryParameterGuard.NotNull(operand, nameof(operand));
        return operand is IrVariableTerm or IrIntegerTerm or IrSequenceAccessTerm || IsIntegerCastOfAtom(operand);
    }

    // A field of an entry object names an existing object only when that
    // owner exists. A null owner has no field: a body never reads one without
    // a guard or a fault, so freshness is stated only for a non-null owner.
    private IrTerm EntryOwnerExists(IrTerm value)
    {
        value = RepositoryParameterGuard.NotNull(value, nameof(value));
        return value is IrOpaqueTerm { Receiver: { } owner } && IrFieldSites.IsFieldRead(_factory, value)
            ? Not(Equal(owner, _factory.Null(owner.Type)))
            : _factory.Boolean(true);
    }
    private IrTerm DisjoinEdges(List<Edge> edges)
    {
        IrTerm result = _factory.Boolean(false);
        for (var index = 0; index < edges.Count; index++)
        { result = Or(result, edges[index].Reach); }
        return result;
    }
}
