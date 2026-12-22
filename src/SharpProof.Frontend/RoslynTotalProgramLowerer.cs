namespace SharpProof.Frontend;

// Candidate scalar CFG. The bounded region route is separate from the
// unchanged ordinary CFG path; unsupported forms remain incomplete.
internal sealed partial class RoslynTotalProgramLowerer(TotalLoweringContext context, CancellationToken cancellationToken,
    TotalSourceCallSession? calls = null, bool externalFilterSearch = false,
    Func<IMethodSymbol, bool>? preserveSourceCall = null, ImmutableArray<TotalShadowCallHop> shadowAncestry = default, bool? captureShadowCallAncestry = null)
{
    private readonly TotalLoweringContext _context = context ?? throw new ArgumentNullException(nameof(context));
    private readonly ImmutableArray<TotalShadowCallHop> _shadowAncestry = shadowAncestry.IsDefault ? [] : shadowAncestry;
    private readonly bool _captureShadowCallAncestry = captureShadowCallAncestry ?? context.CaptureShadowCallAncestry;
    private IrProgramBuilder _builder = new(context.Factory);
    private readonly ImmutableArray<FrontendProgramAbstention>.Builder _abstentions = ImmutableArray.CreateBuilder<FrontendProgramAbstention>();
    private readonly ImmutableDictionary<BasicBlock, IrBlockId>.Builder _blocks = ImmutableDictionary.CreateBuilder<BasicBlock, IrBlockId>();
    private RoslynTotalExpressionLowerer _expressions = null!;
    private readonly CancellationToken _cancellationToken = cancellationToken;
    private readonly TotalSourceCallSession? _calls = calls;
    private readonly bool _externalFilterSearch = externalFilterSearch;
    private readonly Func<IMethodSymbol, bool>? _preserveSourceCall = preserveSourceCall;
    private readonly ImmutableDictionary<IrCallInstruction, IMethodSymbol>.Builder _preservedSourceCalls = ImmutableDictionary.CreateBuilder<IrCallInstruction, IMethodSymbol>();
    private readonly ImmutableDictionary<IrAssignInstruction, TotalCallPrecondition>.Builder _callPreconditions = ImmutableDictionary.CreateBuilder<IrAssignInstruction, TotalCallPrecondition>();
    private readonly HashSet<IrVarId> _sharedCapturedCells = [];
    private SourceCallFrame? _frame;
    private OperationId? _regionStructural;
    private IrBlockId _ordinaryExceptionalExit;
    private bool _constructionLimitExceeded;
    private CSharpInvocationEmissionPolicy? _emission;
    private Compilation? _emissionCompilation;
    private CompilerElisionContinuationPlanner _compilerElision = null!;
    private readonly TotalRegionWork _regionWork = new(cancellationToken, calls);

    // Set for a caller that only asks whether the body lowers exactly. An
    // abstention is never withdrawn, so once one is recorded the result is
    // inexact whatever the rest of the body lowers to; stop there.
    internal bool StopAtFirstAbstention { get; init; }

    // Whether a feature admitted since the audit's first gaps binds in the body
    // being lowered; a retry refuses it in a callee (TotalSourceCallSession).
    private bool AdmitExtension(CalleeExtension extension)
    {
        return _calls?.AdmitExtension(_context.Target, extension) != false;
    }

    private bool IsRootBody()
    {
        return _calls?.IsRoot(_context.Target) != false;
    }

    // Zero outside the initializers of a class a body constructs: they are that
    // class's code, run under the body being lowered, not the body itself.
    private int _constructionInitializers;

    private bool InConstructionInitializer()
    {
        return _constructionInitializers != 0;
    }

    // What the lowering had used when it first abstained. A retry that does
    // nothing differently up to there abstains there too.
    internal (CalleeExtension Bound, bool RanOut)? FirstAbstention { get; private set; }

    private void Abstain(FrontendProgramAbstention abstention)
    {
        if (_abstentions.Count == 0)
        {
            FirstAbstention = (_calls?.BoundExtensions ?? CalleeExtension.None,
                _constructionLimitExceeded || _regionWork.ConstructionLimitExceeded || _calls?.EverRanOut == true);
        }
        _abstentions.Add(abstention);
    }

    private void StopIfAbstained()
    {
        if (StopAtFirstAbstention && _abstentions.Count != 0)
        { throw new RegionIncompleteException(); }
    }

    internal FrontendProgramLoweringResult Lower(ControlFlowGraph graph)
    {
        graph = RepositoryParameterGuard.NotNull(graph, nameof(graph));
        if (_calls != null && !_calls.Enter(_context.Target))
        { return IncompleteRegion(_context.Factory.CreateOperation("candidate:cfg"), site: "SourceCallEntry"); }
        try
        {
            LowerCore(graph);
            var result = Result();
            if (_regionGraph != null)
            { SpendRegionOrderBudget(result.Program); }
            return result;
        }
        catch (FrontendLoweringRejectionException incomplete)
        { return IncompleteRegion(_regionStructural ?? _context.Factory.CreateOperation("candidate:cfg"), incomplete.Reason); }
        catch (RegionIncompleteException incomplete)
        { return IncompleteRegion(_regionStructural ?? _context.Factory.CreateOperation("candidate:cfg"), incomplete.Reason, incomplete.Site); }
        finally
        { _calls?.Leave(_context.Target); }
    }

    private void LowerCore(ControlFlowGraph graph, Func<IrBlockId, SourceCallFrame>? createFrame = null)
    {
        _cancellationToken.ThrowIfCancellationRequested();
        if (CSharpOperationSemantics.HasSynchronizedEntry(_context.Target))
        { throw new RegionIncompleteException(); }
        if (HasOwnIteratorBody(graph.OriginalOperation))
        { LowerIteratorCall(graph.OriginalOperation, createFrame); return; }
        if (HasAsyncDisposal(graph.OriginalOperation) && !AdmitExtension(CalleeExtension.AsyncDisposal))
        { throw new RegionIncompleteException(FrontendAbstention.UnsupportedStatement); }
        _emissionCompilation = _context.Compilation ??= graph.OriginalOperation.SemanticModel?.Compilation;
        _emission = _emissionCompilation == null ? null : new(_emissionCompilation);
        _compilerElision = new(graph, _context, _emission, _regionWork, _emissionCompilation);
        _context.TrackArrayReceivers(graph);
        _context.TrackDefaultComparers(graph);
        _context.TrackDefaultDictionaries(graph);
        _context.TrackDefaultHashSets(graph);
        _context.TrackFreshLists(graph);
        _context.TrackManagedValueReceivers(graph);
        _context.TrackStoreTargetCaptures(graph);
        var freshReceiver = _context.Target.MethodKind == MethodKind.Constructor &&
            KeepsConstructedReceiver(graph.OriginalOperation, _context.Compilation, 0, _cancellationToken);
        // Roslyn captures a local or parameter that a branching right-hand
        // side assigns; every capture of that id names the same variable. A
        // ref or out parameter of a frame that models it as a variable is
        // such a variable too: a store through the capture is the store to the
        // parameter, which the final pass reports as a write the caller sees.
        foreach (var captures in graph.Blocks.SelectMany(block => block.Operations).OfType<IFlowCaptureOperation>().GroupBy(capture => capture.Id))
        {
            var symbols = captures.Select(capture => capture.Value switch
            {
                IParameterReferenceOperation parameter when _context.OwnsParameter(parameter.Parameter) &&
                    (parameter.Parameter.RefKind == RefKind.None || _context.IsWritableRootReference(parameter.Parameter)) =>
                    (ISymbol)parameter.Parameter,
                ILocalReferenceOperation { Local.RefKind: RefKind.None } local => local.Local,
                _ => null
            }).Distinct(SymbolEqualityComparer.Default).ToImmutableArray();
            if (symbols.Length == 1 && symbols[0] is { } symbol)
            { _context.RecordStorageCapture(captures.Key, symbol); }
        }
        if (graph.Blocks.Length > MaximumRegionSteps || _context.Parameters.Length > MaximumRegionSteps / 2)
        { _constructionLimitExceeded = true; throw new RegionIncompleteException(); }
        var structural = _context.Factory.CreateOperation("candidate:cfg");
        var entry = _builder.CreateBlock("entry");
        if (createFrame == null)
        { _builder.SetEntry(entry); }
        else
        { _frame = createFrame(entry); }
        if (_context.HasScalarSignature && _context.OwnsBody(graph.OriginalOperation) &&
            (HasUnsupportedRegion(graph.Root) || graph.Blocks.Any(block =>
                block.FallThroughSuccessor?.Semantics is ControlFlowBranchSemantics.Throw or ControlFlowBranchSemantics.Rethrow)))
        { _regionStructural = structural; LowerRegions(graph, entry, structural, freshReceiver); return; }
        if (!_context.HasScalarSignature || !_context.OwnsBody(graph.OriginalOperation) ||
            HasUnsupportedRegion(graph.Root) || !TrySelect(graph.Blocks[0], out var selected))
        {
            Abstain(new(structural, _context.HasScalarSignature ? FrontendAbstention.UnsupportedControlFlow : FrontendAbstention.UnsupportedType));
            Return(entry, structural);
            return;
        }
        foreach (var binding in _context.Inputs)
        {
            _builder.Assign(entry, structural, binding.Current, _context.Factory.Variable(binding.Entry));
            _builder.Assign(entry, structural, binding.PreState, _context.Factory.Variable(binding.Entry));
        }
        EmitEntrySpecificationAssumptions(entry);
        foreach (var block in selected)
        {
            _blocks.AddUnique(block, _builder.CreateBlock("cfg:" + block.Ordinal.ToString(CultureInfo.InvariantCulture)));
        }
        var exceptionalExit = _builder.CreateBlock("exceptional:exit");
        _ordinaryExceptionalExit = exceptionalExit;
        EmitRootExceptionalExit(exceptionalExit, structural, graph.OriginalOperation);
        var closure = RootParameterClosurePlan.TryCreate(_context.Target, _context.Compilation, _cancellationToken);
        IrTerm? rootClosureFrame = null;
        ImmutableArray<IrMemberId> rootClosureFields = [];
        if (closure != null)
        {
            var frameType = _context.Factory.GetOrCreateReferenceType(_context.Factory.CreateIdentity(), "root-parameter-closure-frame");
            _context.Factory.RegisterClosureFrameType(frameType, closure.Fields);
            var frame = _context.Temporary(frameType);
            _builder.Allocate(entry, _context.Factory.CreateOperation(closure.HasLocals ? IrClosureFrameSite.LocalDescription : IrClosureFrameSite.Description), frameType, frame);
            var fields = ImmutableArray.CreateBuilder<IrMemberId>();
            for (var slot = 0; slot < closure.Captures.Length; slot++)
            {
                SpendRegion();
                var capture = closure.Captures[slot];
                IrTerm captured = capture is IParameterSymbol parameter
                    ? _context.Factory.Variable(_context.Parameters[parameter.Ordinal].Current)
                    : CSharpOperationSemantics.DefaultValue(_context.Factory, _context.Type(((ILocalSymbol)capture).Type));
                if (closure.Fields[slot] == ResourceStorageKind.Reference)
                { captured = _context.Factory.Cast(_context.Factory.ObjectType, captured); }
                var member = _context.Factory.GetOrCreateMember(_context.Factory.CreateIdentity(), _context.Factory.ObjectType,
                    IrClosureFrameSite.FieldName(slot), captured.Type, false);
                fields.Add(member);
                _builder.FieldStore(entry, _context.FreshWriteSite(graph.OriginalOperation), IrWriteRegion.Field,
                    _context.Factory.Cast(_context.Factory.ObjectType, _context.Factory.Variable(frame)), member, captured);
            }
            for (var slot = closure.Captures.Length; slot < closure.Fields.Length; slot++)
            {
                SpendRegion();
                var cache = _context.Factory.GetOrCreateMember(_context.Factory.CreateIdentity(), _context.Factory.ObjectType,
                    IrClosureFrameSite.FieldName(slot), _context.Factory.ObjectType, false);
                _builder.FieldStore(entry, _context.FreshWriteSite(graph.OriginalOperation), IrWriteRegion.Field,
                    _context.Factory.Cast(_context.Factory.ObjectType, _context.Factory.Variable(frame)), cache,
                    _context.Factory.Null(_context.Factory.ObjectType));
            }
            rootClosureFrame = _context.Factory.Variable(frame);
            rootClosureFields = fields.ToImmutable();
        }
        _expressions = new(_context, _builder, exceptionalExit)
        {
            RootClosure = closure,
            RootClosureFrame = rootClosureFrame,
            RootClosureFields = rootClosureFields,
            Spend = SpendRegion,
            Calls = _calls,
            PrepareEmptyArray = _calls == null ? null : _calls.PrepareEmptyArray,
            SourceCall = InlineSourceCall,
            AwaitedSourceCall = InlineAwaitedSourceCall,
            SourceOperator = InlineSourceOperator,
            TypeInitializationFree = type => _calls?.HasNoTypeInitialization(type) == true,
            ExtensionAdmitted = AdmitExtension,
            RootBody = IsRootBody,
            InConstructionInitializer = InConstructionInitializer,
            SourceGetter = InlineSourceGetter,
            InitializedStatic = InitializedStaticValue,
            ImmutableStatic = HoldsImmutableStatic,
            SourceConstruction = InlineSourceConstruction,
            SourceSetter = InlineSourceSetter,
            FreshReceiver = freshReceiver,
            AllowObjectWidening = _calls?.MetadataRequiresEnabled == true,
            AllowOpaqueCalls = _preserveSourceCall == null && _calls?.OpaqueCalls == true,
            ShadowCallSkeleton = _preserveSourceCall != null,
            OpaqueEffects = _calls?.OpaqueEffects,
            MetadataCallee = _preserveSourceCall == null ? PrepareMetadataCallee : null,
            MetadataPreconditions = RecordMetadataCallPreconditions,
            OutArgumentStorage = ReferenceArguments,
            ReceiverAfterArguments = ReceiverAfterArguments,
            ApproximateElementReads = _calls?.ApproximateElementReads == true,
            PinElementReads = _calls?.PinElementReads == true,
            DelegateBinding = _calls == null ? null : _calls.CanBindDelegate,
            ExceptionTarget = _frame == null ? null : (kind, site) => site.IsDefault ? throw new System.ArgumentOutOfRangeException(nameof(site)) : (_frame.Search(kind, site, static target => target.IsDefault ? throw new System.ArgumentOutOfRangeException(nameof(target)) : (target)))
        };
        EmitClosureFrame(entry, graph.OriginalOperation, includeAnonymous: closure == null);
        if (graph.OriginalOperation.Language != LanguageNames.VisualBasic)
        { _builder.Goto(entry, structural, _blocks[graph.Blocks[0]]); }
        EmitAsyncEntry(_blocks[graph.Blocks[0]], graph.OriginalOperation);
        foreach (var source in selected)
        {
            var block = _blocks[source];
            if (!source.IsReachable && !_captureShadowCallAncestry && _preserveSourceCall == null)
            {
                // Roslyn retains constant-folded dead arms in the CFG. Keep
                // their IR blocks typed, but never lower their side effects.
                // Shadow call skeletons retain dead precondition markers.
                Return(block, structural, ImpossibleResult(source));
                continue;
            }
            foreach (var operation in source.Operations)
            {
                block = Statement(operation, block);
                StopIfAbstained();
            }
            var site = source.BranchValue == null ? structural : _context.Site(source.BranchValue);
            var branch = source.FallThroughSuccessor;
            if (source.BranchValue is { } specification && _context.IsSpecificationOperation(specification) &&
                source.ConditionKind != ControlFlowConditionKind.None)
            {
                if (!_compilerElision.TryElidedSpecificationContinuation(source, out var continuation))
                { throw new RegionIncompleteException(); }
                var target = branch?.Destination is { IsReachable: true } reachable ? reachable : continuation;
                _builder.Goto(block, structural, _blocks[target]);
            }
            else if (source.BranchValue is { } elided && _compilerElision.IsElidedSpecificationPart(elided) &&
                branch?.Destination is { } specificationContinuation)
            {
                var target = CompilerElisionContinuationPlanner.ElidedEmissionSuccessor(source,
                    allowUnreachableCompilerElision: _captureShadowCallAncestry).Destination!;
                _builder.Goto(block, structural, _blocks[target]);
            }
            else if (branch?.Semantics == ControlFlowBranchSemantics.Return)
            {
                if (source.BranchValue is { } returnOperation && _context.Result is { } result)
                {
                    var value = Value(returnOperation, block);
                    _builder.Assign(value.Continuation, site, result, Bridge(value.Value, _context.Factory.GetVariableInfo(result).Type));
                    Return(value.Continuation, site, _context.Factory.Variable(result));
                }
                else
                {
                    Return(block, site);
                }
            }
            else if (source.Kind == BasicBlockKind.Exit)
            {
                // Nonvoid C# fallthrough is rejected by the compiler. A
                // constant loop can still expose its impossible exit in CFG;
                // keep that structural return typed, behind its false edge.
                IrTerm? filler = _context.Result is { } exitResult && source.Predecessors.Any(predecessor => predecessor.Semantics == ControlFlowBranchSemantics.Regular)
                    ? CSharpOperationSemantics.DefaultValue(_context.Factory, _context.Factory.GetVariableInfo(exitResult).Type)
                    : null;
                Return(block, site, filler);
            }
            else if (source.ConditionKind != ControlFlowConditionKind.None && source.BranchValue is { } condition &&
                branch?.Destination is { } fallThrough && source.ConditionalSuccessor?.Destination is { } conditional)
            {
                var value = Condition(condition, block);
                var whenTrue = source.ConditionKind == ControlFlowConditionKind.WhenTrue;
                site = ResourceLoopSite(condition, site);
                _builder.Branch(value.Continuation, site, value.Value,
                    _blocks[whenTrue ? conditional : fallThrough], _blocks[whenTrue ? fallThrough : conditional]);
            }
            else
            {
                _builder.Goto(block, site, _blocks[branch!.Destination!]);
            }
        }
        if (graph.OriginalOperation.Language == LanguageNames.VisualBasic)
        {
            InitializeVisualBasicLocalStorage(graph, entry, structural);
            _builder.Goto(entry, structural, _blocks[graph.Blocks[0]]);
        }
    }

    // The compiler allocates a closure frame where the scope of a captured
    // variable begins, also on paths that never create the delegate. A frame
    // the root closure plan does not place is a possible allocation at entry.
    private void EmitClosureFrame(IrBlockId entry, IOperation body, bool includeAnonymous = true)
    {
        RepositoryParameterGuard.ThrowIfInvalid(entry.IsDefault, nameof(entry));
        var emission = _emission;
        if (_preserveSourceCall != null || AnonymousFunctionCreation.FrameCapture(body, _context.Target,
            emission == null ? null : operation => emission.IsElided(operation), _cancellationToken, SpendRegion, includeAnonymous) is not { } function)
        { return; }
        var member = _context.Factory.GetOrCreateMember(_context.Factory.CreateIdentity(), _context.Factory.ObjectType,
            "opaque-call:closure-frame", _context.Factory.BooleanType, true);
        _builder.Call(entry, _context.OpaqueCallSite(function, IrOpaqueCallEffects.Allocates, "closure-frame"), null, member, null);
    }

    private void InitializeVisualBasicLocalStorage(ControlFlowGraph graph, IrBlockId entry, OperationId structural)
    {
        // Only storage actually referenced during lowering needs an initial
        // value. Unused, unreachable and compiler-elided declarations keep
        // their existing admission. VB initializes ordinary local storage
        // once per invocation, including locals declared inside loops.
        RepositoryParameterGuard.ThrowIfInvalid(entry.IsDefault, nameof(entry));
        RepositoryParameterGuard.ThrowIfInvalid(structural.IsDefault, nameof(structural));
        var bindings = _context.Variables.Where(binding => binding.Symbol is ILocalSymbol).ToImmutableArray();
        if (bindings.Length == 0)
        { return; }
        var owned = ImmutableHashSet.CreateBuilder<ISymbol>(SymbolEqualityComparer.Default);
        var pending = ImmutableStack<ControlFlowRegion>.Empty;
        pending = pending.Push(graph.Root);
        while (!pending.IsEmpty)
        {
            SpendRegion();
            var region = pending.Peek();
            pending = pending.Pop();
            foreach (var local in region.Locals)
            {
                SpendRegion();
                owned.Add(local);
            }
            foreach (var nested in region.NestedRegions)
            { pending = pending.Push(nested); }
        }
        foreach (var binding in bindings)
        {
            SpendRegion();
            var local = (ILocalSymbol)binding.Symbol;
            if (!owned.Contains(local))
            { throw new RegionIncompleteException(); }
            if (local.IsStatic || local.RefKind != RefKind.None)
            { throw new RegionIncompleteException(FrontendAbstention.UnsupportedMutation); }
            _builder.Assign(entry, structural, binding.Variable,
                RoslynValueTypeValidation.LocalStorageDefault(_context.Factory, local.Type, binding.Variable));
        }
    }

    // Calling an iterator runs none of its body: the call only creates the
    // compiler's enumerator object, which captures the receiver and the
    // arguments, and returns it. The body, argument checks included, runs
    // as the result is enumerated, which is a later call on that object
    // (C# specification, iterators). So the call is a fresh allocation of
    // an object whose runtime type is left unknown, and its result. An
    // async iterator is excluded by the signature, and one with contract
    // clauses is not modeled: those clauses would describe the enumeration.
    private void LowerIteratorCall(IOperation root, Func<IrBlockId, SourceCallFrame>? createFrame)
    {
        root = RepositoryParameterGuard.NotNull(root, nameof(root));
        if (!_context.HasScalarSignature || _context.Target.IsAsync && !TotalLoweringContext.IsAsyncIterator(_context.Target) || !_context.OwnsBody(root) ||
            _context.HasSpecifications || _context.Result is not { } result || !_context.Target.ReturnType.IsReferenceType)
        { throw new RegionIncompleteException(FrontendAbstention.UnsupportedStatement); }
        var structural = _context.Factory.CreateOperation("candidate:cfg");
        var entry = _builder.CreateBlock("entry");
        if (createFrame == null)
        { _builder.SetEntry(entry); }
        else
        { _frame = createFrame(entry); }
        foreach (var binding in _context.Inputs)
        {
            _builder.Assign(entry, structural, binding.Current, _context.Factory.Variable(binding.Entry));
            _builder.Assign(entry, structural, binding.PreState, _context.Factory.Variable(binding.Entry));
        }
        var site = _context.Site(root);
        _builder.Allocate(entry, site, _context.Factory.GetVariableInfo(result).Type, result);
        Return(entry, site, _context.Factory.Variable(result));
    }

    private bool HasOwnIteratorBody(IOperation root)
    {
        var pending = ImmutableStack<IOperation>.Empty;
        pending = pending.Push(root);
        while (!pending.IsEmpty)
        {
            var operation = pending.Peek();
            pending = pending.Pop();
            _cancellationToken.ThrowIfCancellationRequested();
            if (operation != root &&
                (operation is ILocalFunctionOperation or IAnonymousFunctionOperation))
            { continue; }
            if (operation.Kind is OperationKind.YieldBreak or OperationKind.YieldReturn)
            { return true; }
            foreach (var child in operation.ChildOperations)
            {
                pending = pending.Push(child);
            }
        }
        return false;
    }

    private void Return(IrBlockId block, OperationId site, IrTerm? value = null)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        RepositoryParameterGuard.ThrowIfInvalid(site.IsDefault, nameof(site));
        if (_frame == null)
        { _builder.Return(block, site, value); }
        else
        { _frame.Return(block, site, value); }
    }

    private IIncrementOrDecrementOperation? TryDiscardedStaticFieldMutation(IOperation operation)
    {
        var discarded = operation is IExpressionStatementOperation statement ? statement.Operation : operation;
        var conversionAllowed = false;
        if (discarded is ISimpleAssignmentOperation { IsRef: false, Target: IDiscardOperation } assignment)
        {
            discarded = assignment.Value;
            conversionAllowed = true;
        }
        var depth = 0;
        while (discarded is IParenthesizedOperation or IConversionOperation)
        {
            if (++depth >= 256)
            { return null; }
            SpendRegion();
            if (discarded is IParenthesizedOperation parenthesized)
            {
                discarded = parenthesized.Operand;
                continue;
            }
            var conversion = (IConversionOperation)discarded;
            if (!conversionAllowed || conversion.IsChecked || conversion.OperatorMethod != null || !conversion.Conversion.IsNumeric ||
                !CSharpOperationSemantics.TryGetScalarInteger(conversion.Type?.SpecialType ?? SpecialType.None, out _) ||
                !CSharpOperationSemantics.TryGetScalarInteger(conversion.Operand.Type?.SpecialType ?? SpecialType.None, out _))
            { return null; }
            discarded = conversion.Operand;
        }
        return discarded is IIncrementOrDecrementOperation { IsChecked: false, OperatorMethod: null, Target: IFieldReferenceOperation { Field.IsStatic: true, Field.Type.SpecialType: SpecialType.System_Int32, Instance: null } field } increment &&
            (CSharpOperationSemantics.IsSupportedFieldWrite(field.Field, _context.Target.ContainingAssembly) ||
                _expressions.IsInitializedStaticWrite(field.Field)) ? increment : null;
    }

    private IIncrementOrDecrementOperation? TryDiscardedInstanceFieldMutation(IOperation operation)
    {
        var discarded = operation is IExpressionStatementOperation statement ? statement.Operation : operation;
        if (discarded is ISimpleAssignmentOperation { IsRef: false, Target: IDiscardOperation } assignment)
        { discarded = assignment.Value; }
        var depth = 0;
        while (discarded is IParenthesizedOperation parenthesized)
        {
            if (++depth >= 256)
            { return null; }
            SpendRegion();
            discarded = parenthesized.Operand;
        }
        return discarded is IIncrementOrDecrementOperation { IsChecked: false, OperatorMethod: null, Target: IFieldReferenceOperation { Field.IsStatic: false, Field.Type.SpecialType: SpecialType.System_Int32 } field } increment &&
            CSharpOperationSemantics.IsSupportedFieldWrite(field.Field, _context.Target.ContainingAssembly) ? increment : null;
    }
    private void EmitEntrySpecificationAssumptions(IrBlockId entry)
    {
        RepositoryParameterGuard.ThrowIfInvalid(entry.IsDefault, nameof(entry));
        foreach (var assumption in _context.EntrySpecificationAssumptions)
        {
            SpendRegion();
            _builder.Assume(entry, assumption.Site, assumption.Condition);
        }
    }

    private IrBlockId Statement(IOperation operation, IrBlockId block)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        SpendRegion();
        if (_context.TryGetSpecificationAssumption(operation, out var assumption, out var site))
        {
            // Elided arguments have no runtime evaluation. This is the owning
            // static filter, including the clause's definedness domain.
            _builder.Assume(block, site, assumption);
            return block;
        }
        if (_context.IsSpecificationOperation(operation))
        {
            return block;
        }
        if (_emission?.IsElided(operation) == true)
        { return block; }
        if (TryDiscardedStaticFieldMutation(operation) is { } discardedMutation)
        {
            _builder.Write(block, _context.Site(discardedMutation), IrWriteRegion.Static);
            return block;
        }
        if (TryDiscardedInstanceFieldMutation(operation) is { } discardedInstanceMutation)
        {
            var value = _expressions.LowerDiscardedInstanceFieldMutation(discardedInstanceMutation, block);
            if (!value.Classification.IsExact)
            { Abstain(new(_context.Site(operation), value.Classification.Abstention)); }
            return value.Continuation;
        }
        switch (operation)
        {
            case IExpressionStatementOperation
            {
                Operation: IObjectCreationOperation
                {
                    Type.SpecialType: SpecialType.System_Object,
                    Constructor.Parameters.Length: 0,
                    Arguments.Length: 0,
                    Initializer: null
                } creation
            }:
                // The core Object constructor has no managed body effects.
                // The discarded identity never enters the value domain.
                _builder.Allocate(block, _context.Site(creation), _context.Factory.ObjectType);
                return block;
            case IExpressionStatementOperation { Operation: IInvocationOperation invocation } when _context.IsSpecificationOperation(invocation):
                return block;
            case IExpressionStatementOperation expression:
                return Value(expression.Operation, block).Continuation;
            case IInvocationOperation invocation when CSharpOperationSemantics.IsMonitorAttempt(invocation, () => AdmitExtension(CalleeExtension.Lock)):
                return Value(invocation, block).Continuation;
            // A compiler-generated call statement, such as the Dispose a
            // foreach or using runs in its finally, is a value discarded.
            case IInvocationOperation { IsImplicit: true } implicitCall:
                return Value(implicitCall, block).Continuation;
            // So is the `await` of the DisposeAsync that an `await foreach` or
            // `await using` runs there.
            case IAwaitOperation { IsImplicit: true } implicitAwait:
                return Value(implicitAwait, block).Continuation;
            case ISimpleAssignmentOperation or IIncrementOrDecrementOperation or ICompoundAssignmentOperation:
                return Value(operation, block).Continuation;
            case IFlowCaptureOperation { Value: IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance } } thisCapture
                when _expressions.IsImplicitThis(thisCapture.Value):
                _context.RecordThisCapture(thisCapture.Id);
                return block;
            // A span element captured only as the target of an assignment: the
            // getter and its bounds check run here, before the right-hand side.
            case IFlowCaptureOperation { Value: IPropertyReferenceOperation element } spanCapture
                when _context.IsStoreTargetCapture(spanCapture.Id) && _expressions.IsAdmittedSpanElement(element):
                {
                    var target = _expressions.LowerSpanElement(element, block, 0);
                    if (!target.Classification.IsExact)
                    { Abstain(new(_context.Site(element), target.Classification.Abstention)); }
                    _context.RecordPropertyCapture(spanCapture.Id, element);
                    return target.Continuation;
                }
            // A property of `this` captured only as the target of an assignment
            // is named, not read: the getter does not run.
            case IFlowCaptureOperation { Value: IPropertyReferenceOperation { Arguments.Length: 0, Property.IsStatic: false } property } propertyCapture
                when _context.IsStoreTargetCapture(propertyCapture.Id) && _expressions.IsImplicitThis(property.Instance):
                _context.RecordPropertyCapture(propertyCapture.Id, property);
                return block;
            // The same for a property or field of another object: its receiver
            // is evaluated here, before the right-hand side runs, and the
            // store reads that value.
            case IFlowCaptureOperation
            {
                Value: IPropertyReferenceOperation { Arguments.Length: 0, Property.IsStatic: false, Instance: { } propertyReceiver } otherProperty
            } otherPropertyCapture
                when _context.IsStoreTargetCapture(otherPropertyCapture.Id) && IsPinnableStoreReceiver(propertyReceiver) &&
                    AdmitExtension(CalleeExtension.StoreReceiver):
                {
                    var pinned = _expressions.PinStoreReceiver(propertyReceiver, block);
                    if (!pinned.Classification.IsExact)
                    { Abstain(new(_context.Site(propertyReceiver), pinned.Classification.Abstention)); }
                    _context.RecordPropertyCapture(otherPropertyCapture.Id, otherProperty);
                    return pinned.Continuation;
                }
            case IFlowCaptureOperation
            {
                Value: IFieldReferenceOperation { Field.IsStatic: false, Instance: { } fieldReceiver } otherField
            } otherFieldCapture
                when _context.IsStoreTargetCapture(otherFieldCapture.Id) && IsPinnableStoreReceiver(fieldReceiver) &&
                    AdmitExtension(CalleeExtension.StoreReceiver):
                {
                    var pinned = _expressions.PinStoreReceiver(fieldReceiver, block);
                    if (!pinned.Classification.IsExact)
                    { Abstain(new(_context.Site(fieldReceiver), pinned.Classification.Abstention)); }
                    _context.RecordFieldCapture(otherFieldCapture.Id, otherField);
                    return pinned.Continuation;
                }
            case IFlowCaptureOperation { Value: IFieldReferenceOperation field } fieldCapture
                when CSharpOperationSemantics.IsSupportedFieldRead(field.Field) && _expressions.IsImplicitThis(field.Instance) &&
                    !_context.IsManagedValueReceiverCapture(fieldCapture.Id):
                _context.RecordFieldCapture(fieldCapture.Id, field);
                return block;
            case IFlowCaptureOperation capture:
                {
                    var value = _expressions.LowerReceiverValue(capture.Value, block, 0);
                    if (!value.Classification.IsExact)
                    { Abstain(new(_context.Site(capture.Value), value.Classification.Abstention)); }
                    _context.RecordConcatenationOperands(capture.Id, value.ConcatenationOperands);
                    _builder.Assign(value.Continuation, _context.Site(operation), _context.Capture(capture.Id, capture.Value.Type), Bridge(value.Value, _context.Factory.GetVariableInfo(_context.Capture(capture.Id, capture.Value.Type)).Type));
                    return value.Continuation;
                }
            default:
                Abstain(new(_context.Site(operation), FrontendAbstention.UnsupportedStatement));
                return block;
        }
    }

    // A value of a reference type, other than `this` or `base`, that the store
    // can hold. A struct receiver is a place, and holding its value would
    // store into a copy.
    private bool IsPinnableStoreReceiver(IOperation receiver)
    {
        return receiver is not IInstanceReferenceOperation && !_expressions.IsImplicitThis(receiver) &&
            receiver.Type is { IsReferenceType: true };
    }

    private TotalBodyValue Condition(IOperation operation, IrBlockId block)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        var value = Value(operation, block);
        // Unsupported handler success captures can be untyped; their
        // approximation is not a Boolean branch condition.
        if (value.Value.Type != _context.Factory.BooleanType)
        { throw new RegionIncompleteException(); }
        return value;
    }

    private TotalBodyValue Value(IOperation operation, IrBlockId block)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        var value = _expressions.LowerBodyValue(operation, block);
        if (!value.Classification.IsExact)
        {
            Abstain(new(_context.Site(operation), value.Classification.Abstention));
        }
        return value;
    }

    private FrontendProgramLoweringResult Result(IrProgram? program = null)
    {
        program ??= _builder.Build();
        program = InvalidateReferenceInputs(program);
        var instructions = 0;
        foreach (var block in program.Blocks)
        {
            _cancellationToken.ThrowIfCancellationRequested();
            if (block.Instructions.Length > MaximumRegionSteps - instructions)
            {
                _constructionLimitExceeded = true;
                throw new RegionIncompleteException();
            }
            instructions += block.Instructions.Length;
        }
        return new(program, _abstentions.Count == 0 ? FrontendSubsetClassification.Exact : FrontendSubsetClassification.Abstain(_abstentions[0].Reason),
            _context.Variables, _context.Captures, _abstentions.ToImmutable(), _context.Origin)
        {
            SourceInitializationEffectsComplete = _calls?.SourceInitializationEffectsComplete ?? true,
            SourceInitializationAllocates = _calls?.SourceInitializationAllocates ?? false,
            IsShadowCallSkeleton = _preserveSourceCall != null,
            PreservedSourceCalls = _preservedSourceCalls.ToImmutable(),
            CallPreconditions = _callPreconditions.ToImmutable()
        };
    }

    private bool HasUnsupportedRegion(ControlFlowRegion region)
    {
        var pending = ImmutableStack<ControlFlowRegion>.Empty;
        pending = pending.Push(region);
        var remaining = MaximumRegionSteps;
        while (!pending.IsEmpty)
        {
            _cancellationToken.ThrowIfCancellationRequested();
            if (_calls != null)
            { SpendRegion(); }
            if (--remaining < 0)
            { return true; }
            var current = pending.Peek();
            pending = pending.Pop();
            if (current.Kind is not (ControlFlowRegionKind.Root or ControlFlowRegionKind.LocalLifetime))
            { return true; }
            foreach (var child in current.NestedRegions)
            {
                pending = pending.Push(child);
            }
        }
        return false;
    }

    private bool TrySelect(BasicBlock entry, out ImmutableArray<BasicBlock> selected)
    {
        var visited = ImmutableHashSet.CreateBuilder<BasicBlock>();
        var active = ImmutableHashSet.CreateBuilder<BasicBlock>();
        var order = ImmutableArray.CreateBuilder<BasicBlock>();
        var pending = ImmutableStack<(BasicBlock Block, bool Exit)>.Empty;
        pending = pending.Push((entry, false));
        selected = default;
        while (!pending.IsEmpty)
        {
            SpendRegion();
            var (block, exit) = pending.Peek();
            pending = pending.Pop();
            if (exit)
            {
                active.Remove(block);
                order.Add(block);
                continue;
            }
            // Ordinary scalar cycles remain owned original IR. The worker
            // derives loop proof/search encodings; region cycles stay closed.
            if (active.Contains(block))
            { continue; }
            if (!visited.Add(block))
            { continue; }
            active.Add(block);
            pending = pending.Push((block, true));
            // LIFO reproduces the old fall-through-then-conditional DFS order.
            foreach (var branch in ImmutableArray.Create(block.ConditionalSuccessor, block.FallThroughSuccessor))
            {
                if (branch == null)
                { continue; }
                if (!branch.FinallyRegions.IsEmpty || branch.Semantics is not (ControlFlowBranchSemantics.Regular or ControlFlowBranchSemantics.Return))
                { return false; }
                if (branch.Destination is { } destination)
                { pending = pending.Push((destination, false)); }
            }
        }
        selected = order.ToImmutable().Reverse().ToImmutableArray();
        return true;
    }
}
