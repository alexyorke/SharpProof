using System.Collections.Immutable;

namespace SharpProof.Frontend;

internal sealed partial class RoslynTotalExpressionLowerer
{
    private TotalBodyValue? Deconstruction(IDeconstructionAssignmentOperation operation, IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        if (operation.Value.Type is not { IsTupleType: true } tupleType)
        { return DeconstructCall(operation, block, depth); }
        var leaves = ImmutableArray.CreateBuilder<IOperation>();
        var literal = CSharpOperationSemantics.TupleLiteral(operation.Value);
        if (!TryCollectTupleTargets(operation.Target, tupleType, leaves, depth, literal))
        { return null; }
        var targets = leaves.ToImmutable();
        var hasParameters = targets.Any(static target => target is IParameterReferenceOperation);
        if (hasParameters)
        {
            var captures = _context.OwnerCapturedStorage(Spend, Calls);
            if (captures.IsDefault || targets.Any(target => target is IParameterReferenceOperation parameter &&
                captures.Contains(parameter.Parameter, SymbolEqualityComparer.Default)))
            { return null; }
        }
        var hasFields = targets.Any(static target => target is IFieldReferenceOperation or IPropertyReferenceOperation);
        var hasArrays = targets.Any(static target => target is IArrayElementReferenceOperation);
        if ((hasFields || hasArrays) && (RootBody?.Invoke() != true || operation.Parent is not IExpressionStatementOperation) ||
            hasArrays && (hasParameters || hasFields ||
                targets.All(static target => target is IArrayElementReferenceOperation) &&
                targets.Any(static target => target is IArrayElementReferenceOperation { ArrayReference: ILocalReferenceOperation })))
        { return null; }
        foreach (var element in targets.OfType<IArrayElementReferenceOperation>())
        {
            var location = PinArrayElementTarget(element, block);
            if (location.Classification.IsExact && ChecksTargetFirst(element))
            { location = ElementAccess(element, mutation: null, location.Continuation, depth + 1, addressOnly: true); }
            if (!location.Classification.IsExact)
            { return Approximate(operation, location.Continuation, location.Classification.Abstention); }
            block = location.Continuation;
        }
        // Each nested target contributes at least two leaves, including discards.
        // Only a one-to-one literal can supply the values for direct stores.
        if ((hasParameters || hasFields || hasArrays) && literal?.Elements.Length == targets.Length)
        { return LowerTupleLiteral(literal, block, depth + 1, targets, operation.Parent is IExpressionStatementOperation); }
        var source = LowerBodyValue(operation.Value, block, depth + 1);
        if (!source.Classification.IsExact)
        { return Approximate(operation, source.Continuation, source.Classification.Abstention); }
        return StoreUnknownElements(targets, source, depth);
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
        return new(Unknown(tuple, block, _context.Type(tuple.Type)), block, FrontendSubsetClassification.Exact);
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

    private bool TryCollectTupleTargets(IOperation target, ITypeSymbol type, ImmutableArray<IOperation>.Builder targets, int depth,
        ITupleOperation? literal = null)
    {
        if (depth >= 256 || !CSharpOperationSemantics.IsValueDomain(type))
        { return false; }
        Spend?.Invoke();
        if (target is IDeclarationExpressionOperation declaration)
        { target = declaration.Expression; }
        if (target is ITupleOperation tuple)
        {
            if (type is not INamedTypeSymbol { TupleElements: { } elements } ||
                !CSharpOperationSemantics.IsFrameworkTupleType(type) || !CSharpOperationSemantics.IsUnmodeledStruct(type) ||
                tuple.Elements.Length != elements.Length || literal != null && literal.Elements.Length != elements.Length)
            { return false; }
            for (var i = 0; i < elements.Length; i++)
            {
                // Deconstruction conversions run after all RHS expressions. An implicit
                // operator or dynamic binding could run too early as a literal element.
                var component = literal?.Elements[i];
                var nested = component == null ? null : CSharpOperationSemantics.TupleLiteral(component);
                if (component is IConversionOperation { IsImplicit: true } conversion &&
                    (conversion.OperatorMethod != null || conversion.Operand.Type?.TypeKind == TypeKind.Dynamic ||
                        conversion.Type?.IsTupleType == true && conversion.Operand.Type?.IsTupleType == true &&
                        !SymbolEqualityComparer.Default.Equals(conversion.Type, conversion.Operand.Type)) ||
                    !TryCollectTupleTargets(tuple.Elements[i], elements[i].Type, targets, depth + 1, nested))
                { return false; }
            }
            return true;
        }
        if (target is not IDiscardOperation { Type: null } && !SymbolEqualityComparer.Default.Equals(target.Type, type))
        { return false; }
        var supported = target switch
        {
            IDiscardOperation => true,
            ILocalReferenceOperation { Local: { RefKind: RefKind.None, IsFixed: false, HasConstantValue: false } } or
            IParameterReferenceOperation { Parameter.RefKind: RefKind.None } => TryStorage(target, out _),
            IFieldReferenceOperation { Field.IsStatic: false, Instance: IInstanceReferenceOperation } or
            IPropertyReferenceOperation { Property.IsStatic: false, Instance: IInstanceReferenceOperation } => CanStoreTupleField(target),
            IArrayElementReferenceOperation
            {
                ArrayReference: IParameterReferenceOperation { Parameter.RefKind: RefKind.None } or
                    ILocalReferenceOperation { Local.RefKind: RefKind.None }
            } access => CSharpOperationSemantics.IsModeledVectorElementAccess(access) &&
                (CSharpOperationSemantics.IsScalar(type) || type is ITypeParameterSymbol { AllowsRefLikeType: false } or
                    { TypeKind: TypeKind.Class or TypeKind.Delegate, SpecialType: not SpecialType.System_Object }),
            _ => false
        };
        if (!supported)
        { return false; }
        targets.Add(target);
        return true;
    }

    private TotalBodyValue StoreUnknownElements(ImmutableArray<IOperation> targets, TotalBodyValue source, int depth, bool byCall = false)
    {
        foreach (var target in targets)
        {
            if (target is IDiscardOperation)
            { continue; }
            var block = source.Continuation;
            var value = Unknown(target, block, _context.Type(target.Type));
            if (target is IArrayElementReferenceOperation element)
            {
                source = ElementAccess(element, element, block, depth + 1, tupleElement: (element, value),
                    alreadyChecked: !byCall && ChecksTargetFirst(element));
                if (!source.Classification.IsExact)
                { return source; }
                continue;
            }
            if (TupleTargetField(target) is { } field)
            {
                Store(block, ReceiverWriteSite(target, TupleTargetInstance(target)), IrWriteRegion.Field, field, _context.ReceiverValue(), value);
                continue;
            }
            if (!TryStorage(target, out var storage))
            { continue; }
            StoreLocal(target, target, storage, new(value, block, FrontendSubsetClassification.Exact));
            if (byCall)
            { _builder!.CallWritten.Add(storage); }
        }
        return source;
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
