using System.Collections.Immutable;

namespace SharpProof.Frontend;

internal sealed partial class RoslynTotalExpressionLowerer
{
    // `(a, b) = value` and `var (a, b) = value` where `value` is a framework
    // tuple. C# evaluates the entire right side before storing into locals or
    // owned by-value parameters, from left to right. A discard stores nothing.
    private TotalBodyValue? Deconstruction(IDeconstructionAssignmentOperation operation, IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        var targets = CSharpOperationSemantics.FrameworkDeconstruction(operation);
        if (targets.IsDefault || targets.Any(target => target is not (IDiscardOperation or IArrayElementReferenceOperation or IFieldReferenceOperation or IPropertyReferenceOperation) && !TryStorage(target, out _)))
        { return targets.IsDefault ? DeconstructCall(operation, block, depth) : null; }
        var hasParameters = targets.Any(static target => target is IParameterReferenceOperation);
        if (hasParameters)
        {
            var captures = _context.OwnerCapturedStorage(Spend, Calls);
            if (captures.IsDefault || targets.Any(target => target is IParameterReferenceOperation parameter &&
                captures.Contains(parameter.Parameter, SymbolEqualityComparer.Default)))
            { return null; }
        }
        if (targets.Any(static target => target is IFieldReferenceOperation or IPropertyReferenceOperation))
        {
            if (RootBody?.Invoke() != true || operation.Parent is not IExpressionStatementOperation ||
                targets.Any(target => target is IArrayElementReferenceOperation ||
                    target is IFieldReferenceOperation or IPropertyReferenceOperation &&
                    (TupleTargetField(target) is not { } field ||
                        !CSharpOperationSemantics.IsSupportedFieldWrite(BoundField(field), _context.Target.ContainingAssembly, simpleAssignment: true))))
            { return null; }
            if (CSharpOperationSemantics.FrameworkTupleLiteral(operation.Value) is { } literal)
            { return LowerTupleLiteral(literal, block, depth + 1, targets, discardResult: true); }
            var source = LowerBodyValue(operation.Value, block, depth + 1);
            if (source.Classification.IsExact)
            { StoreUnknownElements(targets, source.Continuation, byCall: false); }
            return source;
        }
        if (targets.Any(static target => target is IArrayElementReferenceOperation))
        {
            if (RootBody?.Invoke() != true || operation.Parent is not IExpressionStatementOperation ||
                hasParameters ||
                targets.All(static target => target is IArrayElementReferenceOperation) &&
                    targets.Any(static target => target is IArrayElementReferenceOperation { ArrayReference: ILocalReferenceOperation }))
            { return null; }
            return ArrayDeconstruction(operation, targets, block, depth);
        }
        if (hasParameters && CSharpOperationSemantics.FrameworkTupleLiteral(operation.Value) is { } tuple)
        { return LowerTupleLiteral(tuple, block, depth + 1, targets, operation.Parent is IExpressionStatementOperation); }
        var lowered = LowerBodyValue(operation.Value, block, depth + 1);
        if (!lowered.Classification.IsExact)
        { return Approximate(operation, lowered.Continuation, lowered.Classification.Abstention); }
        block = lowered.Continuation;
        StoreUnknownElements(targets, block, byCall: false);
        return new(lowered.Value, block, FrontendSubsetClassification.Exact);
    }

    // Capture all target locations before the right side. The array stores
    // themselves check null and bounds after the right side.
    private TotalBodyValue ArrayDeconstruction(IDeconstructionAssignmentOperation operation,
        ImmutableArray<IOperation> targets, IrBlockId block, int depth)
    {
        foreach (var target in targets)
        {
            if (target is not IArrayElementReferenceOperation element)
            { continue; }
            var location = PinArrayElementTarget(element, block);
            if (!location.Classification.IsExact)
            { return Approximate(operation, location.Continuation, location.Classification.Abstention); }
            block = location.Continuation;
        }
        if (CSharpOperationSemantics.FrameworkTupleLiteral(operation.Value) is { } tuple)
        { return LowerTupleLiteral(tuple, block, depth + 1, targets, discardResult: true); }

        // A computed tuple has no modeled components. Evaluate it once, then
        // assign unknown values of the declared types from left to right.
        var result = LowerBodyValue(operation.Value, block, depth + 1);
        for (var index = 0; index < targets.Length && result.Classification.IsExact; index++)
        {
            var target = targets[index];
            block = result.Continuation;
            if (target is IArrayElementReferenceOperation element)
            {
                var value = UnknownTupleElement(element, block);
                result = ElementAccess(element, element, block, depth + 1, tupleElement: (element, value));
            }
            else if (TryStorage(target, out var storage))
            { StoreLocal(target, target, storage, new(UnknownTupleElement(target, block), block, FrontendSubsetClassification.Exact)); }
        }
        return result;
    }

