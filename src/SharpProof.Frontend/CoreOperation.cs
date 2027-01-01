namespace SharpProof.Frontend;

internal enum CoreKind
{
    Special, Constant, Slot, Member, Element, Call, Allocate, Convert, Unary, Binary,
    Select, Store, Update, Address, Capture, Forward
}

// Operands refer to the original bound nodes. Their identity is also the key
// for pinned operands, compiler elision, source sites and exception routing.
internal readonly record struct CoreOperation(CoreKind Kind, IOperation? First = null,
    IOperation? Second = null, IOperation? Third = null)
{
    internal static CoreOperation Project(IOperation operation)
    {
        switch (operation)
        {
            case ILiteralOperation or IDefaultValueOperation:
                return new(CoreKind.Constant);
            case ILocalReferenceOperation or IParameterReferenceOperation or IInstanceReferenceOperation or IFlowCaptureReferenceOperation:
                return new(CoreKind.Slot);
            case IMemberReferenceOperation member:
                return new(CoreKind.Member, member.Instance);
            case IArrayElementReferenceOperation element:
                return new(CoreKind.Element, element.ArrayReference, element.Indices.Length == 1 ? element.Indices[0] : null);
            case IInvocationOperation call:
                return new(CoreKind.Call, call.Instance);
            case IObjectCreationOperation or IArrayCreationOperation or IDelegateCreationOperation or IAnonymousObjectCreationOperation or ICollectionExpressionOperation:
                return new(CoreKind.Allocate);
            case IConversionOperation conversion:
                return new(CoreKind.Convert, conversion.Operand);
            case IUnaryOperation unary:
                return new(CoreKind.Unary, unary.Operand);
            case IBinaryOperation { OperatorKind: BinaryOperatorKind.ConditionalAnd } conjunction:
                return new(CoreKind.Select, conjunction.LeftOperand, conjunction.RightOperand);
            case IBinaryOperation { OperatorKind: BinaryOperatorKind.ConditionalOr } disjunction:
                return new(CoreKind.Select, disjunction.LeftOperand, null, disjunction.RightOperand);
            case IBinaryOperation binary:
                var (left, right) = CSharpOperationSemantics.EqualityOperands(binary);
                return new(CoreKind.Binary, left, right);
            case IConditionalOperation { IsRef: false, WhenFalse: { } otherwise } conditional:
                return new(CoreKind.Select, conditional.Condition, conditional.WhenTrue, otherwise);
            case ISimpleAssignmentOperation { IsRef: false, Target: IDiscardOperation } discard:
                return new(CoreKind.Forward, discard.Value);
            case ISimpleAssignmentOperation assignment:
                return new(assignment.IsRef ? CoreKind.Address : CoreKind.Store, assignment.Target, assignment.Value);
            case ICompoundAssignmentOperation compound:
                return new(CoreKind.Update, compound.Target, compound.Value);
            case IIncrementOrDecrementOperation increment:
                return new(CoreKind.Update, increment.Target);
            case IFlowCaptureOperation capture:
                return new(CoreKind.Capture, capture.Value);
            case IParenthesizedOperation parenthesized:
                return new(CoreKind.Forward, parenthesized.Operand);
            case IExpressionStatementOperation statement:
                return new(CoreKind.Forward, statement.Operation);
            default:
                return default;
        }
    }
}
