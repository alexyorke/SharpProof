using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;
using SharpProof.Ir;

namespace SharpProof.Frontend;

internal sealed partial class RoslynTotalExpressionLowerer
{
    internal static (IOperation Receiver, IOperation Argument)? SliceInputs(IOperation? access, Compilation? compilation)
    {
        var inputs = access switch
        {
            IImplicitIndexerReferenceOperation { Instance.Type.SpecialType: SpecialType.System_String } text =>
                (Receiver: text.Instance, Argument: text.Argument),
            IArrayElementReferenceOperation { Indices.Length: 1 } array
                when CSharpOperationSemantics.IsVectorValue(array.ArrayReference.Type) =>
                (Receiver: array.ArrayReference, Argument: array.Indices[0]),
            _ => default
        };
        return inputs.Receiver != null && (CSharpOperationSemantics.IsBoundFrameworkType(inputs.Argument.Type, "System.Range", compilation ?? access!.SemanticModel?.Compilation) ||
            CSharpOperationSemantics.IsBoundFrameworkType(inputs.Argument.Type, "System.Index", compilation ?? access!.SemanticModel?.Compilation)) ? inputs : null;
    }

    private TotalBodyValue? LowerSlice(IOperation access, IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        if (!AllowOpaqueCalls || RootBody?.Invoke() == false || InConstructionInitializer?.Invoke() == true ||
            SliceInputs(access, _context.Compilation) is not { } inputs)
        { return null; }
        if (CSharpOperationSemantics.IsBoundFrameworkType(inputs.Argument.Type, "System.Index", _context.Compilation ?? access.SemanticModel?.Compilation))
        { return access is IImplicitIndexerReferenceOperation chars && SliceBound(inputs.Argument) is { } single ? StringIndex(access, chars.Instance, single, block, depth) : null; }
        var array = access as IArrayElementReferenceOperation;
        var range = inputs.Argument as IRangeOperation;
        var left = range?.LeftOperand is IFlowCaptureReferenceOperation leftCapture &&
            _context.SliceCapture(leftCapture.Id) is { } leftBound
            ? ((IOperation)leftCapture, leftBound.FromEnd) : SliceBound(range?.LeftOperand);
        var right = range?.RightOperand is IFlowCaptureReferenceOperation rightCapture &&
            _context.SliceCapture(rightCapture.Id) is { } rightBound
            ? ((IOperation)rightCapture, rightBound.FromEnd) : SliceBound(range?.RightOperand);

        var receiver = LowerBodyValue(inputs.Receiver, block, depth + 1);
        if (!receiver.Classification.IsExact)
        { return Approximate(access, receiver.Continuation, receiver.Classification.Abstention); }
        receiver = Capture(inputs.Receiver, receiver);
        block = receiver.Continuation;
        IrTerm start = _factory.Integer(0), end = _factory.Length(receiver.Value), outside = _factory.Boolean(false);
        if (range != null && (range.LeftOperand == null || left != null) && (range.RightOperand == null || right != null))
        {
            for (var position = 0; position < 2; position++)
            {
                if ((position == 0 ? left : right) is not { } bound)
                { continue; }
                var lowered = LowerSliceOperand(bound.Value, array, block, depth + 1);
                if (!lowered.Classification.IsExact)
                { return Approximate(access, lowered.Continuation, lowered.Classification.Abstention); }
                lowered = Capture(bound.Value, lowered);
                block = lowered.Continuation;
                outside = Or(outside, Outside(lowered.Value, _factory.Integer(0), _factory.Length(receiver.Value)));
                var offset = Offset(lowered.Value, bound.FromEnd, _factory.Length(receiver.Value));
                if (position == 0)
                { start = offset; }
                else
                { end = offset; }
            }
            outside = Or(outside, _factory.Binary(IrBinaryOperator.GreaterThan, start, end));
        }
        else
        {
            var lowered = LowerBodyValue(inputs.Argument, block, depth + 1);
            if (!lowered.Classification.IsExact)
            { return Approximate(access, lowered.Continuation, lowered.Classification.Abstention); }
            block = lowered.Continuation;
            outside = Unknown(access, block);
        }

        var isNull = _factory.Binary(IrBinaryOperator.Equal, receiver.Value, _factory.Null(receiver.Value.Type));
        block = ApplyRule(access, new TotalScalarRule(_factory.Boolean(true),
            [new(array == null ? IrExceptionKind.NullReference : IrExceptionKind.Unknown, isNull),
                new(IrExceptionKind.ArgumentOutOfRange, outside)], FrontendSubsetClassification.Exact), block).Continuation;
        AllocationMayHappen(access, block, array == null ? "string-slice" : "array-slice");
        return Capture(access, new(NonNullReference(access, _context.Type(access.Type), block), block, FrontendSubsetClassification.Exact));
    }

    internal TotalBodyValue LowerSliceOperand(IOperation operand, IArrayElementReferenceOperation? array, IrBlockId block, int depth)
    {
        var value = LowerBodyValue(operand, block, depth);
        // Array ranges construct each Index before the next operand runs. String slicing checks
        // the offsets together after both operands. A projected capture was checked at its definition.
        if (!value.Classification.IsExact || array == null ||
            operand is IFlowCaptureReferenceOperation capture && _context.SliceCapture(capture.Id) != null)
        { return value; }
        var current = ApplyRule(array, new TotalScalarRule(_factory.Boolean(true),
            [new(IrExceptionKind.ArgumentOutOfRange, _factory.Binary(IrBinaryOperator.LessThan, value.Value, _factory.Integer(0)))],
            FrontendSubsetClassification.Exact), value.Continuation).Continuation;
        return new(value.Value, current, value.Classification);
    }

    private IrTerm SliceAllocation(IOperation access, ISymbol indexer, IrTerm receiver, IrTerm start, IrTerm end, IrBlockId block)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        const string display = "string-slice";
        ImmutableArray<IrTerm> values = [receiver, start, end];
        var member = _factory.GetOrCreateMemberSnapshot(CompilerIdentityBridge.InternSymbol(_factory, indexer),
            _factory.StringType, display, _factory.BooleanType, true, [.. values.Select(static value => value.Type)]);
        _builder!.CallSnapshot(block, _context.OpaqueCallSite(access, IrOpaqueCallEffects.Allocates, display), null, member, null, values);
        return NonNullReference(access, _factory.StringType, block);
    }

    private IrTerm Outside(IrTerm value, IrTerm least, IrTerm most)
    {
        return Or(_factory.Binary(IrBinaryOperator.LessThan, value, least),
            _factory.Binary(IrBinaryOperator.GreaterThan, value, most));
    }

    private IrTerm Offset(IrTerm value, bool fromEnd, IrTerm length)
    {
        return fromEnd ? _factory.Binary(IrBinaryOperator.Subtract, length, value) : value;
    }

    internal static (IOperation Value, bool FromEnd)? SliceBound(IOperation? end)
    {
        return end switch
        {
            IUnaryOperation
            {
                OperatorKind: UnaryOperatorKind.Hat, OperatorMethod: null, Operand.Type.SpecialType: SpecialType.System_Int32
            } hat => (hat.Operand, true),
            IConversionOperation
            {
                OperatorMethod: { Name: "op_Implicit" } conversion,
                Operand.Type.SpecialType: SpecialType.System_Int32
            } converted when MetadataTypeName.Matches(conversion.ContainingType, "System.Index") => (converted.Operand, false),
            _ => null
        };
    }
}
