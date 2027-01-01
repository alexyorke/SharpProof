namespace SharpProof.Frontend;

internal sealed partial class RoslynTotalProgramLowerer
{
    private sealed class RegionFilter(ControlFlowRegion region, ControlFlowRegion caught,
        IrVarId selector, IrBlockId accepted, IrBlockId rejected)
    {
        internal ControlFlowRegion Region { get; } = (region ?? throw new System.ArgumentNullException(nameof(region)));
        internal ControlFlowRegion Catch { get; } = (caught ?? throw new System.ArgumentNullException(nameof(caught)));
        internal IrVarId Selector { get; } = (selector.IsDefault ? throw new System.ArgumentOutOfRangeException(nameof(selector)) : selector);
        internal IrBlockId Accepted { get; } = (accepted.IsDefault ? throw new System.ArgumentOutOfRangeException(nameof(accepted)) : accepted);
        internal IrBlockId Rejected { get; } = (rejected.IsDefault ? throw new System.ArgumentOutOfRangeException(nameof(rejected)) : rejected);
        internal ImmutableArray<(IrBlockId Accepted, IrBlockId Rejected, OperationId Site)>.Builder Transfers { get; } = ImmutableArray.CreateBuilder<(IrBlockId Accepted, IrBlockId Rejected, OperationId Site)>();
    }

    private Dictionary<ControlFlowRegion, RegionFilter>? _regionFilters;
    private List<(IrExceptionKind Kind, OperationId Site, IrBlockId Entry, IrBlockId Cleanup, IrBlockId Resume)>? _deferredSearches;
    private Dictionary<IrBlockId, OperationId>? _deferredInvalidations;

    // The caller must evaluate its filters before the callee unwinds. Keep
    // the entry and resumption points distinct only when cleanup is needed.
    private IrBlockId DeferSearch(IrExceptionKind kind, OperationId site, Func<IrBlockId, IrBlockId>? unwind = null)
    {
        var resume = RegionBlock("exception:resume");
        var cleanup = unwind?.Invoke(resume) ?? resume;
        var entry = cleanup == resume ? resume : RegionBlock("exception:search");
        _builder.ExceptionalExit(resume, site);
        if (entry != resume)
        { _builder.Goto(entry, site, cleanup); }
        (_deferredSearches ??= []).Add((kind, site, entry, cleanup, resume));
        return entry;
    }

    private RegionFilter? EnclosingRegionFilter(ControlFlowRegion source)
    {
        for (var region = source; region != null; region = region.EnclosingRegion)
        {
            SpendRegion();
            if (_regionFilters != null && _regionFilters.TryGetValue(region, out var filter))
            { return filter; }
        }
        return null;
    }

