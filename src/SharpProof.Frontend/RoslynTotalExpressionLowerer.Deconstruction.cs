using System.Collections.Immutable;

namespace SharpProof.Frontend;

internal sealed partial class RoslynTotalExpressionLowerer
{
    private TotalBodyValue? Deconstruction(IDeconstructionAssignmentOperation operation, IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        var targets = CSharpOperationSemantics.FrameworkDeconstruction(operation);
        if (targets.IsDefault)
        {
            if (operation.Value.Type is not { IsTupleType: true } tupleType)
            { return DeconstructCall(operation, block, depth); }
            // A foreach deconstruction declares fresh locals. General assignments can
            // have aliasing, conversion and write-order effects that need separate handling.
            if (operation.Syntax.Parent is not Microsoft.CodeAnalysis.CSharp.Syntax.ForEachVariableStatementSyntax)
            { return null; }
            var locals = ImmutableArray.CreateBuilder<IOperation>();
            if (!TryCollectLocalTupleTargets(operation.Target, tupleType, locals, depth))
            { return null; }
            targets = locals.ToImmutable();
        }
        if (targets.Any(target => target is not (IDiscardOperation or IArrayElementReferenceOperation or IFieldReferenceOperation or IPropertyReferenceOperation) && !TryStorage(target, out _)))
        { return null; }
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
                    target is IFieldReferenceOperation or IPropertyReferenceOperation && !CanStoreTupleField(target)))
            { return null; }
            if (CSharpOperationSemantics.TupleLiteral(operation.Value) is { } literal)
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
        if (hasParameters && CSharpOperationSemantics.TupleLiteral(operation.Value) is { } tuple)
        { return LowerTupleLiteral(tuple, block, depth + 1, targets, operation.Parent is IExpressionStatementOperation); }
        var lowered = LowerBodyValue(operation.Value, block, depth + 1);
        if (!lowered.Classification.IsExact)
        { return Approximate(operation, lowered.Continuation, lowered.Classification.Abstention); }
        block = lowered.Continuation;
        StoreUnknownElements(targets, block, byCall: false);
        return new(lowered.Value, block, FrontendSubsetClassification.Exact);
    }

    private TotalBodyValue ArrayDeconstruction(IDeconstructionAssignmentOperation operation,
        ImmutableArray<IOperation> targets, IrBlockId block, int depth)
    {
        foreach (var target in targets)
        {
            if (target is not IArrayElementReferenceOperation element)
            { continue; }
            var location = PinArrayElementTarget(element, block);
            if (location.Classification.IsExact && ChecksTargetFirst(element))
            { location = ElementAccess(element, mutation: null, location.Continuation, depth + 1, addressOnly: true); }
            if (!location.Classification.IsExact)
            { return Approximate(operation, location.Continuation, location.Classification.Abstention); }
            block = location.Continuation;
        }
        if (CSharpOperationSemantics.TupleLiteral(operation.Value) is { } tuple)
        { return LowerTupleLiteral(tuple, block, depth + 1, targets, discardResult: true); }

        var result = LowerBodyValue(operation.Value, block, depth + 1);
        for (var index = 0; index < targets.Length && result.Classification.IsExact; index++)
        {
            var target = targets[index];
            block = result.Continuation;
            if (target is IArrayElementReferenceOperation element)
            {
                var value = UnknownTupleElement(element, block);
                result = ElementAccess(element, element, block, depth + 1, tupleElement: (element, value), alreadyChecked: ChecksTargetFirst(element));
            }
            else if (TryStorage(target, out var storage))
            { StoreLocal(target, target, storage, new(UnknownTupleElement(target, block), block, FrontendSubsetClassification.Exact)); }
        }
        return result;
    }

    // The compiler takes the address of an invariant element before it evaluates the right side.
    private static bool ChecksTargetFirst(IArrayElementReferenceOperation element)
    {
        return element.ArrayReference.Type is IArrayTypeSymbol { ElementType.IsSealed: true };
    }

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
                    var store = ElementAccess(element, element, block, depth + 1, tupleElement: (tuple.Elements[i], values[i]),
                        alreadyChecked: ChecksTargetFirst(element));
                    if (!store.Classification.IsExact || i == targets.Length - 1)
                    { return store; }
                    block = store.Continuation;
                }
                else if (TupleTargetField(targets[i]) is { } field)
                { Store(block, ReceiverWriteSite(targets[i], TupleTargetInstance(targets[i])), IrWriteRegion.Field, field, _context.ReceiverValue(), values[i]); }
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

    private bool CanStoreTupleField(IOperation target)
    {
        if (TupleTargetField(target) is not { } field)
        { return false; }
        field = BoundField(field);
        return CSharpOperationSemantics.IsSupportedFieldWrite(field, _context.Target.ContainingAssembly, simpleAssignment: true) ||
            target is IFieldReferenceOperation reference &&
            _context.Target is { MethodKind: MethodKind.Constructor, ContainingType.TypeKind: TypeKind.Class } &&
            CSharpOperationSemantics.IsConstructorReadOnlyStore(field, reference.Instance, _context.Target, _context.Target.ContainingAssembly);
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

    private static IOperation? TupleTargetInstance(IOperation target)
    {
        return target switch
        {
            IFieldReferenceOperation field => field.Instance,
            IPropertyReferenceOperation property => property.Instance,
            _ => null
        };
    }

    private bool TryCollectLocalTupleTargets(IOperation target, ITypeSymbol type, ImmutableArray<IOperation>.Builder targets, int depth)
    {
        if (depth >= 256 || !CSharpOperationSemantics.IsValueDomain(type))
        { return false; }
        Spend?.Invoke();
        if (target is IDeclarationExpressionOperation declaration)
        { target = declaration.Expression; }
        if (target is IDiscardOperation discard)
        { return discard.Type == null || SymbolEqualityComparer.Default.Equals(discard.Type, type); }
        if (target is ILocalReferenceOperation { Local: { RefKind: RefKind.None, IsFixed: false, HasConstantValue: false } } local &&
            SymbolEqualityComparer.Default.Equals(local.Type, type) && TryStorage(local, out _))
        {
            targets.Add(local);
            return true;
        }
        if (target is not ITupleOperation tuple ||
            type is not INamedTypeSymbol { IsTupleType: true, TupleElements: { Length: >= 2 and <= 7 } elements } ||
            !CSharpOperationSemantics.IsFrameworkTupleType(type) || tuple.Elements.Length != elements.Length)
        { return false; }
        for (var i = 0; i < elements.Length; i++)
        {
            if (!TryCollectLocalTupleTargets(tuple.Elements[i], elements[i].Type, targets, depth + 1))
            { return false; }
        }
        return true;
    }

    private void StoreUnknownElements(ImmutableArray<IOperation> targets, IrBlockId block, bool byCall)
    {
        foreach (var target in targets)
        {
            if (TupleTargetField(target) is { } field)
            {
                Store(block, ReceiverWriteSite(target, TupleTargetInstance(target)), IrWriteRegion.Field, field, _context.ReceiverValue(), UnknownTupleElement(target, block));
                continue;
            }
            if (!TryStorage(target, out var storage))
            { continue; }
            StoreLocal(target, target, storage, new(UnknownTupleElement(target, block), block, FrontendSubsetClassification.Exact));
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
