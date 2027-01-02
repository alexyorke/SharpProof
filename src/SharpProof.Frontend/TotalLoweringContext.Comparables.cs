namespace SharpProof.Frontend;

internal sealed partial class TotalLoweringContext
{
    private HashSet<CaptureId>? _managedValueReceiverCaptures;
    private Dictionary<CaptureId, IrTerm>? _managedValueCaptureLocations;
    private Dictionary<IOperation, IrTerm>? _managedValueLocations;
    private HashSet<ISymbol>? _managedReceiverReassignments;
    private Dictionary<CaptureId, IOperation>? _managedCaptureValues;

    internal void TrackManagedValueReceivers(ControlFlowGraph graph)
    {
        graph = RepositoryParameterGuard.NotNull(graph, nameof(graph));
        foreach (var operation in FactsOf(graph).Flow.Keys)
        {
            if (operation is IFlowCaptureOperation flowCapture)
            { (_managedCaptureValues ??= [])[flowCapture.Id] = flowCapture.Value; }
            if (operation is IInvocationOperation { Instance: IFlowCaptureReferenceOperation capture } invocation &&
                (IsConstrainedIntegerComparable(invocation) || CSharpOperationSemantics.IsIntegerCompareTo(invocation.TargetMethod)) &&
                IsVariableComparableReceiver(invocation))
            { (_managedValueReceiverCaptures ??= []).Add(capture.Id); }
        }

        _managedReceiverReassignments = new(
            CollectReceiverDefinitions(FactsOf(graph).Original).Definitions.Keys, SymbolEqualityComparer.Default);
        foreach (var operation in FactsOf(graph).Original)
        {
            if (operation is IIncrementOrDecrementOperation increment && Symbol(increment.Target) is { } incremented)
            { MarkReassigned(incremented); }
            if (operation is IArgumentOperation { Parameter.RefKind: RefKind.Ref or RefKind.Out } argument && Symbol(argument.Value) is { } passed)
            { MarkReassigned(passed); }
            if (operation is IDeconstructionAssignmentOperation deconstruction)
            {
                foreach (var target in deconstruction.Target.DescendantsAndSelf())
                {
                    if (Symbol(target) is { } deconstructed)
                    { MarkReassigned(deconstructed); }
                }
            }
        }

        void MarkReassigned(ISymbol symbol)
        { (_managedReceiverReassignments ??= new(SymbolEqualityComparer.Default)).Add(symbol); }
    }

    internal bool IsManagedValueReceiverCapture(CaptureId capture)
    { return Contains(_managedValueReceiverCaptures, capture); }

    internal bool NeedsManagedValueLocation(IOperation operation)
    {
        operation = RepositoryParameterGuard.NotNull(operation, nameof(operation));
        return operation.Parent is IFlowCaptureOperation capture && IsManagedValueReceiverCapture(capture.Id) ||
            operation.Parent is IInvocationOperation invocation && invocation.Instance == operation &&
            (IsConstrainedIntegerComparable(invocation) || CSharpOperationSemantics.IsIntegerCompareTo(invocation.TargetMethod)) && IsVariableComparableReceiver(invocation);
    }

    internal void RecordManagedValueLocation(IOperation operation, IrTerm location)
    {
        operation = RepositoryParameterGuard.NotNull(operation, nameof(operation));
        location = RepositoryParameterGuard.NotNull(location, nameof(location));
        if (operation.Parent is IFlowCaptureOperation capture)
        { (_managedValueCaptureLocations ??= [])[capture.Id] = location; }
        else
        { (_managedValueLocations ??= [])[operation] = location; }
    }

    internal IrTerm? ManagedValueReceiverLocation(IInvocationOperation invocation)
    {
        invocation = RepositoryParameterGuard.NotNull(invocation, nameof(invocation));
        if (!IsVariableComparableReceiver(invocation) || invocation.Instance is not { } receiver)
        { return null; }
        if (CapturedStorage(receiver) is { } storage)
        { return Factory.Variable(storage); }
        if (Symbol(receiver) is { } symbol &&
            receiver is IParameterReferenceOperation or ILocalReferenceOperation { Local.RefKind: RefKind.None })
        { return Factory.Variable(Variable(symbol)); }
        if (receiver is IFlowCaptureReferenceOperation capture && TryGetStoredValue(_managedValueCaptureLocations, capture.Id, out var captured))
        { return captured; }
        return TryGetStoredValue(_managedValueLocations, receiver, out var location) ? location : SynthesizedElementLocation(receiver);
    }

    private IrTerm? SynthesizedElementLocation(IOperation receiver)
    {
        if (receiver is not IArrayElementReferenceOperation { Indices.Length: 1 } element ||
            Symbol(element.ArrayReference) is not { } array || _managedReceiverReassignments?.Contains(array) == true)
        { return null; }
        var index = element.Indices[0];
        IrTerm? indexTerm = index is ILiteralOperation { ConstantValue: { HasValue: true, Value: int value } }
            ? Factory.Integer(Factory.IntegerType, value)
            : Symbol(index) is { } indexSymbol && index is not ILocalReferenceOperation { Local.IsConst: true } &&
                _managedReceiverReassignments?.Contains(indexSymbol) != true ? Factory.Variable(Variable(indexSymbol)) : null;
        return indexTerm == null ? null : Factory.SequenceAccess(Factory.Variable(Variable(array)), indexTerm);
    }

    internal bool IsVariableComparableReceiver(IInvocationOperation invocation)
    {
        invocation = RepositoryParameterGuard.NotNull(invocation, nameof(invocation));
        var receiver = invocation.Instance;
        while (receiver is IFlowCaptureReferenceOperation captureReference &&
            _managedCaptureValues is { } capturedValues && capturedValues.TryGetValue(captureReference.Id, out var capturedValue))
        { receiver = capturedValue; }
        if (receiver is IParameterReferenceOperation parameter)
        {
            return parameter.Parameter.RefKind is RefKind.None or RefKind.Ref or RefKind.Out ||
                CSharpOperationSemantics.IsIntegerCompareTo(invocation.TargetMethod);
        }
        if (receiver is ILocalReferenceOperation local)
        { return !local.Local.IsConst; }
        if (receiver is IFieldReferenceOperation { Field: { IsConst: false } field } fieldReference)
        {
            return !field.IsReadOnly || (Target.MethodKind == MethodKind.Constructor || Target.IsInitOnly) &&
                SymbolEqualityComparer.Default.Equals(Target.ContainingType, field.ContainingType) &&
                fieldReference.Instance is null or IInstanceReferenceOperation
                    { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance or InstanceReferenceKind.ImplicitReceiver };
        }
        return receiver is IArrayElementReferenceOperation { ArrayReference.Type: IArrayTypeSymbol };
    }
}
