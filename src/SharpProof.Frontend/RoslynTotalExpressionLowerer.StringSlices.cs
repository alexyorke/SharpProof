using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;
using SharpProof.Ir;

namespace SharpProof.Frontend;

internal sealed partial class RoslynTotalExpressionLowerer
{
    private TotalBodyValue? StringSlice(IImplicitIndexerReferenceOperation access, IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        if (!AllowOpaqueCalls || RootBody?.Invoke() == false || InConstructionInitializer?.Invoke() == true ||
            access.Instance.Type?.SpecialType != SpecialType.System_String || access.Argument is not IRangeOperation range)
        { return null; }
        ImmutableArray<IOperation?> ends = [range.LeftOperand, range.RightOperand];
        var written = ends.Select(StringSliceBound).ToImmutableArray();
        if (ends.Zip(written, static (end, bound) => end != null && bound == null).Any(static unknown => unknown))
        { return null; }
        var receiver = LowerBodyValue(access.Instance, block, depth + 1);
        if (!receiver.Classification.IsExact)
        { return Approximate(access, receiver.Continuation, receiver.Classification.Abstention); }
        receiver = Capture(access.Instance, receiver);
        block = receiver.Continuation;
        var values = new IrTerm?[written.Length];
        for (var position = 0; position < written.Length; position++)
        {
            if (written[position] is not { } bound)
            { continue; }
            var lowered = LowerBodyValue(bound.Value, block, depth + 1);
            if (!lowered.Classification.IsExact)
            { return Approximate(access, lowered.Continuation, lowered.Classification.Abstention); }
            lowered = Capture(bound.Value, lowered);
            values[position] = lowered.Value;
            block = lowered.Continuation;
        }
        var length = _factory.Length(receiver.Value);
        var isNull = _factory.Binary(IrBinaryOperator.Equal, receiver.Value, _factory.Null(receiver.Value.Type));
        IrTerm outside = _factory.Boolean(false);
        foreach (var value in values)
        {
            if (value != null)
            { outside = Or(outside, Outside(value, _factory.Integer(0), length)); }
        }
        var start = values[0] is { } first ? Offset(first, written[0]!.Value.FromEnd, length) : _factory.Integer(0);
        var end = values[1] is { } last ? Offset(last, written[1]!.Value.FromEnd, length) : length;
        outside = Or(outside, _factory.Binary(IrBinaryOperator.GreaterThan, start, end));
        block = ApplyRule(access, new TotalScalarRule(_factory.Boolean(true),
            [new(IrExceptionKind.NullReference, isNull), new(IrExceptionKind.ArgumentOutOfRange, outside)],
            FrontendSubsetClassification.Exact), block).Continuation;
        var text = SliceAllocation(access, access.IndexerSymbol, receiver.Value, start, end, block);
        return Capture(access, new(text, block, FrontendSubsetClassification.Exact));
    }

    private IrTerm SliceAllocation(IOperation access, ISymbol indexer, IrTerm receiver, IrTerm start, IrTerm end, IrBlockId block)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        const string display = "string-slice";
        ImmutableArray<IrTerm> values = [receiver, start, end];
        var member = _factory.GetOrCreateMemberSnapshot(CompilerIdentityBridge.InternSymbol(_factory, indexer),
            _factory.StringType, display, _factory.BooleanType, true, [.. values.Select(static value => value.Type)]);
        _builder!.CallSnapshot(block, _context.OpaqueCallSite(access, IrOpaqueCallEffects.Allocates, display), null, member, null, values);
        return NonNullString(access, block);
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

    private (IOperation Value, bool FromEnd)? StringSliceBound(IOperation? end)
    {
        return end is IFlowCaptureReferenceOperation reference && _context.StringSliceCapture(reference.Id) is { } bound
            ? (reference, bound.FromEnd)
            : SliceBound(end);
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