    private void RegionFilterTerminator(RegionFilter filter, BasicBlock source, IrBlockId block, OperationId site)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        RepositoryParameterGuard.ThrowIfInvalid(site.IsDefault, nameof(site));
        if (source.FallThroughSuccessor?.Semantics == ControlFlowBranchSemantics.Throw)
        {
            if (source.BranchValue != null && CSharpOperationSemantics.IsNullThrow(source.BranchValue))
            { _builder.Throw(block, site, IrExceptionKind.NullReference, filter.Rejected); }
            else
            { ExplicitThrow(source.BranchValue!, block, _ => filter.Rejected); }
            return;
        }
        var resolver = new RegionFilterEdgeResolver(this, filter.Region, filter.Catch,
            filter.Accepted, filter.Rejected, _blocks.ToImmutableDictionary());
        var fall = resolver.Resolve(source.FallThroughSuccessor);
        if (source.ConditionKind != ControlFlowConditionKind.None && source.BranchValue is { } condition)
        {
            var value = Condition(condition, block);
            var conditional = resolver.Resolve(source.ConditionalSuccessor);
            var whenTrue = source.ConditionKind == ControlFlowConditionKind.WhenTrue;
            _builder.Branch(value.Continuation, site, value.Value, whenTrue ? conditional : fall, whenTrue ? fall : conditional);
        }
        else
        { _builder.Goto(block, site, fall); }
    }

    private IrBlockId RegionExceptionSearch(ControlFlowRegion source, RegionExceptionToken token,
        Func<IrBlockId, IrBlockId>? innerUnwind = null)
    {
        RepositoryParameterGuard.RequireInitialized(token.Site.IsDefault, nameof(token), "Value must be initialized.");

        source = RepositoryParameterGuard.NotNull(source, nameof(source));
        var unwind = ImmutableArray.CreateBuilder<ControlFlowRegion>();
        var candidates = ImmutableArray.CreateBuilder<(ControlFlowRegion Catch, RegionFilter? Filter, ImmutableArray<ControlFlowRegion> Unwind, bool Uncertain)>();
        var preserveResult = HasEnclosingRegionFinally(source);
        var complete = false;
        for (var region = source; region != null && region != _regionGraph.Root && !complete; region = region.EnclosingRegion)
        {
            SpendRegion();
            if (region.Kind != ControlFlowRegionKind.Try || region.EnclosingRegion is not { } parent)
            { continue; }
            if (parent.Kind == ControlFlowRegionKind.TryAndFinally)
            {
                unwind.Add(parent.NestedRegions.Single(child => child.Kind == ControlFlowRegionKind.Finally));
                continue;
            }
            if (parent.Kind != ControlFlowRegionKind.TryAndCatch)
            { continue; }
            foreach (var handler in parent.NestedRegions)
            {
                SpendRegion();
                var caught = handler.Kind == ControlFlowRegionKind.FilterAndHandler
                    ? FindSingleNestedRegion(handler, ControlFlowRegionKind.Catch) ?? throw new RegionIncompleteException() : handler;
                var catches = caught.Kind == ControlFlowRegionKind.Catch ? Catches(caught, token) : false;
                if (catches == false)
                { continue; }
                RegionFilter? filter = handler.Kind == ControlFlowRegionKind.FilterAndHandler
                    ? _regionFilters![FindSingleNestedRegion(handler, ControlFlowRegionKind.Filter) ?? throw new RegionIncompleteException()] : null;
                foreach (var _ in unwind)
                { SpendRegion(); }
                candidates.Add((caught, filter, unwind.ToImmutable(), catches == null));
                if (filter == null && catches == true)
                { complete = true; break; }
            }
        }

        foreach (var _ in unwind)
        { SpendRegion(); }
        var escapingUnwind = unwind.ToImmutable();
        var next = complete ? default : _externalFilterSearch
            ? DeferSearch(token.Kind, token.Site, target => Unwind(escapingUnwind, target))
            : Resume(Unwind(escapingUnwind, _regionExceptionalExit));
        for (var ordinal = candidates.Count - 1; ordinal >= 0; ordinal--)
        {
            SpendRegion();
            var candidate = candidates[ordinal];
            var selected = Resume(Unwind(candidate.Unwind, RegionCatchEntry(candidate.Catch, token)));
            var matched = selected;
            if (candidate.Filter is { } filter)
            {
                matched = RegionBlock("filter:entry");
                _builder.Assign(matched, token.Site, filter.Selector, _context.Factory.Integer(RegionInteger, filter.Transfers.Count));
                _builder.Goto(matched, token.Site, _blocks[_regionGraph.Blocks[filter.Region.FirstBlockOrdinal]]);
                filter.Transfers.Add((selected, next, token.Site));
            }
            if (!candidate.Uncertain)
            { next = matched; continue; }
            var choice = RegionBlock("catch:uncertain");
            var chosen = _context.Temporary(_context.Factory.BooleanType);
            _builder.Havoc(choice, token.Site, IrHavocKind.Variables, IrHavocOrigin.Approximation, chosen);
            _builder.Branch(choice, token.Site, _context.Factory.Variable(chosen), matched, next);
            next = choice;
        }
        return next;

        IrBlockId Unwind(ImmutableArray<ControlFlowRegion> prefix, IrBlockId target)
        {
            RepositoryParameterGuard.ThrowIfInvalid(target.IsDefault, nameof(target));
            RepositoryParameterGuard.ThrowIfMissing(prefix.IsDefault, nameof(prefix));
            target = EnterRegionFinallyChain(prefix, target, token.Site, token, preserveResult);
            return innerUnwind == null ? target : innerUnwind(target);
        }

        IrBlockId Resume(IrBlockId target)
        {
            RepositoryParameterGuard.ThrowIfInvalid(target.IsDefault, nameof(target));
            var resumed = RegionBlock("exception:searched");
            _builder.Throw(resumed, token.Site, token.Kind, target);
            return resumed;
        }
    }

    private void ForgetAfterSearch(IrBlockId block, OperationId structural, bool calleeHasCall = false)
    {
        // Invalidation depends on the containing frame's calls and exposed cells.
        if (_externalFilterSearch)
        { (_deferredInvalidations ??= [])[block] = structural; return; }
        if (!_builder.HasCall && !calleeHasCall)
        { return; }
        _builder.Havoc(block, structural, IrHavocKind.Memory, IrHavocOrigin.Approximation);
        foreach (var target in _builder.CallWritten.OrderBy(static variable => variable.Value))
        {
            SpendRegion();
            var stored = _context.Temporary(_context.Factory.GetVariableInfo(target).Type);
            _builder.Havoc(block, structural, IrHavocKind.Variables, IrHavocOrigin.Approximation, stored);
            var written = _builder.Assign(block, structural, target, _context.Factory.Variable(stored));
            _builder.Write(block, written.Operation, IrWriteRegion.Local);
        }
    }

    private void FinishRegionFilter(RegionFilter filter, OperationId structural)
    {
        RepositoryParameterGuard.ThrowIfInvalid(structural.IsDefault, nameof(structural));
        Dispatch(filter.Accepted, true);
        Dispatch(filter.Rejected, false);

        void Dispatch(IrBlockId block, bool accepted)
        {
            RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
            ForgetAfterSearch(block, structural);
            DispatchTransfers(block, filter.Selector, filter.Transfers.Count, structural, "filter:dispatch", ordinal =>
            {
                var transfer = filter.Transfers[ordinal];
                return (accepted ? transfer.Accepted : transfer.Rejected, transfer.Site);
            });
        }
    }

    private void DispatchTransfers(IrBlockId block, IrVarId selector, int count, OperationId structural, string name,
        Func<int, (IrBlockId Target, OperationId Site)> transfer)
    {
        for (var ordinal = 0; ordinal < count; ordinal++)
        {
            SpendRegion();
            var (target, site) = transfer(ordinal);
            if (ordinal == count - 1)
            { _builder.Goto(block, site, target); return; }
            var next = RegionBlock(name);
            var match = _context.Factory.Binary(IrBinaryOperator.Equal, _context.Factory.Variable(selector),
                _context.Factory.Integer(RegionInteger, ordinal));
            _builder.Branch(block, site, match, target, next);
            block = next;
        }
        Return(block, structural);
    }
}
