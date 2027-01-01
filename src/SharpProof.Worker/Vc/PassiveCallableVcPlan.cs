using System.Numerics;

namespace SharpProof.Worker;

internal sealed class PassiveCallableVcPlan
{
    private readonly PassiveCallableCandidate _candidate;
    private readonly ImmutableArray<Assumption> _entry;
    private readonly ImmutableArray<Assumption> _body;
    private readonly ImmutableArray<IrTerm> _goals;
    private readonly IrTerm _normalCompletion;
    private readonly ImmutableArray<(IrTerm Reach, IrTerm Kind)> _exceptions;
    private readonly ImmutableArray<OperationId> _explicitSites;
    private readonly ImmutableArray<(IrTerm Reach, OperationId Site)> _allocations;
    private readonly ImmutableArray<(IrTerm Reach, OperationId Site, IrWriteRegion Region, bool Receiver, int FactCount)> _writes;
    private readonly ImmutableArray<(IrTerm Reach, OperationId Site)> _locks;
    private readonly ImmutableArray<(int Ordinal, IrTerm Reach, IrTerm Predicate, ImmutableArray<Assumption> Facts)> _callPreconditions;
    private readonly ImmutableArray<(int Ordinal, IrTerm Reach, IrTerm Predicate, ImmutableArray<Assumption> Facts)> _checkpoints;
    private readonly ImmutableArray<IrTerm> _potentialExceptionAllocations;
    private readonly ImmutableArray<(IrTerm Reach, IrOpaqueCallEffects Effects)> _opaqueCalls;
    private readonly ImmutableHashSet<int> _inductiveRootCalls;
    private readonly ImmutableArray<IrTerm> _reads;
    private readonly ImmutableArray<IrTerm> _ambientReads;
    private readonly ImmutableArray<IrVarId> _model;
    private readonly ImmutableArray<IrVarId> _entryParameters;
    private readonly ImmutableArray<(IrTerm Reach, IrVarId Variable, IrVarId Choice)> _havocChoices;
    private readonly ImmutableDictionary<ProofJustification, string> _labels;
    private readonly ImmutableDictionary<ProofJustification, OperationId> _assumes;

    internal PassiveCallableVcPlan(PassiveCallableVcBuilder builder,
        ImmutableArray<Assumption> entryAssumptions, ImmutableArray<IrTerm> goals,
        IrTerm normalCompletion, PassiveCallableVcPlan? loopSearch = null, bool boundedSearch = false)
    {
        ArgumentNullGuard.NotNull(builder, nameof(builder));
        RepositoryParameterGuard.RequireInitialized(entryAssumptions.IsDefault, nameof(entryAssumptions), "Array must be initialized.");
        RepositoryParameterGuard.RequireInitialized(goals.IsDefault, nameof(goals), "Array must be initialized.");
        _candidate = builder.Candidate;
        _entry = entryAssumptions;
        _body = builder.Facts;
        _goals = goals;
        _normalCompletion = ArgumentNullGuard.NotNull(normalCompletion, nameof(normalCompletion));
        _exceptions = builder.Exceptions;
        _explicitSites = builder.ExplicitSites;
        _allocations = builder.Allocations;
        _writes = builder.Writes;
        _locks = builder.Locks;
        _callPreconditions = builder.CallPreconditions;
        _checkpoints = builder.Checkpoints;
        _potentialExceptionAllocations = builder.PotentialExceptionAllocations;
        _opaqueCalls = builder.OpaqueCalls;
        _inductiveRootCalls = builder.InductiveRootCalls;
        _reads = builder.Reads;
        _ambientReads = builder.AmbientReads;
        HasUnmodeledAllocations = builder.HasUnmodeledAllocations;
        _model = builder.Model;
        _entryParameters = [.. _candidate.Parameters.Select(static parameter => parameter.Entry)];
        _havocChoices = builder.HavocChoices;
        _labels = builder.Labels;
        _assumes = builder.Assumes;
        LoopSearch = loopSearch;
        IsBoundedSearch = boundedSearch;
    }

    internal IrFactory Factory => _candidate.Factory;
    internal PassiveCallableCandidate Candidate => _candidate;
    internal int EnsuresCount => _goals.Length;
    internal int CallPreconditionCount => _candidate.CallPreconditions.Length;
    internal string CallableId => _candidate.CallableId;
    internal PassiveCallableVcPlan? LoopSearch { get; }
    internal bool IsBoundedSearch { get; }
    internal bool HasBodyAbstraction => _candidate.IsBodyAbstraction;
    internal bool HasUnmodeledAllocations { get; }

    internal VerificationQuery EntryQuery()
    {
        return new(Factory, _entry, Goal.CreateInternalConsistency(Factory), _entryParameters);
    }

    internal VerificationQuery EnsuresQuery(int ordinal, bool proofOnly = false)
    {
        RequireOrdinal(ordinal);
        return new(Factory, _entry.AddRange(_body), new Goal(Factory, BeforeSynchronization(_goals[ordinal]),
            ProofDiagnosticKind.Postcondition, new SourceLocationId(ordinal)), _model)
        { RequireModel = !proofOnly };
    }

    internal ImmutableArray<(int Invariant, VerificationQuery Query)> InvariantQueries(bool proofOnly = false)
    {
        return [.. _checkpoints.Select(checkpoint => (checkpoint.Ordinal, new VerificationQuery(Factory, _entry.AddRange(checkpoint.Facts),
            new Goal(Factory, Factory.Binary(IrBinaryOperator.OrElse, Factory.Unary(IrUnaryOperator.Not, checkpoint.Reach), checkpoint.Predicate),
                ProofDiagnosticKind.Postcondition, new SourceLocationId(checkpoint.Ordinal)), proofOnly ? _entryParameters : _model)
        { RequireModel = !proofOnly }))];
    }

