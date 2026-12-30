namespace SharpProof.Frontend;

internal sealed partial class RoslynTotalProgramLowerer
{
    // A beforefieldinit constructor may run before any earlier observation.
    // Only consider a straight-line prefix ending at a mandatory static read.
    private void PlanFieldInitialization(ControlFlowGraph graph, IrBlockId entry)
    {
        if (_calls?.UnknownInitializerCalls != true || !_expressions.AllowOpaqueCalls || !IsRootBody() ||
            _context.Target is not { MethodKind: MethodKind.Ordinary, IsAsync: false, RefKind: RefKind.None } ||
            CSharpOperationSemantics.HasSynchronizedEntry(_context.Target) || _initializedCallOwner != null ||
            graph.Blocks[0].FallThroughSuccessor is not { FinallyRegions.IsEmpty: true, Destination: { Predecessors.Length: 1 } first } ||
            !IsUnprotectedRegion(first.EnclosingRegion))
        { return; }

        HashSet<IOperation>? observations = null;
        for (var i = 0; i <= first.Operations.Length; i++)
        {
            SpendRegion();
            var operation = i == first.Operations.Length ? first.BranchValue : first.Operations[i];
            if (operation == null)
            { break; }
            if (operation is IExpressionStatementOperation statement)
            { operation = statement.Operation; }
            if (_context.IsSpecificationOperation(operation))
            { continue; }
            if (operation is ISimpleAssignmentOperation
                {
                    IsRef: false, Target: ILocalReferenceOperation { Local.RefKind: RefKind.None }
                } assignment)
            { operation = assignment.Value; }
            if (IsEntryInput(operation))
            { continue; }

            if (SingleObservation(operation))
            { (observations ??= []).Add(operation); continue; }
            // In a left-associative chain, the first observation and the read
            // can both occur in the innermost binary expression.
            while (operation is IBinaryOperation
                {
                    OperatorMethod: null, OperatorKind: not (BinaryOperatorKind.ConditionalAnd or BinaryOperatorKind.ConditionalOr)
                } binary)
            {
                SpendRegion();
                if (SingleObservation(binary.LeftOperand))
                {
                    (observations ??= []).Add(binary.LeftOperand);
                    operation = binary.RightOperand;
                    break;
                }
                if (binary.LeftOperand is not IBinaryOperation || IsEntryInput(binary.LeftOperand))
                { break; }
                operation = binary.LeftOperand;
            }
            if (observations != null && LeadingInitialization(operation) is { } read && read != _expressions.LeadingInitialization)
            {
                if (read is IMemberReferenceOperation member)
                { _expressions.PlanFieldInitialization(member, observations, entry); }
                else if (read is IInvocationOperation
                    {
                        TargetMethod: { IsStatic: false, ContainingType: { TypeKind: TypeKind.Struct, IsRefLikeType: false } owner },
                        Instance: IParameterReferenceOperation { Parameter.RefKind: RefKind.None } or
                            ILocalReferenceOperation { Local.RefKind: RefKind.None }
                    } call && _emission?.IsInvocationElided(call) == false &&
                    _context.Compilation is { } compilation && ReadsStaticStorage(call, compilation))
                { _expressions.PlanDeferredInitialization(call, owner, observations, entry); }
            }
            break;
        }
    }

    private bool SingleObservation(IOperation operation)
    {
        return operation switch
        {
            IArrayElementReferenceOperation element when IsEntryInput(element.ArrayReference) =>
                element.Indices.All(static index => IsEntryInput(index)),
            IFieldReferenceOperation field when CSharpOperationSemantics.IsSupportedFieldRead(field.Field) =>
                field.Instance == null || IsEntryInput(field.Instance),
            IPropertyReferenceOperation { Property.IsStatic: true, Property.GetMethod: { } getter, Arguments.IsEmpty: true } =>
                getter.DeclaringSyntaxReferences.IsEmpty && getter.RefKind == RefKind.None,
            IInvocationOperation { TargetMethod: { IsStatic: true, MethodKind: MethodKind.Ordinary } method } invocation =>
                method.DeclaringSyntaxReferences.IsEmpty && method.RefKind == RefKind.None &&
                _emission?.IsInvocationElided(invocation) == false && FirstObservedInput(invocation) == null,
            _ => false
        };
    }
}
