namespace SharpProof.Frontend;

internal sealed partial class RoslynTotalProgramLowerer
{
    internal const int MaximumRegionSteps = 4096;
    internal sealed class RegionIncompleteException(
        FrontendAbstention reason = FrontendAbstention.UnsupportedControlFlow,
        string? detail = null,
        [System.Runtime.CompilerServices.CallerMemberName] string member = "")
        : Exception
    {
        internal FrontendAbstention Reason { get; } = reason;
        internal string Site { get; } = detail ?? ArgumentNullGuard.NotNull(member, nameof(member));
    }
    private readonly struct RegionExceptionToken(IrExceptionKind kind, OperationId site, int ordinal)
    {
        internal IrExceptionKind Kind { get; } = kind;
        internal OperationId Site { get; } = (site.IsDefault ? throw new System.ArgumentOutOfRangeException(nameof(site)) : site);
        internal int Ordinal { get; } = ordinal;
    }
    private sealed class RegionFinally(ControlFlowRegion region, IrVarId selector, IrBlockId dispatch)
    {
        internal ControlFlowRegion Region { get; } = (region ?? throw new System.ArgumentNullException(nameof(region)));
        internal IrVarId Selector { get; } = (selector.IsDefault ? throw new System.ArgumentOutOfRangeException(nameof(selector)) : selector);
        internal IrBlockId Dispatch { get; } = (dispatch.IsDefault ? throw new System.ArgumentOutOfRangeException(nameof(dispatch)) : dispatch);
        internal ImmutableArray<(IrBlockId Entry, IrBlockId Target, OperationId Site, RegionExceptionToken? Exception)>.Builder Transfers { get; } = ImmutableArray.CreateBuilder<(IrBlockId Entry, IrBlockId Target, OperationId Site, RegionExceptionToken? Exception)>();
        internal ImmutableDictionary<(IrBlockId Target, OperationId Site, IrExceptionKind? Kind, bool Return), IrBlockId>.Builder Entries { get; } = ImmutableDictionary.CreateBuilder<(IrBlockId Target, OperationId Site, IrExceptionKind? Kind, bool Return), IrBlockId>();
    }
    private Dictionary<ControlFlowRegion, ImmutableArray<IrExceptionKind>> _regionCatchKinds = null!;
    private Dictionary<ControlFlowRegion, ITypeSymbol?> _regionCatchTypes = null!;
    private Dictionary<ControlFlowRegion, IrVarId> _regionCaught = null!;
    private Dictionary<(ControlFlowRegion Catch, int Token), IrBlockId> _regionCatchEntries = null!;
    private Dictionary<(IrExceptionKind Kind, OperationId Site), RegionExceptionToken> _regionTokens = null!;
    private Dictionary<OperationId, (INamedTypeSymbol Type, bool Exact)>? _explicitThrowTypes;
    private List<(IrBlockId Block, ControlFlowRegion Source, ControlFlowRegion Catch, OperationId Site)> _regionRethrows = null!;
    private List<ILocalSymbol> _regionLocals = null!;
    private List<RegionFinally> _regionFinallyOrder = null!;
    private List<RegionFilter> _regionFilterOrder = null!;
    private ControlFlowGraph _regionGraph = null!;
    private BasicBlock _regionSource = null!;
    private Dictionary<ControlFlowRegion, RegionFinally> _regionFinallys = null!;
    private IrBlockId _regionExceptionalExit;