    internal VerificationQuery AllInvariantsQuery()
    {
        IrTerm goal = Factory.Boolean(true);
        foreach (var checkpoint in _checkpoints)
        {
            goal = Factory.Binary(IrBinaryOperator.AndAlso, goal,
                Factory.Binary(IrBinaryOperator.OrElse, Factory.Unary(IrUnaryOperator.Not, checkpoint.Reach), checkpoint.Predicate));
        }
        return new(Factory, _entry.AddRange(_checkpoints.SelectMany(checkpoint => checkpoint.Facts).Distinct()),
            new Goal(Factory, goal, ProofDiagnosticKind.Postcondition, new SourceLocationId(0)), _entryParameters)
        { RequireModel = false };
    }

    internal ImmutableArray<VerificationQuery> CallPreconditionQueries(int ordinal)
    {
        if (!IsValidCallPreconditionOrdinal(ordinal))
        { throw new ArgumentOutOfRangeException(nameof(ordinal)); }
        var occurrences = _callPreconditions.Where(clause => clause.Ordinal == ordinal).ToImmutableArray();
        if (occurrences.Length == 0)
        {
            return [new(Factory, _entry, new Goal(Factory, Factory.Boolean(true),
                ProofDiagnosticKind.Precondition, new SourceLocationId(ordinal)), _entryParameters)];
        }
        return [.. occurrences.Select(clause => new VerificationQuery(Factory, _entry.AddRange(clause.Facts),
            new Goal(Factory, Factory.Binary(IrBinaryOperator.OrElse, Factory.Unary(IrUnaryOperator.Not, clause.Reach), clause.Predicate),
                ProofDiagnosticKind.Precondition, new SourceLocationId(ordinal)), _entryParameters))];
    }

