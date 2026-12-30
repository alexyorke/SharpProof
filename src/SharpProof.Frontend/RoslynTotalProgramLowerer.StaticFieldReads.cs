namespace SharpProof.Frontend;

internal sealed partial class RoslynTotalProgramLowerer
{
    // A beforefieldinit constructor may run before any earlier observation.
    // Only consider a straight-line prefix ending at a mandatory field read.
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

            // A following argument can trigger initialization before the first
            // property read. Keep argument evaluation in source order.
            if (observations == null && operation is IInvocationOperation { Instance: null, TargetMethod.IsStatic: true } call)
            { PlanPropertyArguments(call, entry); }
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
            if (observations != null && LeadingInitialization(operation) is IMemberReferenceOperation read &&
                read != _expressions.LeadingInitialization)
            { _expressions.PlanFieldInitialization(read, observations, entry); }
            break;
        }
    }

    private void PlanPropertyArguments(IInvocationOperation call, IrBlockId entry)
    {
        IPropertyReferenceOperation? first = null;
        foreach (var argument in call.Arguments)
        {
            if (argument.Parameter?.RefKind != RefKind.None || !argument.InConversion.IsIdentity)
            { return; }
            if (IsEntryInput(argument.Value))
            { continue; }
            if (argument.Value is not IPropertyReferenceOperation
                {
                    Property: { IsStatic: true, ContainingType.TypeKind: TypeKind.Class, RefKind: RefKind.None },
                    Arguments.IsEmpty: true
                } property)
            { return; }
            if (first == null)
            {
                if (property != _expressions.LeadingInitialization || !IsSinglePropertyObservation(property))
                { return; }
                first = property;
                continue;
            }
            if (!SymbolEqualityComparer.Default.Equals(first.Property.ContainingType, property.Property.ContainingType))
            { _expressions.PlanFieldInitialization(property, [first], entry); }
            return;
        }
    }

    private bool IsSinglePropertyObservation(IPropertyReferenceOperation property)
    {
        var owner = property.Property.ContainingType;
        if (_calls == null || !_calls.CanTakeLeadingInitializer(owner) ||
            SymbolEqualityComparer.Default.Equals(owner, _context.Target.ContainingType) ||
            property.Property.GetMethod is not { DeclaringSyntaxReferences.Length: 1 } getter ||
            !property.Property.GetAttributes().IsEmpty || !getter.GetAttributes().IsEmpty)
        { return false; }
        if (CSharpOperationSemantics.GetterField(property.Property,
            admits: CSharpOperationSemantics.IsStaticFieldReadAfterInitialization) != null)
        { return true; }

        // A getter that can reach static storage on an unchecked owner must
        // use the opaque call boundary. An inline body may observe the other
        // initializer between its own reads.
        return !_calls.HasNoTypeInitialization(owner) &&
            !_calls.HasNoBeforeFieldInitStaticAccess(getter, getter.DeclaringSyntaxReferences[0].GetSyntax(_cancellationToken)) &&
            _calls.HasNoPreconditions(_context, getter);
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