    private void LowerRegions(ControlFlowGraph graph, IrBlockId entry, OperationId structural, bool freshReceiver)
    {
        RepositoryParameterGuard.ThrowIfInvalid(entry.IsDefault, nameof(entry));
        RepositoryParameterGuard.ThrowIfInvalid(structural.IsDefault, nameof(structural));
        _regionGraph = graph;
        _regionCatchKinds = [];
        _regionCatchTypes = [];
        _regionCaught = [];
        _regionCatchEntries = [];
        _regionTokens = [];
        _regionRethrows = [];
        _regionLocals = [];
        _regionFinallyOrder = [];
        _regionFilterOrder = [];
        _regionFinallys = [];
        _regionFilters = [];
        var aliases = ElementAliasLocals(graph);
        var filterRegions = ImmutableHashSet.CreateBuilder<ControlFlowRegion>();
        var regions = ImmutableStack<ControlFlowRegion>.Empty.Push(graph.Root);
        while (!regions.IsEmpty)
        {
            SpendRegion();
            regions = regions.Pop(out var region);
            if (region.Kind == ControlFlowRegionKind.Filter ||
                region.EnclosingRegion is { } enclosing && filterRegions.Contains(enclosing))
            { filterRegions.Add(region); }
            for (var ordinal = 0; ordinal < region.Locals.Length; ordinal++)
            {
                SpendRegion();
                if (!region.Locals[ordinal].IsConst && region.Locals[ordinal].RefKind == RefKind.None)
                { _regionLocals.Add(region.Locals[ordinal]); }
            }
            if (region.Kind is not (ControlFlowRegionKind.Root or ControlFlowRegionKind.LocalLifetime or
                    ControlFlowRegionKind.Try or ControlFlowRegionKind.TryAndCatch or ControlFlowRegionKind.Catch or
                    ControlFlowRegionKind.TryAndFinally or ControlFlowRegionKind.Finally or
                    ControlFlowRegionKind.FilterAndHandler or ControlFlowRegionKind.Filter))
            { throw new RegionIncompleteException(detail: "region kind " + region.Kind); }
            foreach (var local in region.Locals)
            {
                if ((local.IsImplicitlyDeclared || string.IsNullOrEmpty(local.Name)) && !IsSynchronizationLocal(graph, local))
                { throw new RegionIncompleteException(detail: "compiler local"); }
                if (local.RefKind != RefKind.None && !aliases.ContainsKey(local))
                { throw new RegionIncompleteException(detail: "ref local"); }
                if (!CSharpOperationSemantics.IsValueDomain(local.Type) &&
                    !CSharpOperationSemantics.IsJaggedPatternLocal(local) &&
                    !CSharpOperationSemantics.IsNestedVectorLocal(local) &&
                    !CSharpOperationSemantics.IsMixedArrayLocal(local) &&
                    !(local.Type.TypeKind == TypeKind.Dynamic && (local.RefKind == RefKind.None || aliases.ContainsKey(local))) &&
                    !(aliases.ContainsKey(local) && (CSharpOperationSemantics.IsNestedVector(local.Type) || CSharpOperationSemantics.IsMixedArrayType(local.Type))))
                { throw new RegionIncompleteException(detail: "local of " + CompilerIdentityBridge.CreateSymbolDisplay(local.Type.OriginalDefinition)); }
            }
            if (region.Kind == ControlFlowRegionKind.Catch)
            {
                var catchType = region.ExceptionType is { } declared ? _context.RuntimeType(declared) : null;
                if (graph.OriginalOperation.SemanticModel?.Compilation is not { } compilation ||
                    !CSharpOperationSemantics.TryCatchKinds(compilation, catchType, out var kinds))
                { throw new RegionIncompleteException(); }
                _regionCatchKinds.Add(region, kinds);
                _regionCatchTypes.Add(region, catchType);
                _regionCaught.Add(region, _context.Temporary(RegionInteger));
            }
            if (region.Kind == ControlFlowRegionKind.Finally)
            {
                var state = new RegionFinally(region, _context.Temporary(RegionInteger), RegionBlock("finally:dispatch"));
                _regionFinallys.Add(region, state);
                _regionFinallyOrder.Add(state);
            }
            if (region.Kind == ControlFlowRegionKind.Filter)
            {
                var parent = EnclosingRegionOfKind(region.EnclosingRegion, ControlFlowRegionKind.FilterAndHandler)
                    ?? throw new RegionIncompleteException();
                var caught = FindSingleNestedRegion(parent, ControlFlowRegionKind.Catch) ?? throw new RegionIncompleteException();
                var filter = new RegionFilter(region, caught, _context.Temporary(RegionInteger),
                    RegionBlock("filter:accepted"), RegionBlock("filter:rejected"));
                _regionFilters.Add(region, filter);
                _regionFilterOrder.Add(filter);
            }
            foreach (var child in region.NestedRegions.Reverse())
            { SpendRegion(); regions = regions.Push(child); }
        }
        foreach (var binding in _context.Inputs)
        {
            SpendRegion();
            _builder.Assign(entry, structural, binding.Current, _context.Factory.Variable(binding.Entry));
            _builder.Assign(entry, structural, binding.PreState, _context.Factory.Variable(binding.Entry));
        }
        EmitEntrySpecificationAssumptions(entry);
        EmitSynchronizedEntry(entry, graph.OriginalOperation);
        _builder.EnsureBlockCapacity(graph.Blocks.Length + 2);
        _blocks = new Dictionary<BasicBlock, IrBlockId>(graph.Blocks.Length);
        foreach (var block in graph.Blocks)
        {
            _blocks.Add(block, RegionBlock(CfgBlockName(block.Ordinal)));
            if (block.IsReachable && !filterRegions.Contains(block.EnclosingRegion))
            { _compilerElision.PlanCompilerElidedTerminator(block); }
        }
        _compilerElision.RestoreCompilerElidedReachability(filterRegions.ToImmutable());
        _regionExceptionalExit = RegionBlock("exceptional:exit");
        EmitRootExceptionalExit(_regionExceptionalExit, structural, graph.OriginalOperation);
        var leading = LeadingOperation(graph);
        _leadingAwaitedCall = _context.Target.IsAsync ? LeadingAwaitedCall(leading) : null;
        _leadingRefCall = LeadingBeforeFieldInitRefCall(leading);
        _straightlineStaticCalls = StraightlineStaticCalls(graph);
        _expressions = new(_context, _builder, _regionExceptionalExit)
        {
            ElementAliasLocals = aliases,
            Spend = SpendRegion,
            Calls = _calls,
            PrepareEmptyArray = _calls == null ? null : _calls.PrepareEmptyArray,
            SourceCall = InlineSourceCall,
            AwaitedSourceCall = InlineAwaitedSourceCall,
            SourceOperator = InlineSourceOperator,
            SourceConvertedOperator = InlineSourceConvertedOperator,
            TypeInitializationFree = type => _calls?.HasNoTypeInitialization(type) == true,
            UnknownStaticInitializer = type => _context.AdmitsStorageInitializer
                ? _calls?.TryTakeStorageInitializer(type) : _calls?.TryTakeUnknownInitializer(type),
            LeadingInitialization = _context.Target.IsAsync ? null : LeadingInitialization(leading),
            GuardedInitializations = GuardedInitializations(graph, leading),
            AdmitsArrayWidening = _calls?.UnknownInitializerCalls != false,
            RootBody = IsRootBody,
            InConstructionInitializer = InConstructionInitializer,
            InRootConstructionInitializer = InRootConstructionInitializer,
            SourceGetter = InlineSourceGetter,
            InitializedStatic = InitializedStaticValue,
            ImmutableStatic = HoldsImmutableStatic,
            SourceConstruction = InlineSourceConstruction,
            SourceCollectionConstruction = AdmitsSourceCollectionConstruction,
            SourceCollectionBuilder = AdmitsSourceCollectionBuilder,
            SourceSetter = InlineSourceSetter,
            FreshReceiver = freshReceiver,
            AllowObjectWidening = _calls?.MetadataRequiresEnabled == true,
            AllowOpaqueCalls = _preserveSourceCall == null && _calls?.OpaqueCalls == true,
            CompactIr = CompactIr,
            ShadowCallSkeleton = _preserveSourceCall != null,
            OpaqueEffects = _calls?.OpaqueEffects,
            MetadataCallee = _preserveSourceCall == null ? PrepareMetadataCallee : null,
            HasNoPreconditions = (method, caller) => _calls?.HasNoPreconditions(caller, method) == true,
            MetadataPreconditions = RecordMetadataCallPreconditions,
            OutArgumentStorage = ReferenceArguments,
            ReceiverAfterArguments = ReceiverAfterArguments,
            ApproximateElementReads = _calls?.ApproximateElementReads == true,
            PinElementReads = _calls?.PinElementReads == true,
            DelegateBinding = _calls == null ? null : _calls.CanBindDelegate,
            ExceptionTarget = (kind, site) => site.IsDefault ? throw new System.ArgumentOutOfRangeException(nameof(site)) : (EnclosingRegionFilter(_regionSource.EnclosingRegion) is { } filter
                ? filter.Rejected : RegionExceptionTarget(_regionSource.EnclosingRegion, Token(kind, site)))
        };
        _expressions.PlanCapturedHoles(graph);
        EmitClosureFrame(entry, graph.OriginalOperation);
        _regionSource = graph.Blocks[0];
        var continuation = LowerRootConstructionInitializers(entry, graph.OriginalOperation);
        continuation = InitializeVirtualArgumentCall(continuation) ?? continuation;
        _builder.Goto(continuation, structural, _blocks[graph.Blocks[0]]);
        _blocks[graph.Blocks[0]] = EmitAsyncEntry(_blocks[graph.Blocks[0]], graph.OriginalOperation);
        var localInitialization = _regionLocals.Count == 0 ? default : RegionLocalInitialization();
        foreach (var source in graph.Blocks)
        {
            SpendRegion();
            _regionSource = source;
            var block = _blocks[source];
            if (!source.IsReachable && !_compilerElision.IsRestored(source))
            { Return(block, structural, ImpossibleResult(source), unreachable: true); continue; }
            for (var ordinal = 0; ordinal < source.Operations.Length; ordinal++)
            {
                SpendRegion();
                if (localInitialization == (source, ordinal))
                { InitializeRegionLocals(block, structural); }
                block = Statement(source.Operations[ordinal], block);
                StopIfAbstained();
            }
            if (localInitialization == (source, source.Operations.Length))
            { InitializeRegionLocals(block, structural); }
            RegionTerminator(source, block, structural);
        }
        ResolveRegionRethrows();
        foreach (var filter in _regionFilterOrder)
        { FinishRegionFilter(filter, structural); }
        foreach (var state in _regionFinallyOrder)
        { FinishRegionFinally(state, structural); }
    }