    // Roslyn includes the element conversions. Keep their effects and faults
    // in source order, pinning each value before the next element can change it.
    // The tuple itself is opaque even when its components are available here.
    private TotalBodyValue LowerTupleLiteral(ITupleOperation tuple, IrBlockId block, int depth,
        ImmutableArray<IOperation> targets = default, bool discardResult = false)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        var values = targets.IsDefault ? null : new IrTerm[targets.Length];
        for (var i = 0; i < tuple.Elements.Length; i++)
        {
            var component = tuple.Elements[i];
            var lowered = LowerBodyValue(component, block, depth + 1);
            if (!lowered.Classification.IsExact)
            { return Approximate(tuple, lowered.Continuation, lowered.Classification.Abstention); }
            block = lowered.Continuation;
            if (values != null && targets[i] is not IDiscardOperation)
            { values[i] = Pin(component, lowered).Value; }
        }
        if (values != null)
        {
            for (var i = 0; i < targets.Length; i++)
            {
                if (targets[i] is IArrayElementReferenceOperation element)
                {
                    var store = ElementAccess(element, element, block, depth + 1, tupleElement: (tuple.Elements[i], values[i]));
                    // Array targets occur only in standalone statements. The
                    // final store completes the statement and its value is unused.
                    if (!store.Classification.IsExact || i == targets.Length - 1)
                    { return store; }
                    block = store.Continuation;
                }
                else if (TupleTargetField(targets[i]) is { } field)
                { Store(block, _context.Site(targets[i]), IrWriteRegion.Field, field, _context.ReceiverValue(), values[i]); }
                else if (TryStorage(targets[i], out var storage))
                { StoreLocal(targets[i], targets[i], storage, new(values[i], block, FrontendSubsetClassification.Exact)); }
            }
        }
        if (discardResult)
        { return new(_factory.Boolean(false), block, FrontendSubsetClassification.Exact); }
        var value = _context.Temporary(_context.Type(tuple.Type));
        _builder!.Havoc(block, _context.Site(tuple), IrHavocKind.Variables, IrHavocOrigin.Approximation, value);
        return new(_factory.Variable(value), block, FrontendSubsetClassification.Exact);
    }

    private IFieldSymbol? TupleTargetField(IOperation target)
    {
        return target switch
        {
            IFieldReferenceOperation field when IsImplicitThis(field.Instance) => field.Field,
            IPropertyReferenceOperation property when IsImplicitThis(property.Instance) => CSharpOperationSemantics.SetterField(property.Property),
            _ => null
        };
    }

    // Each target of a computed tuple takes an unknown value of its type.
    private void StoreUnknownElements(ImmutableArray<IOperation> targets, IrBlockId block, bool byCall)
    {
        foreach (var target in targets)
        {
            if (TupleTargetField(target) is { } field)
            {
                Store(block, _context.Site(target), IrWriteRegion.Field, field, _context.ReceiverValue(), UnknownTupleElement(target, block));
                continue;
            }
            if (!TryStorage(target, out var storage))
            { continue; }
            StoreLocal(target, target, storage, new(UnknownTupleElement(target, block), block, FrontendSubsetClassification.Exact));
            // A handler's filter forgets what a call has written, as for an out argument.
            if (byCall)
            { _builder!.CallWritten.Add(storage); }
        }
    }

    private IrVariableTerm UnknownTupleElement(IOperation target, IrBlockId block)
    {
        var element = _context.Temporary(_context.Type(target.Type));
        _builder!.Havoc(block, _context.Site(target), IrHavocKind.Variables, IrHavocOrigin.Approximation, element);
        return _factory.Variable(element);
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
