using System.Collections.Immutable;

namespace SharpProof.Frontend;

internal sealed partial class RoslynTotalExpressionLowerer
{
    // `(a, b) = value` and `var (a, b) = value` where `value` is a framework
    // tuple and each target is a local or a discard. C# evaluates `value`, then
    // stores each element into its target from left to right. The tuple is a
    // struct the heap model does not hold, so what an element holds is unknown,
    // as a read of a field of one is: each local takes an unknown value of its
    // type. A discard stores nothing. The value of the whole is the tuple.
    // Null when a target has no storage the lowering can write, so that the
    // operation is refused as before.
    private TotalBodyValue? Deconstruction(IDeconstructionAssignmentOperation operation, IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        var targets = CSharpOperationSemantics.FrameworkDeconstruction(operation);
        if (targets.IsDefault)
        { return DeconstructCall(operation, block, depth); }
        if (targets.Any(target => target is ILocalReferenceOperation local && !TryStorage(local, out _)))
        { return null; }
        var lowered = LowerBodyValue(operation.Value, block, depth + 1);
        if (!lowered.Classification.IsExact)
        { return Approximate(operation, lowered.Continuation, lowered.Classification.Abstention); }
        block = lowered.Continuation;
        StoreUnknownElements(targets, block, byCall: false);
        return new(lowered.Value, block, FrontendSubsetClassification.Exact);
    }

    // Each local target, from left to right, takes an unknown value of its type.
    private void StoreUnknownElements(ImmutableArray<IOperation> targets, IrBlockId block, bool byCall)
    {
        foreach (var target in targets)
        {
            if (target is not ILocalReferenceOperation local || !TryStorage(local, out var storage))
            { continue; }
            var element = _context.Temporary(_context.Type(local.Type));
            _builder!.Havoc(block, _context.Site(local), IrHavocKind.Variables, IrHavocOrigin.Approximation, element);
            StoreLocal(local, local, storage, new(_factory.Variable(element), block, FrontendSubsetClassification.Exact));
            // A handler's filter forgets what a call has written, as for an out argument.
            if (byCall)
            { _builder.CallWritten.Add(storage); }
        }
    }

    // The store of `right` to a local or an owned parameter, and to the field of
    // the root closure's frame that holds a captured local.
    private void StoreLocal(IOperation site, IOperation targetOperation, IrVarId target, TotalBodyValue right)
    {
        var mutation = _builder!.Assign(right.Continuation, _context.Site(site), target, _context.BridgeValue(right.Value, _factory.GetVariableInfo(target).Type));
        _builder.Write(right.Continuation, mutation.Operation, IrWriteRegion.Local);
        if (targetOperation is ILocalReferenceOperation local && RootClosure is { } closure && RootClosureFrame is { } frame)
        {
            var slot = closure.Captures.IndexOf(local.Local, 0, closure.Captures.Length, SymbolEqualityComparer.Default);
            if (slot >= 0)
            {
                var field = RootClosureFields[slot];
                var value = _context.BridgeValue(right.Value, _factory.GetMemberInfo(field).ReturnType);
                _builder.FieldStore(right.Continuation, _context.FreshWriteSite(site), IrWriteRegion.Field,
                    _factory.Cast(_factory.ObjectType, frame), field, value);
            }
        }
    }
}