    private void SpendRegionOrderBudget(IrProgram program)
    {
        _ = IrBlockOrder.TryCreateAcyclicOrder(program, _ =>
        {
            SpendRegion();
            return true;
        }, out _);
    }

    private static bool IsSynchronizationLocal(ControlFlowGraph graph, ILocalSymbol local)
    {
        graph = RepositoryParameterGuard.NotNull(graph, nameof(graph));
        return local.IsImplicitlyDeclared && local.Type.SpecialType == SpecialType.System_Boolean &&
            graph.Blocks.Any(block => block.Operations.Any(operation =>
                operation is null ? throw new System.ArgumentNullException(nameof(operation)) : ((operation is IExpressionStatementOperation statement ? statement.Operation : operation) is IInvocationOperation invocation &&
                invocation.IsImplicit && CSharpOperationSemantics.IsMonitorAttempt(invocation) && invocation.Arguments.Length == 2 &&
                invocation.Arguments[1].Value is ILocalReferenceOperation reference &&
                SymbolEqualityComparer.Default.Equals(reference.Local, local))));
    }

    private (BasicBlock? Block, int Operation) RegionLocalInitialization()
    {
        var source = _regionGraph.Blocks[0];
        var visited = ImmutableHashSet.CreateBuilder<BasicBlock>();
        while (visited.Add(source))
        {
            SpendRegion();
            for (var ordinal = 0; ordinal < source.Operations.Length; ordinal++)
            {
                SpendRegion();
                var operation = source.Operations[ordinal];
                var expression = operation is IExpressionStatementOperation statement ? statement.Operation : operation;
                if (!_context.IsSpecificationOperation(expression) && operation is not IEmptyOperation)
                { return (source, ordinal); }
            }
            if (source.BranchValue is { } elided && _context.IsSpecificationOperation(elided) &&
                source.ConditionKind != ControlFlowConditionKind.None)
            {
                var continuation = _compilerElision.RegionSpecificationContinuation(source).Continuation;
                source = source.FallThroughSuccessor?.Destination is { IsReachable: true } reachable ? reachable : continuation;
                continue;
            }
            var branch = source.FallThroughSuccessor;
            if (source.BranchValue is { } value && !_context.IsSpecificationOperation(value) ||
                branch?.Semantics != ControlFlowBranchSemantics.Regular || !branch.FinallyRegions.IsEmpty ||
                branch.Destination == null)
            { return (source, source.Operations.Length); }
            source = branch.Destination;
        }
        throw new RegionIncompleteException();
    }

