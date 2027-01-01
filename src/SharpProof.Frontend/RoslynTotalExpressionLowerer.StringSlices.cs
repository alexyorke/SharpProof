using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;
using SharpProof.Ir;

namespace SharpProof.Frontend;

internal sealed partial class RoslynTotalExpressionLowerer
{
    internal static (IOperation Receiver, IOperation Argument)? SliceInputs(IOperation? access, Compilation? compilation)
    {
        return access switch
        {
            IImplicitIndexerReferenceOperation { Instance.Type.SpecialType: SpecialType.System_String, Argument: IRangeOperation range } text =>
                (text.Instance, range),
            IArrayElementReferenceOperation
            {
                Indices.Length: 1, ArrayReference.Type: IArrayTypeSymbol { IsSZArray: true } vector,
                Type: IArrayTypeSymbol { IsSZArray: true }
            } array when CSharpOperationSemantics.IsValueDomain(vector.ElementType) &&
                CSharpOperationSemantics.IsBoundFrameworkType(array.Indices[0].Type, "System.Range", compilation ?? array.SemanticModel?.Compilation) =>
                (array.ArrayReference, array.Indices[0]),
            _ => null
        };
    }

    private TotalBodyValue? LowerSlice(IOperation access, IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        if (!AllowOpaqueCalls || RootBody?.Invoke() == false || InConstructionInitializer?.Invoke() == true ||
            SliceInputs(access, _context.Compilation) is not { } inputs)
        { return null; }
        var array = access as IArrayElementReferenceOperation;
        var range = inputs.Argument as IRangeOperation;
        var left = RangeBound(range?.LeftOperand);
        var right = RangeBound(range?.RightOperand);
        var known = range != null && (range.LeftOperand == null || left != null) && (range.RightOperand == null || right != null);
        if (!known && array == null)
        { return null; }

        var receiver = LowerBodyValue(inputs.Receiver, block, depth + 1);
        if (!receiver.Classification.IsExact)
        { return Approximate(access, receiver.Continuation, receiver.Classification.Abstention); }
        receiver = Capture(inputs.Receiver, receiver);
        block = receiver.Continuation;
        var length = _factory.Length(receiver.Value);
        IrTerm start = _factory.Integer(0);
        var end = length;
        IrTerm outside = _factory.Boolean(false);
        if (known)
        {
            var bounds = new[] { left, right };
            for (var position = 0; position < bounds.Length; position++)
            {
                if (bounds[position] is not { } bound)
                { continue; }
                var lowered = LowerSliceOperand(bound.Value, array, block, depth + 1);
                if (!lowered.Classification.IsExact)
                { return Approximate(access, lowered.Continuation, lowered.Classification.Abstention); }
                lowered = Capture(bound.Value, lowered);
                block = lowered.Continuation;
                outside = Or(outside, Outside(lowered.Value, _factory.Integer(0), length));
                var offset = Offset(lowered.Value, bound.FromEnd, length);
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
        if (access is IImplicitIndexerReferenceOperation text)
        {
            block = SliceAllocation(text, text.IndexerSymbol, receiver.Value, start, end, block);
            return Capture(access, new(NonNullReference(access, _factory.StringType, block), block, FrontendSubsetClassification.Exact));
        }
        AllocationMayHappen(access, block, "array-slice");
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

    private IrBlockId SliceAllocation(IOperation access, ISymbol indexer, IrTerm receiver, IrTerm start, IrTerm end, IrBlockId block)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        const string display = "string-slice";
        ImmutableArray<IrTerm> values = [receiver, start, end];
        var member = _factory.GetOrCreateMemberSnapshot(CompilerIdentityBridge.InternSymbol(_factory, indexer),
            _factory.StringType, display, _factory.BooleanType, true, [.. values.Select(static value => value.Type)]);
        _builder!.CallSnapshot(block, _context.OpaqueCallSite(access, IrOpaqueCallEffects.Allocates, display), null, member, null, values);
        return block;
    }

    private TotalBodyValue? StringListWithTrailingSlice(IListPatternOperation list, IrTerm value, IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        if (!AllowOpaqueCalls || RootBody?.Invoke() == false || InConstructionInitializer?.Invoke() == true ||
            value.Type != _factory.StringType || list.DeclaredSymbol != null || list.Patterns.Length < 2 ||
            list.Patterns[list.Patterns.Length - 1] is not ISlicePatternOperation
            {
                SliceSymbol: IMethodSymbol { ContainingType.SpecialType: SpecialType.System_String } method,
                Pattern: IDeclarationPatternOperation { MatchesNull: true, DeclaredSymbol: ILocalSymbol local }
            } slice ||
            // System.String has exactly two Substring overloads
            // (String.Manipulation.cs:2217/:2238 in dotnet/runtime f9324eef).
            method.GetDocumentationCommentId() is not (
                "M:System.String.Substring(System.Int32)" or
                "M:System.String.Substring(System.Int32,System.Int32)"))
        { return null; }
        var reads = new List<IrVarId>();
        if (ListPattern(list, value, block, depth, (slice, reads)) is not { } match)
        { return null; }
        var site = _context.Site(list);
        var matched = _builder!.CreateBlock("slice:matched");
        var missed = _builder.CreateBlock("slice:missed");
        var join = _builder.CreateBlock("slice:join");
        var result = _context.Temporary(_factory.BooleanType);
        if (reads.Count != 0)
        {
            var characters = _builder.CreateBlock("slice:characters");
            _builder.Branch(block, site, match.Shape, characters, missed);
            _builder.Havoc(characters, site, IrHavocKind.Variables, IrHavocOrigin.Approximation, [.. reads]);
            _builder.Branch(characters, site, match.Elements, matched, missed);
        }
        else
        { _builder.Branch(block, site, match.Shape, matched, missed); }
        var start = _factory.Integer(list.Patterns.Length - 1);
        SliceAllocation(slice, method, value, start, _factory.Length(value), matched);
        BindPatternLocal(slice, local, NonNullReference(slice, _factory.StringType, matched), matched);
        _builder.Assign(matched, site, result, _factory.Boolean(true));
        _builder.Goto(matched, site, join);
        BindPatternLocal(slice, local, _factory.Null(_factory.StringType), missed);
        _builder.Assign(missed, site, result, _factory.Boolean(false));
        _builder.Goto(missed, site, join);
        return new(_factory.Variable(result), join, FrontendSubsetClassification.Exact);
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

    private (IOperation Value, bool FromEnd)? RangeBound(IOperation? end)
    {
        return end is IFlowCaptureReferenceOperation reference && _context.SliceCapture(reference.Id) is { } bound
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
