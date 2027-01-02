namespace SharpProof.Frontend;

internal sealed partial class RoslynTotalProgramLowerer
{
    private TotalBodyValue? TryRefFieldConstructorChain(IInvocationOperation invocation, IrBlockId block, int depth)
    {
        var constructor = invocation.TargetMethod;
        if (!invocation.Arguments.Any(static argument => argument.Parameter is { RefKind: RefKind.Ref or RefKind.In or RefKind.RefReadOnlyParameter }) ||
            _calls?.HasNoPreconditions(_context, constructor) != true)
        { return null; }

        // A chained constructor call passes by-ref arguments as locations, not
        // loaded pointees, so a null managed reference is never dereferenced.
        ImmutableArray<(int Ordinal, IrVarId? Local)>.Builder? exposedOutputs = null;
        foreach (var argument in invocation.Arguments)
        {
            if (argument.Parameter is not { RefKind: not RefKind.Out } parameter)
            { return null; }
            var value = parameter.RefKind == RefKind.None
                ? _expressions.LowerBodyValue(argument.Value, block, depth + 1)
                : _expressions.LowerReferenceAddress(argument.Value, block, parameter.RefKind.IsReadOnlyParameter(), depth + 1);
            if (!value.Classification.IsExact)
            { return value; }
            block = value.Continuation;
            if (parameter.RefKind != RefKind.None)
            {
                (exposedOutputs ??= ImmutableArray.CreateBuilder<(int Ordinal, IrVarId? Local)>())
                    .Add((parameter.Ordinal, TryChainedReferenceOutputLocal(argument.Value)));
            }
        }
        return _expressions.EmitOpaqueCall(invocation, constructor, [], block, null, IrOpaqueCallEffects.All,
            exposedOutputs: exposedOutputs?.ToImmutable() ?? default);
    }

    private IrVarId? TryChainedReferenceOutputLocal(IOperation operation)
    {
        var root = CSharpOperationSemantics.StructFieldChainRoot(operation);
        if (root is not IFieldReferenceOperation)
        { operation = root; }
        while (operation is IParenthesizedOperation or IConversionOperation { OperatorMethod: null, Conversion.IsIdentity: true })
        {
            operation = operation is IParenthesizedOperation parenthesized
                ? parenthesized.Operand
                : ((IConversionOperation)operation).Operand;
        }
        if (operation is ILocalReferenceOperation or IParameterReferenceOperation &&
            _expressions.TryReferenceArgumentStorage(operation, out var storage))
        { return storage; }
        if (operation is IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance } &&
            _context.Receiver is { } receiver)
        { return receiver.Current; }
        if (operation is IFlowCaptureReferenceOperation capture)
        {
            if (_context.StorageCaptureSymbol(capture.Id) is IParameterSymbol parameter &&
                _context.HasParameterStorage(parameter))
            { return _context.Variable(parameter); }
            if (_context.IsThisCapture(capture.Id) && _context.Receiver is { } capturedReceiver)
            { return capturedReceiver.Current; }
            return _context.CapturedHeapStorage(capture);
        }
        return null;
    }
}