    private void InitializeRegionLocals(IrBlockId block, OperationId structural)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        RepositoryParameterGuard.ThrowIfInvalid(structural.IsDefault, nameof(structural));
        foreach (var local in _regionLocals)
        {
            SpendRegion();
            var variable = _context.Variable(local);
            var type = _context.Factory.GetVariableInfo(variable).Type;
            IrTerm initial = CSharpOperationSemantics.DefaultValue(_context.Factory, type);
            _builder.Assign(block, structural, variable, initial);
        }
    }

    private FrontendProgramLoweringResult IncompleteRegion(OperationId structural,
        FrontendAbstention reason = FrontendAbstention.UnsupportedControlFlow, string? site = null)
    {
        RepositoryParameterGuard.ThrowIfInvalid(structural.IsDefault, nameof(structural));
        if (site != null)
        { structural = _context.Factory.CreateOperation(IrOperationSites.Incomplete(site)); }
        var closed = new IrProgramBuilder(_context.Factory);
        var start = closed.CreateBlock("incomplete:candidate");
        closed.SetEntry(start);
        closed.Return(start, structural);
        Abstain(new(structural, reason));
        return new(closed.Build(), FrontendSubsetClassification.Abstain(reason),
            _context.Variables, _context.Captures, _abstentions.ToImmutable(), _context.Origin)
        {
            ConstructionLimitExceeded = _constructionLimitExceeded || _regionWork.ConstructionLimitExceeded || _calls?.ConstructionLimitExceeded == true,
            IsShadowCallSkeleton = _preserveSourceCall != null
        };
    }

    private void RegionTerminator(BasicBlock source, IrBlockId block, OperationId structural)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        RepositoryParameterGuard.ThrowIfInvalid(structural.IsDefault, nameof(structural));
        var site = source.BranchValue == null ? structural : _context.Site(source.BranchValue);
        var branch = source.FallThroughSuccessor;
        if (EnclosingRegionFilter(source.EnclosingRegion) is { } filter)
        {
            RegionFilterTerminator(filter, source, block, site);
            return;
        }
        if (_compilerElision.IsSpecificationConditional(source))
        {
            var continuation = _compilerElision.RegionSpecificationContinuation(source).Continuation;
            var target = branch?.Destination is { IsReachable: true } reachable ? reachable : continuation;
            _builder.Goto(block, structural, _blocks[target]);
        }
        else if (_compilerElision.TryGetPlan(source, out var plan))
        {
            _builder.Goto(block, structural, _blocks[plan]);
        }
        else if (source.ConditionKind != ControlFlowConditionKind.None && source.BranchValue is { } condition &&
                 branch != null && source.ConditionalSuccessor is { } conditionalBranch)
        {
            var value = Condition(condition, block);
            var fall = RegionConditionalTarget(source, branch, site);
            var conditional = RegionConditionalTarget(source, conditionalBranch, site);
            var whenTrue = source.ConditionKind == ControlFlowConditionKind.WhenTrue;
            site = ResourceLoopSite(condition, site);
            _builder.Branch(value.Continuation, site, value.Value, whenTrue ? conditional : fall, whenTrue ? fall : conditional);
        }
        else if (branch?.Semantics == ControlFlowBranchSemantics.Return)
        {
            if (source.BranchValue is { } expression && _context.Result is { } result)
            {
                var value = Value(expression, block);
                _builder.Assign(value.Continuation, site, result, Bridge(value.Value, _context.Factory.GetVariableInfo(result).Type));
                block = value.Continuation;
            }
            else if (source.BranchValue is { } referenceExpression && _context.ProjectsReferenceAddress)
            {
                block = LowerReferenceReturn(referenceExpression, block);
            }
            if (branch.FinallyRegions.IsEmpty)
            { Return(block, site, _context.Result is { } returned ? _context.Factory.Variable(returned) : null); }
            else
            {
                var returned = RegionBlock("return:captured");
                Return(returned, site, _context.Result is { } resultValue ? _context.Factory.Variable(resultValue) : null);
                _builder.Goto(block, site, EnterRegionFinallyChain(branch.FinallyRegions, returned, site, null, preserveResult: true));
            }
        }
        else if (branch?.Semantics == ControlFlowBranchSemantics.Throw)
        {
            if (!CSharpOperationSemantics.IsNullThrow(source.BranchValue))
            { ExplicitThrow(source.BranchValue!, block, token => ((token.Site.IsDefault) ? throw new System.ArgumentException("Value must be initialized.", nameof(token)) : (RegionExceptionTarget(source.EnclosingRegion, token)))); }
            else
            {
                _builder.Throw(block, site, IrExceptionKind.NullReference,
                    RegionExceptionTarget(source.EnclosingRegion, Token(IrExceptionKind.NullReference, site)));
            }
        }
        else if (branch?.Semantics == ControlFlowBranchSemantics.Rethrow)
        {
            var caught = source.EnclosingRegion;
            while (caught != null && caught.Kind != ControlFlowRegionKind.Catch)
            {
                SpendRegion();
                caught = caught.EnclosingRegion;
            }
            if (caught == null)
            { throw new RegionIncompleteException(); }
            _regionRethrows.Add((block, source.EnclosingRegion, caught, site));
        }
        else if (branch?.Semantics == ControlFlowBranchSemantics.StructuredExceptionHandling)
        {
            var state = EnclosingRegionFinally(source.EnclosingRegion);
            _builder.Goto(block, site, state.Dispatch);
        }
        else if (source.Kind == BasicBlockKind.Exit)
        { Return(block, site, ImpossibleResult(source)); }
        else if (branch?.Destination != null)
        { _builder.Goto(block, site, RegionNormalTarget(branch, site)); }
        else
        { throw new RegionIncompleteException(); }
    }

    private IrTerm? ImpossibleResult(BasicBlock source)
    {
        return _context.Result is { } result && source.Predecessors.Any(predecessor =>
                predecessor.Semantics == ControlFlowBranchSemantics.Regular &&
                (predecessor.Source.IsReachable || _compilerElision.IsRestored(predecessor.Source)))
            ? CSharpOperationSemantics.DefaultValue(_context.Factory, _context.Factory.GetVariableInfo(result).Type)
            : null;
    }

    private IrBlockId RegionConditionalTarget(BasicBlock source, ControlFlowBranch branch, OperationId site)
    {
        RepositoryParameterGuard.ThrowIfInvalid(site.IsDefault, nameof(site));
        SpendRegion();
        if (branch.Semantics == ControlFlowBranchSemantics.Regular)
        { return RegionNormalTarget(branch, site); }
        if (branch.Semantics == ControlFlowBranchSemantics.StructuredExceptionHandling)
        { return EnclosingRegionFinally(source.EnclosingRegion).Dispatch; }
        if (branch.Semantics == ControlFlowBranchSemantics.Rethrow)
        {
            var caught = source.EnclosingRegion;
            while (caught != null && caught.Kind != ControlFlowRegionKind.Catch)
            { SpendRegion(); caught = caught.EnclosingRegion; }
            if (caught == null)
            { throw new RegionIncompleteException(); }
            var rethrown = RegionBlock("rethrow:conditional");
            _regionRethrows.Add((rethrown, source.EnclosingRegion, caught, site));
            return rethrown;
        }
        throw new RegionIncompleteException();
    }

    private IrBlockId RegionNormalTarget(ControlFlowBranch branch, OperationId site)
    {
        RepositoryParameterGuard.ThrowIfInvalid(site.IsDefault, nameof(site));
        SpendRegion();
        var target = _blocks[branch.Destination!];
        if (branch.FinallyRegions.IsEmpty)
        { return target; }
        return EnterRegionFinallyChain(branch.FinallyRegions, target, site, null,
            preserveResult: HasEnclosingRegionFinally(branch.Source.EnclosingRegion));
    }

    private IrBlockId RegionExceptionTarget(ControlFlowRegion source, RegionExceptionToken token)
    {
        RepositoryParameterGuard.RequireInitialized(token.Site.IsDefault, nameof(token), "Value must be initialized.");
        if (_regionFilters is { Count: > 0 } || _frame != null)
        { return RegionExceptionSearch(source, token); }
        var throughFinally = ImmutableArray.CreateBuilder<ControlFlowRegion>();
        var target = _regionExceptionalExit;
        for (var region = source; region != null && region != _regionGraph.Root; region = region.EnclosingRegion)
        {
            SpendRegion();
            if (region.Kind == ControlFlowRegionKind.Try && region.EnclosingRegion is { } parent)
            {
                if (parent.Kind == ControlFlowRegionKind.TryAndCatch)
                {
                    ControlFlowRegion? handler = null;
                    foreach (var candidate in parent.NestedRegions)
                    {
                        if (candidate.Kind != ControlFlowRegionKind.Catch)
                        { continue; }
                        var catches = Catches(candidate, token);
                        if (catches == null)
                        { return RegionExceptionSearch(source, token); }
                        if (catches == true)
                        { handler = candidate; break; }
                    }
                    if (handler != null)
                    {
                        target = RegionCatchEntry(handler, token);
                        break;
                    }
                }
                else if (parent.Kind == ControlFlowRegionKind.TryAndFinally)
                { throughFinally.Add(parent.NestedRegions.SingleOrDefault(child => child.Kind == ControlFlowRegionKind.Finally) ?? throw new RegionIncompleteException()); }
            }
        }
        return EnterRegionFinallyChain(throughFinally.ToImmutable(), target, token.Site, token,
            preserveResult: HasEnclosingRegionFinally(source));
    }

    private void ExplicitThrow(IOperation thrown, IrBlockId block, Func<RegionExceptionToken, IrBlockId> target)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        var compilation = _regionGraph.OriginalOperation.SemanticModel!.Compilation;
        thrown = CSharpOperationSemantics.ThrownOperand(thrown);
        if (CSharpOperationSemantics.ThrownType(compilation, thrown) is not { } type)
        { throw new RegionIncompleteException(); }
        var exact = thrown is IObjectCreationOperation;
        var value = Value(thrown, block);
        block = value.Continuation;
        var site = _context.ThrowSite(thrown, type, exact);
        (_explicitThrowTypes ??= [])[site] = (type, exact);
        if (!exact)
        {
            var isNull = _context.Factory.Binary(IrBinaryOperator.Equal, value.Value, _context.Factory.Null(value.Value.Type));
            var nullThrow = RegionBlock("throw:null");
            var thrownBlock = RegionBlock("throw:explicit");
            _builder.Branch(block, site, isNull, nullThrow, thrownBlock);
            _builder.Throw(nullThrow, site, IrExceptionKind.NullReference, target(Token(IrExceptionKind.NullReference, site)));
            block = thrownBlock;
        }
        _builder.Throw(block, site, IrExceptionKind.Explicit, target(Token(IrExceptionKind.Explicit, site)));
    }

    private bool? Catches(ControlFlowRegion handler, RegionExceptionToken token)
    {
        var kinds = _regionCatchKinds[handler];
        var caught = _regionCatchTypes[handler];
        if (caught is ITypeParameterSymbol typeParameter)
        {
            var compilation = _regionGraph.OriginalOperation.SemanticModel?.Compilation;
            var core = compilation?.GetSpecialType(SpecialType.System_Object).ContainingAssembly;
            var systemException = core == null ? null : core.GetTypeByMetadataName("System.Exception") ?? core.ResolveForwardedType("System.Exception");
            var bound = CSharpOperationSemantics.EffectiveExceptionConstraint(typeParameter, systemException);
            if (bound == null)
            { return null; }
            if (token.Kind == IrExceptionKind.Explicit && _explicitThrowTypes != null && _explicitThrowTypes.TryGetValue(token.Site, out var explicitGenericThrow))
            {
                var thrown = explicitGenericThrow.Type;
                var derives = CompilerIdentityBridge.DerivesAtRuntime(thrown, bound);
                if (derives == false &&
                    CompilerIdentityBridge.IsClosedReferenceType(thrown, _cancellationToken) &&
                    CompilerIdentityBridge.IsClosedReferenceType(bound, _cancellationToken) &&
                    (explicitGenericThrow.Exact || CompilerIdentityBridge.DerivesAtRuntime(bound, thrown) == false))
                { return false; }
                return null;
            }
            if (token.Kind is IrExceptionKind.Unknown or IrExceptionKind.Explicit)
            { return null; }
            return kinds.Contains(token.Kind) ? null : false;
        }
        if (token.Kind == IrExceptionKind.Explicit && _explicitThrowTypes != null && _explicitThrowTypes.TryGetValue(token.Site, out var explicitThrow))
        {
            var thrown = explicitThrow.Type;
            if (caught == null || caught.SpecialType == SpecialType.System_Object)
            { return true; }
            var derives = CompilerIdentityBridge.DerivesAtRuntime(thrown, caught);
            if (derives == true)
            { return true; }
            if (derives == null || !CompilerIdentityBridge.IsClosedReferenceType(thrown, _cancellationToken) ||
                !CompilerIdentityBridge.IsClosedReferenceType(caught, _cancellationToken))
            { return null; }
            if (!explicitThrow.Exact && CompilerIdentityBridge.DerivesAtRuntime(caught, thrown) != false)
            { return null; }
            return false;
        }
        if (token.Kind is IrExceptionKind.Unknown or IrExceptionKind.Explicit && !kinds.Contains(IrExceptionKind.Unknown))
        { return null; }
        return kinds.Contains(token.Kind);
    }

    private ControlFlowRegion? EnclosingRegionOfKind(ControlFlowRegion? region, ControlFlowRegionKind kind)
    {
        for (; region != null; region = region.EnclosingRegion)
        {
            SpendRegion();
            if (region.Kind == kind)
            { return region; }
            if (region.Kind != ControlFlowRegionKind.LocalLifetime)
            { return null; }
        }
        return null;
    }

    private ControlFlowRegion? FindSingleNestedRegion(ControlFlowRegion parent, ControlFlowRegionKind kind)
    {
        ControlFlowRegion? found = null;
        var pending = ImmutableStack<ControlFlowRegion>.Empty;
        foreach (var child in parent.NestedRegions)
        { pending = pending.Push(child); }
        while (!pending.IsEmpty)
        {
            SpendRegion();
            pending = pending.Pop(out var current);
            if (current.Kind == kind)
            {
                if (found != null)
                { return null; }
                found = current;
            }
            else if (current.Kind == ControlFlowRegionKind.LocalLifetime)
            {
                foreach (var child in current.NestedRegions)
                { pending = pending.Push(child); }
            }
        }
        return found;
    }

    private IrBlockId RegionCatchEntry(ControlFlowRegion caught, RegionExceptionToken token)
    {
        RepositoryParameterGuard.RequireInitialized(token.Site.IsDefault, nameof(token), "Value must be initialized.");
        SpendRegion();
        var key = (caught, token.Ordinal);
        if (_regionCatchEntries.TryGetValue(key, out var entry))
        { return entry; }
        entry = RegionBlock("catch:entry");
        _builder.Assign(entry, token.Site, _regionCaught[caught], _context.Factory.Integer(RegionInteger, token.Ordinal));
        _builder.Goto(entry, token.Site, _blocks[_regionGraph.Blocks[caught.FirstBlockOrdinal]]);
        _regionCatchEntries.Add(key, entry);
        return entry;
    }

    private IrBlockId EnterRegionFinally(RegionFinally state, IrBlockId target, OperationId site, RegionExceptionToken? exception, bool preserveResult = false)
    {
        RepositoryParameterGuard.ThrowIfInvalid(site.IsDefault, nameof(site));
        RepositoryParameterGuard.ThrowIfInvalid(target.IsDefault, nameof(target));
        SpendRegion();
        var key = (target, site, exception?.Kind, preserveResult);
        if (state.Entries.TryGetValue(key, out var entry))
        { return entry; }
        entry = RegionBlock("finally:entry");
        if (!preserveResult && _context.Result is { } result)
        {
            var type = _context.Factory.GetVariableInfo(result).Type;
            IrTerm filler = CSharpOperationSemantics.DefaultValue(_context.Factory, type);
            _builder.Assign(entry, site, result, filler);
        }
        _builder.Assign(entry, site, state.Selector, _context.Factory.Integer(RegionInteger, state.Transfers.Count));
        _builder.Goto(entry, site, _blocks[_regionGraph.Blocks[state.Region.FirstBlockOrdinal]]);
        state.Entries.Add(key, entry);
        state.Transfers.Add((entry, target, site, exception));
        return entry;
    }

    private void ResolveRegionRethrows()
    {
        var tokens = _regionTokens.Values.OrderBy(token => token.Ordinal).ToImmutableArray();
        foreach (var token in tokens)
        {
            SpendRegion();
        }
        foreach (var request in _regionRethrows)
        {
            SpendRegion();
            var block = request.Block;
            var selected = ImmutableArray.CreateBuilder<RegionExceptionToken>();
            foreach (var token in tokens)
            {
                SpendRegion();
                if (Catches(request.Catch, token) != false)
                {
                    selected.Add(token);
                }
            }
            for (var index = 0; index < selected.Count; index++)
            {
                SpendRegion();
                var token = selected[index];
                var thrown = RegionBlock("rethrow:original");
                _builder.Throw(thrown, token.Site, token.Kind, RegionExceptionTarget(request.Source, token));
                if (index == selected.Count - 1)
                { _builder.Goto(block, request.Site, thrown); }
                else
                {
                    var next = RegionBlock("rethrow:dispatch");
                    var match = _context.Factory.Binary(IrBinaryOperator.Equal, _context.Factory.Variable(_regionCaught[request.Catch]),
                        _context.Factory.Integer(RegionInteger, token.Ordinal));
                    _builder.Branch(block, request.Site, match, thrown, next);
                    block = next;
                }
            }
            if (selected.Count == 0)
            { Return(block, request.Site); }
        }
    }

    private void FinishRegionFinally(RegionFinally state, OperationId structural)
    {
        RepositoryParameterGuard.ThrowIfInvalid(structural.IsDefault, nameof(structural));
        var block = state.Dispatch;
        for (var index = 0; index < state.Transfers.Count; index++)
        {
            SpendRegion();
            var transfer = state.Transfers[index];
            var continued = RegionBlock("finally:continue");
            if (transfer.Exception is { } exception)
            {
                _builder.Throw(continued, exception.Site, exception.Kind, transfer.Target);
            }
            else
            { _builder.Goto(continued, transfer.Site, transfer.Target); }
            if (index == state.Transfers.Count - 1)
            { _builder.Goto(block, structural, continued); }
            else
            {
                var next = RegionBlock("finally:dispatch");
                var match = _context.Factory.Binary(IrBinaryOperator.Equal, _context.Factory.Variable(state.Selector),
                    _context.Factory.Integer(RegionInteger, index));
                _builder.Branch(block, structural, match, continued, next);
                block = next;
            }
        }
        if (state.Transfers.Count == 0)
        { Return(block, structural); }
    }

    private RegionExceptionToken Token(IrExceptionKind kind, OperationId site)
    {
        RepositoryParameterGuard.ThrowIfInvalid(site.IsDefault, nameof(site));
        SpendRegion();
        var key = (kind, site);
        if (!_regionTokens.TryGetValue(key, out var token))
        {
            token = new(kind, site, _regionTokens.Count);
            _regionTokens.Add(key, token);
        }
        return token;
    }
    private IrTypeId RegionInteger => _context.Factory.GetOrCreateIntegerType(32, true);

    private IrBlockId EnterRegionFinallyChain(ImmutableArray<ControlFlowRegion> regions, IrBlockId target,
        OperationId site, RegionExceptionToken? exception, bool preserveResult = false)
    {
        RepositoryParameterGuard.ThrowIfMissing(regions.IsDefault, nameof(regions));
        RepositoryParameterGuard.ThrowIfInvalid(site.IsDefault, nameof(site));
        RepositoryParameterGuard.ThrowIfInvalid(target.IsDefault, nameof(target));
        for (var ordinal = regions.Length - 1; ordinal >= 0; ordinal--)
        {
            SpendRegion();
            target = EnterRegionFinally(_regionFinallys[regions[ordinal]], target, site, exception, preserveResult);
        }
        return target;
    }

    private RegionFinally EnclosingRegionFinally(ControlFlowRegion source)
    {
        for (var region = source; ; region = region.EnclosingRegion!)
        {
            SpendRegion();
            if (_regionFinallys.TryGetValue(region, out var state))
            { return state; }
        }
    }

    private bool HasEnclosingRegionFinally(ControlFlowRegion source)
    {
        source = RepositoryParameterGuard.NotNull(source, nameof(source));
        for (var region = source; region != null; region = region.EnclosingRegion)
        {
            SpendRegion();
            if (_regionFinallys.ContainsKey(region))
            { return true; }
        }
        return false;
    }
    private IrBlockId RegionBlock(string name)
    {
        SpendRegion();
        return _builder.CreateBlock(name);
    }
    private void SpendRegion()
    {
        _regionWork.Spend();
    }
    private bool Inside(ControlFlowRegion candidate, ControlFlowRegion expected)
    {
        for (var region = candidate; region != null; region = region.EnclosingRegion)
        {
            SpendRegion();
            if (region == expected)
            { return true; }
        }
        return false;
    }
}