    internal VerificationQuery CallPreconditionQuery(int ordinal, int occurrence, int occurrences)
    {
#if NET8_0_OR_GREATER
        ArgumentOutOfRangeException.ThrowIfNegative(occurrence);
#else
        if (occurrence < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(occurrence));
        }
#endif
        var queries = CallPreconditionQueries(ordinal);
        return queries.Length == occurrences ? queries[occurrence]
            : new(Factory, _entry, new Goal(Factory, Factory.Boolean(false), ProofDiagnosticKind.Precondition, new SourceLocationId(ordinal)), _entryParameters);
    }

    internal OperationId? ReplayCallPrecondition(int ordinal, ImmutableDictionary<IrVarId, IrValue> inputs, CancellationToken cancellationToken)
    {
        if (!IsValidCallPreconditionOrdinal(ordinal))
        { throw new ArgumentOutOfRangeException(nameof(ordinal)); }
        if (!CallableReplayValidator.EntryConstraintsHold(Factory, _candidate.EntryConstraints, inputs, cancellationToken))
        { return null; }
        var marker = _candidate.CallPreconditions[ordinal].Marker;
        OperationId? witness = null;
        var initialBuffer = ImmutableDictionary.CreateBuilder<IrVarId, IrValue>();
        foreach (var parameter in _candidate.Parameters)
        {
            initialBuffer[parameter.Entry] = inputs[parameter.Entry];
            initialBuffer[parameter.Current] = inputs[parameter.Entry];
        }
        var initial = initialBuffer.ToImmutable();
        var options = ReplayOptions(initial: initial, assignmentObserver: (assignment, value, approximation) =>
        {
            System.ArgumentNullException.ThrowIfNull(assignment);
            System.ArgumentNullException.ThrowIfNull(value);
            if (assignment.Id == marker && !value.Boolean && !approximation)
            { witness ??= assignment.Operation; }
        });
        new IrProgramInterpreter(Factory).Execute(_candidate.Program, initial,
            PassiveCallableVcBuilder.MaximumSteps, options, cancellationToken);
        return witness;
    }

    internal CallableReplayContext Replay(int ordinal)
    {
        RequireOrdinal(ordinal);
        var clause = _candidate.Ensures[ordinal];
        return CreateReplay(clause.Value, clause.Safe);
    }

    internal VerificationQuery NormalCompletionQuery()
    {
        return new(Factory, _entry.AddRange(_body), new Goal(Factory,
            BeforeSynchronization(Factory.Unary(IrUnaryOperator.Not, _normalCompletion)), ProofDiagnosticKind.InternalConsistency, new SourceLocationId(0)), _model);
    }

    internal CallableReplayContext NormalCompletionReplay()
    {
        return CreateReplay(Factory.Boolean(false), Factory.Boolean(true));
    }

    internal VerificationQuery ExceptionQuery(ImmutableHashSet<IrExceptionKind> allowed, Func<OperationId, bool>? allowedSite = null, bool proofOnly = false)
    {
        ArgumentNullGuard.NotNull(allowed, nameof(allowed));
        if (allowed.Any(kind => !Enum.IsDefined(kind)))
        { throw new ArgumentException("An allowed exception kind is undefined.", nameof(allowed)); }
        IrTerm goal = Factory.Boolean(true);
        foreach (var exit in _exceptions)
        {
            IrTerm admitted = Factory.Boolean(false);
            foreach (var kind in allowed.OrderBy(kind => kind))
            { admitted = Factory.Binary(IrBinaryOperator.OrElse, admitted, Factory.Binary(IrBinaryOperator.Equal, exit.Kind, Factory.Integer((int)kind))); }
            for (var ordinal = 0; ordinal < _explicitSites.Length; ordinal++)
            {
                if (allowed.Contains(IrExceptionKind.Explicit) || allowedSite?.Invoke(_explicitSites[ordinal]) == true)
                {
                    admitted = Factory.Binary(IrBinaryOperator.OrElse, admitted, Factory.Binary(IrBinaryOperator.Equal, exit.Kind,
                        Factory.Integer(PassiveCallableVcBuilder.ExplicitSiteCode + ordinal)));
                }
            }
            goal = Factory.Binary(IrBinaryOperator.AndAlso, goal,
                Factory.Binary(IrBinaryOperator.OrElse, Factory.Unary(IrUnaryOperator.Not, exit.Reach), admitted));
        }
        return new(Factory, _entry.AddRange(_body), new Goal(Factory, BeforeSynchronization(goal),
            ProofDiagnosticKind.EffectContract, new SourceLocationId(0)), _model)
        { RequireModel = !proofOnly };
    }

    internal VerificationQuery CapabilityQuery(bool synchronizationAllowed, Func<IrOpaqueCallEffects, bool> callViolates, bool proofOnly = false)
    {
        ArgumentNullGuard.NotNull(callViolates, nameof(callViolates));
        return new(Factory, _entry.AddRange(_body), new Goal(Factory,
            EffectGoalBuilder.NoReachableSites(Factory, (synchronizationAllowed ? [] : _locks.Select(site => site.Reach))
                .Concat(OpaqueCalls(callViolates))),
            ProofDiagnosticKind.EffectContract, new SourceLocationId(0)), _model)
        { RequireModel = !proofOnly };
    }

    internal VerificationQuery EffectSiteQuery(Func<IrWriteRegion, bool, bool> writeViolates, bool readsViolate, bool locksViolate,
        Func<IrOpaqueCallEffects, bool> callViolates, bool proofOnly = false)
    {
        ArgumentNullGuard.NotNull(writeViolates, nameof(writeViolates));
        ArgumentNullGuard.NotNull(callViolates, nameof(callViolates));
        return new(Factory, _entry.AddRange(_body), new Goal(Factory,
            EffectGoalBuilder.NoReachableSites(Factory, _writes.Where(write => writeViolates(write.Region, write.Receiver)).Select(write => write.Reach)
                .Concat(readsViolate ? _reads : [])
                .Concat(locksViolate ? _locks.Select(site => site.Reach) : [])
                .Concat(OpaqueCalls(callViolates))),
            ProofDiagnosticKind.EffectContract, new SourceLocationId(0)), _model)
        { RequireModel = !proofOnly };
    }

    private IEnumerable<IrTerm> OpaqueCalls(Func<IrOpaqueCallEffects, bool> selected)
    { return _opaqueCalls.Where(call => selected(call.Effects)).Select(call => call.Reach); }

    internal VerificationQuery AllocationQuery(bool proofOnly = false, bool smallInputs = false)
    {
        var goal = EffectGoalBuilder.NoReachableSites(Factory, _allocations.Select(allocation => allocation.Reach)
            .Concat(_potentialExceptionAllocations).Concat(_locks.Select(synchronization => synchronization.Reach))
            .Concat(OpaqueCalls(effects => (effects & IrOpaqueCallEffects.Allocates) != 0)));
        if (smallInputs)
        {
            // A counterexample must then violate the goal with every Int32 input between -64 and 64.
            foreach (var input in _entryParameters.Where(input => Factory.GetVariableInfo(input).Type == Factory.IntegerType))
            {
                var value = Factory.Variable(input);
                goal = Factory.Binary(IrBinaryOperator.OrElse, goal, Factory.Binary(IrBinaryOperator.OrElse,
                    Factory.Binary(IrBinaryOperator.LessThan, value, Factory.Integer(-64)),
                    Factory.Binary(IrBinaryOperator.LessThan, Factory.Integer(64), value)));
            }
        }
        return new(Factory, _entry.AddRange(_body), new Goal(Factory, goal,
            ProofDiagnosticKind.EffectContract, new SourceLocationId(0)), _model)
        { RequireModel = !proofOnly };
    }

    internal VerificationQuery? FirstPurityPrefixQuery()
    {
        foreach (var write in _writes)
        {
            if (write.Region != IrWriteRegion.Local)
            {
                return new(Factory, _entry.AddRange(_body.Take(write.FactCount)), new Goal(Factory,
                    Factory.Unary(IrUnaryOperator.Not, write.Reach), ProofDiagnosticKind.EffectContract, new SourceLocationId(0)), _entryParameters);
            }
        }
        return null;
    }
    internal VerificationQuery PurityQuery(bool proofOnly = false)
    {
        return new(Factory, _entry.AddRange(_body), new Goal(Factory,
            EffectGoalBuilder.NoReachableSites(Factory, _writes.Where(write => write.Region != IrWriteRegion.Local).Select(write => write.Reach)
                .Concat(_locks.Select(synchronization => synchronization.Reach)).Concat(_ambientReads)
                .Concat(_opaqueCalls.Where((call, index) => !_inductiveRootCalls.Contains(index) &&
                    IrOpaqueCallSite.IsObservablyImpure(call.Effects)).Select(call => call.Reach))),
            ProofDiagnosticKind.EffectContract, new SourceLocationId(0)), _model)
        { RequireModel = !proofOnly };
    }

    internal IrProgramExecutionResult ReplayException(ImmutableDictionary<IrVarId, IrValue> inputs, CancellationToken cancellationToken)
    { System.ArgumentNullException.ThrowIfNull(inputs, nameof(inputs)); return ReplayEffects(inputs, cancellationToken); }

    internal IrProgramExecutionResult ReplayEffects(ImmutableDictionary<IrVarId, IrValue> inputs, CancellationToken cancellationToken,
        Action<IrAllocationInstruction>? allocationObserver = null, Action<IrWriteInstruction>? writeObserver = null,
        Action<IrLockInstruction>? lockObserver = null,
        Action<IrAllocationInstruction, bool>? allocationPrefixObserver = null,
        Action<IrWriteInstruction, bool>? writePrefixObserver = null,
        Action<IrLockInstruction, bool>? lockPrefixObserver = null,
        Action<IrAssignInstruction, IrValue, bool>? assignmentObserver = null)
    {
        System.ArgumentNullException.ThrowIfNull(inputs);
        return ReplayWithOptions(inputs, initial => ReplayOptions(
            allocationObserver, writeObserver, lockObserver, initial,
            allocationPrefixObserver, writePrefixObserver, lockPrefixObserver, assignmentObserver), cancellationToken);
    }

    internal IrProgramExecutionResult ReplayResources(ImmutableDictionary<IrVarId, IrValue> inputs,
        Action<IrAllocationInstruction, int, bool> observer, Action<IrAllocationInstruction, int, bool> stringObserver, Action<IrAllocationInstruction, bool> managedObserver, Action<IrBranchInstruction, bool> loopObserver, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(inputs);
        ArgumentNullException.ThrowIfNull(observer);
        ArgumentNullException.ThrowIfNull(loopObserver);
        ArgumentNullException.ThrowIfNull(managedObserver);
        ArgumentNullException.ThrowIfNull(stringObserver);
        return ReplayWithOptions(inputs, initial =>
        {
            ArgumentNullException.ThrowIfNull(initial);
            return ReplayOptions(initial: initial, arrayAllocationPrefixObserver: observer,
                stringAllocationPrefixObserver: stringObserver, allocationPrefixObserver: managedObserver,
                sourceLoopEntryObserver: loopObserver);
        }, cancellationToken);
    }

    internal IrProgramExecutionResult ReplayMemory(ImmutableDictionary<IrVarId, IrValue> inputs,
        Action<IrInstruction, IrValue?, bool> observer, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(inputs);
        ArgumentNullException.ThrowIfNull(observer);
        return ReplayWithOptions(inputs, initial =>
        {
            ArgumentNullException.ThrowIfNull(initial);
            return ReplayOptions(initial: initial, completedInstructionObserver: observer);
        }, cancellationToken);
    }

    internal IrProgramExecutionResult ReplayPurityEffects(ImmutableDictionary<IrVarId, IrValue> inputs,
        Action<IrWriteInstruction, bool> writeObserver, Action<IrLockInstruction, bool> lockObserver,
        Action<IrAssignInstruction, IrValue, bool> assignmentObserver, CancellationToken cancellationToken)
    {
        System.ArgumentNullException.ThrowIfNull(inputs);
        ArgumentNullGuard.NotNull(writeObserver, nameof(writeObserver));
        ArgumentNullGuard.NotNull(lockObserver, nameof(lockObserver));
        ArgumentNullGuard.NotNull(assignmentObserver, nameof(assignmentObserver));
        return ReplayWithOptions(inputs, initial =>
        {
            System.ArgumentNullException.ThrowIfNull(initial);
            return ReplayOptions(initial: initial, lockPrefixObserver: lockObserver,
                nonFreshWritePrefixObserver: writeObserver, assignmentObserver: assignmentObserver);
        }, cancellationToken);
    }

    private IrProgramExecutionResult ReplayWithOptions(ImmutableDictionary<IrVarId, IrValue> inputs,
        Func<ImmutableDictionary<IrVarId, IrValue>, IrProgramReplayOptions> createOptions, CancellationToken cancellationToken)
    {
        if (!CallableReplayValidator.EntryConstraintsHold(Factory, _candidate.EntryConstraints, inputs, cancellationToken))
        { return new(IrProgramExecutionStatus.Unsupported, null, null, null, null, inputs, 0); }
        var initialBuffer = ImmutableDictionary.CreateBuilder<IrVarId, IrValue>();
        foreach (var parameter in _candidate.Parameters)
        {
            initialBuffer[parameter.Entry] = inputs[parameter.Entry];
            initialBuffer[parameter.Current] = inputs[parameter.Entry];
        }
        var initial = initialBuffer.ToImmutable();
        return new IrProgramInterpreter(Factory).Execute(_candidate.Program, initial,
            PassiveCallableVcBuilder.MaximumSteps, createOptions(initial), cancellationToken);
    }

    private IrProgramReplayOptions ReplayOptions(Action<IrAllocationInstruction>? allocationObserver = null, Action<IrWriteInstruction>? writeObserver = null,
        Action<IrLockInstruction>? lockObserver = null, ImmutableDictionary<IrVarId, IrValue>? initial = null,
        Action<IrAllocationInstruction, bool>? allocationPrefixObserver = null,
        Action<IrWriteInstruction, bool>? writePrefixObserver = null,
        Action<IrLockInstruction, bool>? lockPrefixObserver = null,
        Action<IrAssignInstruction, IrValue, bool>? assignmentObserver = null,
        Action<IrWriteInstruction, bool>? nonFreshWritePrefixObserver = null,
        Action<IrAllocationInstruction, int, bool>? arrayAllocationPrefixObserver = null,
        Action<IrAllocationInstruction, int, bool>? stringAllocationPrefixObserver = null,
        Action<IrBranchInstruction, bool>? sourceLoopEntryObserver = null,
        Action<IrInstruction, IrValue?, bool>? completedInstructionObserver = null)
    {
        return new(request =>
        {
            if (request.Origin == IrHavocOrigin.Input)
            { return initial != null && initial.TryGetValue(request.Variable, out var input) ? input : null; }
            if (request.Origin == IrHavocOrigin.SpecResult)
            { return null; }
            var type = Factory.GetTypeInfo(Factory.GetVariableInfo(request.Variable).Type);
            if (!request.NonNull)
            { return type.CreateDefaultValue(Factory); }
            return type.Kind switch
            {
                IrTypeKind.String => Factory.CreateStringValue(""),
                IrTypeKind.Sequence => Factory.CreateSequenceValue(type.Id, []),
                _ => Factory.CreateReferenceValue(type.Id, new object())
            };
        })
        {
            ConcreteHavocValueProvider = ReplayFrameworkValue,
            ConcreteOpaqueValueProvider = ObserveFrameworkOpaqueValue,
            ConcreteLockCompletionProvider = (instruction, receiver) =>
            {
                ArgumentNullException.ThrowIfNull(instruction);
                ArgumentNullException.ThrowIfNull(receiver);
                return CompleteExceptionResourceLock(Factory, instruction, receiver,
                    static kind => InInvariantCulture(() => ProbeExceptionResourceLock(kind)));
            },
            AllocationObserver = allocationObserver,
            SnapshotVariables = _candidate.Parameters.Select(parameter => parameter.Old).ToImmutableHashSet(),
            WriteObserver = writeObserver,
            LockObserver = lockObserver,
            AllocationPrefixObserver = allocationPrefixObserver,
            WritePrefixObserver = writePrefixObserver,
            LockPrefixObserver = lockPrefixObserver,
            AssignmentObserver = assignmentObserver,
            NonFreshWritePrefixObserver = nonFreshWritePrefixObserver,
            ArrayAllocationPrefixObserver = arrayAllocationPrefixObserver,
            StringAllocationPrefixObserver = stringAllocationPrefixObserver,
            SourceLoopEntryObserver = sourceLoopEntryObserver,
            CompletedInstructionObserver = completedInstructionObserver
        };
    }

    internal IrValue? ObserveFrameworkOpaqueValue(IrOpaqueTerm term)
    {
        ArgumentNullException.ThrowIfNull(term);
        return ObserveDefaultComparerValue(Factory, term, ReadDefaultComparer);
    }

    private IrValue? ReplayFrameworkValue(IrHavocRequest request)
    {
        return ObserveIntegralConvertInitialization(Factory, request, WarmIntegralConvert) ??
            ObserveDictionaryInitialization(Factory, request, WarmDefaultDictionary) ??
            ObserveScalarExceptionInitialization(Factory, request, static kind => InInvariantCulture(() => ProbeScalarExceptionInitialization(kind))) ??
            ObserveExceptionInitialization(Factory, request, static kind => InInvariantCulture(() => WarmExceptionConstructor(kind))) ??
            ObserveExceptionResourceLock(Factory, request, static kind => InInvariantCulture(() => ProbeExceptionResourceLock(kind))) ??
            ObserveFrameworkValue(Factory, request, ReadDefaultComparer);
    }

    // The model assumes the invariant culture, so observe the framework in it whatever language the machine uses.
    // The execution context restores the previous culture without calling its members.
    internal static T InInvariantCulture<T>(Func<T> observe)
    {
        ArgumentNullException.ThrowIfNull(observe);
        if (ExecutionContext.Capture() is not { } context)
        { return observe(); }
        T result = default!;
        ExecutionContext.Run(context, _ =>
        {
            System.Globalization.CultureInfo.CurrentUICulture = System.Globalization.CultureInfo.InvariantCulture;
            System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.InvariantCulture;
            result = observe();
        }, null);
        return result;
    }

    internal sealed record ResourceLockObservation(object? Synchronization);

    internal static IrValue? ObserveScalarExceptionInitialization(IrFactory factory, IrHavocRequest request,
        Func<string, bool> observe)
    {
        ArgumentNullException.ThrowIfNull(factory);
        ArgumentNullException.ThrowIfNull(request);
        if (request.Origin != IrHavocOrigin.Approximation || factory.GetVariableInfo(request.Variable).Type != factory.BooleanType ||
            IrOpaqueCallSite.ScalarExceptionInitializationKind(factory, request.Site) is not { } kind)
        { return null; }
        ArgumentNullException.ThrowIfNull(observe);
        try
        {
            if (!observe(kind))
            { return null; }
        }
        catch (Exception exception) when (IsInitializationFailure(exception, includeMissingManifestResource: true))
        { return null; }
        return factory.CreateBooleanValue(false);
    }

    private static bool HasInvariantCulture()
    {
        var ui = System.Globalization.CultureInfo.CurrentUICulture;
        var culture = System.Globalization.CultureInfo.CurrentCulture;
        return ui.GetType() == typeof(System.Globalization.CultureInfo) && culture.GetType() == typeof(System.Globalization.CultureInfo) &&
            ui.Name.Length == 0 && culture.Name.Length == 0;
    }

    // Runtime source: "MathAbsInt32" is the IR scalar-exception-initialization kind tag
    // produced by IrOpaqueCallSite.ScalarExceptionInitializationKind (SharpProof.Ir).
    internal static bool ProbeScalarExceptionInitialization(string kind)
    {
        ArgumentNullException.ThrowIfNull(kind);
#if NET8_0_OR_GREATER
        ArgumentOutOfRangeException.ThrowIfNotEqual(kind, "MathAbsInt32");
#else
        if (!string.Equals(kind, "MathAbsInt32", StringComparison.Ordinal))
        {
            throw new ArgumentOutOfRangeException(nameof(kind));
        }
#endif
        
        if (!HasInvariantCulture())
        { return false; }
        try
        { return Math.Abs(int.MinValue) == 0; }
        catch (OverflowException exception)
        { return exception.GetType() == typeof(OverflowException); }
    }

    internal static IrValue? ObserveExceptionResourceLock(IrFactory factory, IrHavocRequest request,
        Func<string, ResourceLockObservation?> observe)
    {
        ArgumentNullException.ThrowIfNull(factory);
        ArgumentNullException.ThrowIfNull(request);
        var type = factory.GetVariableInfo(request.Variable).Type;
        if (request.Origin != IrHavocOrigin.Approximation || type != factory.BooleanType && type != factory.ObjectType ||
            IrOpaqueCallSite.ExceptionResourceLockKind(factory, request.Site) is not { } kind)
        { return null; }
        ArgumentNullException.ThrowIfNull(observe);
        ResourceLockObservation? observation;
        try
        { observation = observe(kind); }
        catch (Exception exception) when (IsInitializationFailure(exception, includeMissingManifestResource: true))
        { return null; }
        if (observation == null)
        { return null; }
        if (type == factory.BooleanType)
        { return factory.CreateBooleanValue(observation.Synchronization != null); }
        return observation.Synchronization is { } synchronization ? factory.CreateReferenceValue(type, synchronization) : null;
    }

    internal static bool? CompleteExceptionResourceLock(IrFactory factory, IrLockInstruction instruction, IrValue receiver,
        Func<string, ResourceLockObservation?> observe)
    {
        ArgumentNullException.ThrowIfNull(factory);
        ArgumentNullException.ThrowIfNull(instruction);
        ArgumentNullException.ThrowIfNull(receiver);
        if (IrOpaqueCallSite.ExceptionResourceLockKind(factory, instruction.Operation) is not { } kind)
        { return null; }
        ArgumentNullException.ThrowIfNull(observe);
        if (receiver.Kind != IrValueKind.Reference)
        { return false; }
        try
        { return observe(kind)?.Synchronization is { } synchronization && ReferenceEquals(receiver.Reference, synchronization); }
        catch (Exception exception) when (IsInitializationFailure(exception, includeMissingManifestResource: true))
        { return false; }
    }

    internal static ResourceLockObservation? ProbeExceptionResourceLock(string kind)
    {
        ArgumentNullException.ThrowIfNull(kind);
        if (!WarmExceptionConstructor(kind))
        { return null; }
        return new(ObserveResourceLockModule(typeof(Exception).Assembly.ManifestModule.ModuleVersionId, static () =>
        {
            // Runtime source: System.SR internal fields of System.Private.CoreLib, reached
            // only for the reviewed module versions in ReviewedCoreLibraries below.
            var resources = typeof(Exception).Assembly.GetType("System.SR", throwOnError: true)!;
            const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic;
            return (bool)resources.GetField("s_usingResourceKeys", flags)!.GetValue(null)!
                ? null : resources.GetField("_lock", flags)!.GetValue(null);
        }));
    }

    // System.Private.CoreLib in .NET 10.0.16. The exception constructors and System.SR have the same code in all of these.
    private static readonly ImmutableHashSet<Guid> ReviewedCoreLibraries = ImmutableHashSet.Create(
        new Guid("dfa0074b-07cb-47a4-91f7-a52720081e9c"), // Linux x64, glibc and musl
        new Guid("620a541f-925e-43d1-a9c4-5d225f3a1070"), // Linux ARM64, glibc and musl
        new Guid("651addfe-f486-4f40-a2e3-38faa7690d44"), // Windows x64
        new Guid("e97534c8-56e5-4649-9299-3c8a872e314c"), // Windows ARM64
        new Guid("609a7b8b-47ef-4f20-82be-13cce2e6d48a"), // Windows x86
        new Guid("03716c0f-94dc-4796-b8ed-c36a22a93d29"), // macOS x64
        new Guid("fe189551-a2e0-4237-8534-190f99ac8d8c")); // macOS ARM64

    internal static object? ObserveResourceLockModule(Guid module, Func<object?> observe)
    {
        ArgumentNullException.ThrowIfNull(observe);
        return ReviewedCoreLibraries.Contains(module) ? observe() : null;
    }

    internal static IrValue? ObserveExceptionInitialization(IrFactory factory, IrHavocRequest request, Func<string, bool> observe)
    {
        ArgumentNullException.ThrowIfNull(factory);
        ArgumentNullException.ThrowIfNull(request);
        if (request.Origin != IrHavocOrigin.Approximation || factory.GetVariableInfo(request.Variable).Type != factory.BooleanType ||
            IrOpaqueCallSite.ExceptionInitializationKind(factory, request.Site) is not { } kind)
        { return null; }
        ArgumentNullException.ThrowIfNull(observe);
        try
        {
            if (!observe(kind))
            { return null; }
        }
        catch (Exception exception) when (IsInitializationFailure(exception, includeMissingManifestResource: true))
        { return null; }
        return factory.CreateBooleanValue(false);
    }

    internal static bool WarmExceptionConstructor(string kind)
    {
        ArgumentNullException.ThrowIfNull(kind);
        if (!IrOpaqueCallSite.IsExceptionInitializationKind(kind))
        { throw new ArgumentOutOfRangeException(nameof(kind)); }
        if (!HasInvariantCulture())
        { return false; }
        Exception probe = kind switch
        {
            "Argument" => new ArgumentException(),
            "ArgumentNull" => new ArgumentNullException(),
            "ArgumentNullName" => new ArgumentNullException(nameof(kind)),
            "ArgumentRange" => new ArgumentOutOfRangeException(),
            "ArgumentRangeName" => new ArgumentOutOfRangeException(nameof(kind)),
            "InvalidOperation" => new InvalidOperationException(),
            "InvalidOperationNull" => new InvalidOperationException((string?)null),
            "DivideByZero" => new DivideByZeroException(),
            "NotSupported" => new NotSupportedException(),
            "NotImplemented" => new NotImplementedException(),
            "IOException" => new IOException(),
            "ObjectDisposedName" => new ObjectDisposedException(nameof(kind)),
            "Aggregate" => new AggregateException(),
            "AggregateNull" => new AggregateException((string?)null),
            _ => new KeyNotFoundException((string?)null)
        };
        return probe.GetType().Assembly == typeof(Exception).Assembly;
    }

    internal static IrValue? ObserveIntegralConvertInitialization(IrFactory factory, IrHavocRequest request, Func<string, bool> observe)
    {
        ArgumentNullException.ThrowIfNull(factory);
        ArgumentNullException.ThrowIfNull(request);
        if (request.Origin != IrHavocOrigin.Approximation || factory.GetVariableInfo(request.Variable).Type != factory.BooleanType ||
            IrOpaqueCallSite.IntegralConvertInitializationPrimitive(factory, request.Site) is not { } primitive)
        { return null; }
        ArgumentNullException.ThrowIfNull(observe);
        try
        {
            if (!observe(primitive))
            { return null; }
        }
        catch (Exception exception) when (IsInitializationFailure(exception, includeMissingManifestResource: false))
        { return null; }
        return factory.CreateBooleanValue(false);
    }

    // Runtime source: primitive tags are produced by IrOpaqueCallSite (SharpProof.Ir
    // IrOpaqueCallEffects: IsDefaultComparerPrimitive / IntegralConvertInitializationPrimitive /
    // DictionaryInitializationPrimitive / DefaultComparerValuePrimitive); the switches below
    // (and in WarmDefaultDictionary / ReadDefaultComparer) must track that producer's set.
    internal static bool WarmIntegralConvert(string primitive)
    {
        ArgumentNullException.ThrowIfNull(primitive);
        if (primitive is not ("System_Boolean" or "System_SByte" or "System_Byte" or "System_Int16" or "System_UInt16" or
            "System_Char" or "System_Int32" or "System_UInt32" or "System_Int64" or "System_UInt64"))
        { throw new ArgumentOutOfRangeException(nameof(primitive)); }
        System.Runtime.CompilerServices.RuntimeHelpers.RunClassConstructor(typeof(Convert).TypeHandle);
        return primitive switch
        {
            "System_Boolean" => Convert.ToInt64(false) == 0 && Convert.ToInt64(true) == 1,
            "System_SByte" => Convert.ToInt64(sbyte.MinValue) == sbyte.MinValue && Convert.ToInt64(sbyte.MaxValue) == sbyte.MaxValue,
            "System_Byte" => Convert.ToInt64(byte.MinValue) == byte.MinValue && Convert.ToInt64(byte.MaxValue) == byte.MaxValue,
            "System_Int16" => Convert.ToInt64(short.MinValue) == short.MinValue && Convert.ToInt64(short.MaxValue) == short.MaxValue,
            "System_UInt16" => Convert.ToInt64(ushort.MinValue) == ushort.MinValue && Convert.ToInt64(ushort.MaxValue) == ushort.MaxValue,
            "System_Char" => Convert.ToInt64(char.MinValue) == char.MinValue && Convert.ToInt64(char.MaxValue) == char.MaxValue,
            "System_Int32" => Convert.ToInt64(int.MinValue) == int.MinValue && Convert.ToInt64(int.MaxValue) == int.MaxValue,
            "System_UInt32" => Convert.ToInt64(uint.MinValue) == uint.MinValue && Convert.ToInt64(uint.MaxValue) == uint.MaxValue,
            "System_Int64" => Convert.ToInt64(long.MinValue) == long.MinValue && Convert.ToInt64(long.MaxValue) == long.MaxValue,
            _ => Convert.ToInt64(0UL) == 0 && Convert.ToInt64((ulong)long.MaxValue) == long.MaxValue
        };
    }

    internal static IrValue? ObserveDictionaryInitialization(IrFactory factory, IrHavocRequest request, Func<string, bool> observe)
    {
        ArgumentNullException.ThrowIfNull(factory);
        ArgumentNullException.ThrowIfNull(request);
        if (request.Origin != IrHavocOrigin.Approximation || factory.GetVariableInfo(request.Variable).Type != factory.BooleanType ||
            IrOpaqueCallSite.DictionaryInitializationPrimitive(factory, request.Site) is not { } primitive)
        { return null; }
        ArgumentNullException.ThrowIfNull(observe);
        try
        {
            if (!observe(primitive))
            { return null; }
        }
        catch (Exception exception) when (IsInitializationFailure(exception, includeMissingManifestResource: false))
        { return null; }
        return factory.CreateBooleanValue(false);
    }

    internal static bool WarmDefaultDictionary(string primitive)
    {
        ArgumentNullException.ThrowIfNull(primitive);
        return primitive switch
        {
            "System_SByte" => ObserveDictionary<sbyte>(),
            "System_Byte" => ObserveDictionary<byte>(),
            "System_Int16" => ObserveDictionary<short>(),
            "System_UInt16" => ObserveDictionary<ushort>(),
            "System_Char" => ObserveDictionary<char>(),
            "System_Int32" => ObserveDictionary<int>(),
            "System_UInt32" => ObserveDictionary<uint>(),
            "System_Int64" => ObserveDictionary<long>(),
            "System_UInt64" => ObserveDictionary<ulong>(),
            _ => throw new ArgumentOutOfRangeException(nameof(primitive))
        };
    }

    private static bool ObserveDictionary<T>() where T : struct
    {
        var probe = new Dictionary<T, int>();
        probe.Add(default, 1);
        probe[default] = 2;
        return probe.ContainsKey(default) && probe[default] == 2;
    }

    internal static IrValue? ObserveFrameworkValue(IrFactory factory, IrHavocRequest request, Func<string, object?> read)
    {
        ArgumentNullException.ThrowIfNull(factory);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(read);
        if (request.Origin != IrHavocOrigin.Approximation ||
            IrOpaqueCallSite.DefaultComparerReplayPrimitive(factory, request.Site) is not { } primitive)
        { return null; }
        var type = factory.GetVariableInfo(request.Variable).Type;
        if (type != factory.BooleanType && factory.GetTypeInfo(type).Kind != IrTypeKind.Reference)
        { return null; }
        object? value;
        try
        { value = read(primitive); }
        catch (Exception exception) when (IsInitializationFailure(exception, includeMissingManifestResource: false))
        { return null; }
        if (value == null)
        { return null; }
        return type == factory.BooleanType ? factory.CreateBooleanValue(false) : factory.CreateReferenceValue(type, value);
    }

    internal static IrValue? ObserveDefaultComparerValue(IrFactory factory, IrOpaqueTerm term, Func<string, object?> read)
    {
        ArgumentNullException.ThrowIfNull(factory);
        ArgumentNullException.ThrowIfNull(term);
        ArgumentNullException.ThrowIfNull(read);
        if (IrOpaqueCallSite.DefaultComparerValuePrimitive(factory, term) is not { } primitive)
        { return null; }
        object? value;
        try
        { value = read(primitive); }
        catch (Exception exception) when (IsInitializationFailure(exception, includeMissingManifestResource: false))
        { return null; }
        return value == null ? null : factory.CreateReferenceValue(term.Type, value);
    }

    internal static object ReadDefaultComparer(string primitive)
    {
        ArgumentNullException.ThrowIfNull(primitive);
        return primitive switch
        {
            "System_SByte" => Comparer<sbyte>.Default,
            "System_Byte" => Comparer<byte>.Default,
            "System_Int16" => Comparer<short>.Default,
            "System_UInt16" => Comparer<ushort>.Default,
            "System_Char" => Comparer<char>.Default,
            "System_Int32" => Comparer<int>.Default,
            "System_UInt32" => Comparer<uint>.Default,
            "System_Int64" => Comparer<long>.Default,
            "System_UInt64" => Comparer<ulong>.Default,
            _ => throw new ArgumentOutOfRangeException(nameof(primitive))
        };
    }

    private IrTerm BeforeSynchronization(IrTerm goal)
    {
        if (_locks.IsEmpty)
        { return goal; }
        return Factory.Binary(IrBinaryOperator.AndAlso, goal,
            EffectGoalBuilder.NoReachableSites(Factory, _locks.Where(synchronization =>
                IrOpaqueCallSite.ExceptionResourceLockKind(Factory, synchronization.Site) == null).Select(synchronization => synchronization.Reach)));
    }

    private CallableReplayContext CreateReplay(IrTerm value, IrTerm safe)
    {
        var bindings = ImmutableDictionary.CreateBuilder<IrVarId, IrVarId>();
        var old = ImmutableDictionary.CreateBuilder<IrVarId, IrVarId?>();
        foreach (var parameter in _candidate.Parameters)
        {
            bindings[parameter.Entry] = parameter.Entry;
            bindings[parameter.Current] = parameter.Current;
            old[parameter.Old] = parameter.Entry;
        }
        return new(new CallableReplayContext(_candidate.Program, false, bindings.ToImmutable(), old.ToImmutable(),
            _candidate.Result is { } result ? [result] : [], value,
            ImmutableDictionary<IrVarId, (BigInteger, BigInteger)>.Empty, PassiveCallableVcBuilder.MaximumSteps, [],
            postconditionGuard: safe, replayOptions: ReplayOptions())
        { HavocChoices = _havocChoices }, _candidate.EntryConstraints);
    }

    internal ImmutableArray<string> CoreLabels(ProvenOutcome outcome)
    {
        ArgumentNullGuard.NotNull(outcome, nameof(outcome));
        if (outcome.Core.Any(justification => !_labels.ContainsKey(justification)))
        { throw new ArgumentException("The core contains a foreign justification.", nameof(outcome)); }
        return [.. outcome.Core.Select(justification => _labels[justification]).Distinct(StringComparer.Ordinal).OrderBy(label => label, StringComparer.Ordinal)];
    }

    internal ImmutableArray<OperationId> UsedBodyAssumptions(ProvenOutcome outcome)
    {
        System.ArgumentNullException.ThrowIfNull(outcome);
        CoreLabels(outcome);
        return [.. outcome.Core.Where(_assumes.ContainsKey).Select(justification => _assumes[justification]).Distinct()];
    }

    internal ImmutableDictionary<IrVarId, IrValue> ProjectModel(RefutedOutcome outcome)
    {
        ArgumentNullGuard.NotNull(outcome, nameof(outcome));
        return _candidate.Parameters.ToImmutableDictionary(parameter => parameter.Entry, parameter => ((parameter.Entry.IsDefault || parameter.Current.IsDefault || parameter.Old.IsDefault) ? throw new System.ArgumentException("Value must be initialized.", nameof(parameter)) : (outcome.Model.Assignments[parameter.Entry])));
    }

    private bool IsValidCallPreconditionOrdinal(int ordinal)
    {
        return ordinal >= 0 && ordinal < CallPreconditionCount;
    }

    private static bool IsInitializationFailure(Exception exception, bool includeMissingManifestResource)
    {
        return exception is TypeInitializationException or OutOfMemoryException ||
            (includeMissingManifestResource && exception is System.Resources.MissingManifestResourceException);
    }

    private void RequireOrdinal(int ordinal)
    {
        if ((uint)ordinal >= (uint)_goals.Length)
        { throw new ArgumentOutOfRangeException(nameof(ordinal)); }
    }
}
