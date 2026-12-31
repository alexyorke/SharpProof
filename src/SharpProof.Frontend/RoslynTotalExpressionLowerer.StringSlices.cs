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
            access.Instance.Type?.SpecialType != SpecialType.System_String)
        { return null; }
        var range = access.Argument as IRangeOperation;
        ImmutableArray<IOperation?> ends = range != null ? [range.LeftOperand, range.RightOperand] : [access.Argument];
        var written = ends.Select(StringSliceBound).ToImmutableArray();
        if (ends.Zip(written, static (end, bound) => end != null && bound == null).Any(static unknown => unknown) ||
            range == null && written[0] is not { FromEnd: true })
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
        if (range == null)
        { return SliceCharacter(access, receiver.Value, values[0]!, length, block); }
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
        block = SliceAllocation(access, access.IndexerSymbol, receiver.Value, start, end, block);
        var target = _context.Temporary(_factory.StringType);
        _builder!.Havoc(block, _context.Site(access), IrHavocKind.Variables, IrHavocOrigin.Approximation, target);
        var made = _factory.Variable(target);
        return Capture(access, new(_factory.Conditional(_factory.Binary(IrBinaryOperator.Equal, made, _factory.Null(made.Type)),
            _factory.String(""), made), block, FrontendSubsetClassification.Exact));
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
                "M:System.String.Substring(System.Int32,System.Int32)") ||
            StringListPattern(list, value, block, depth, slice) is not { } lengthMatches)
        { return null; }
        var site = _context.Site(list);
        var matched = _builder!.CreateBlock("slice:matched");
        var missed = _builder.CreateBlock("slice:missed");
        var join = _builder.CreateBlock("slice:join");
        var result = _context.Temporary(_factory.BooleanType);
        if (list.Patterns.Any(static item => item is not (IDiscardPatternOperation or ISlicePatternOperation)))
        {
            var characters = _builder.CreateBlock("slice:characters");
            _builder.Branch(block, site, lengthMatches, characters, missed);
            _builder.Branch(characters, site, Unknown(list, characters, _factory.BooleanType), matched, missed);
        }
        else
        { _builder.Branch(block, site, lengthMatches, matched, missed); }
        var start = _factory.Integer(list.Patterns.Length - 1);
        SliceAllocation(slice, method, value, start, _factory.Length(value), matched);
        BindPatternLocal(slice, local, NonNullString(slice, matched), matched);
        _builder.Assign(matched, site, result, _factory.Boolean(true));
        _builder.Goto(matched, site, join);
        BindPatternLocal(slice, local, _factory.Null(_factory.StringType), missed);
        _builder.Assign(missed, site, result, _factory.Boolean(false));
        _builder.Goto(missed, site, join);
        return new(_factory.Variable(result), join, FrontendSubsetClassification.Exact);
    }

    private TotalBodyValue SliceCharacter(IImplicitIndexerReferenceOperation access, IrTerm receiver, IrTerm back, IrTerm length,
        IrBlockId block)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        var guard = CSharpOperationSemantics.ElementGuard(_factory, receiver, null, Outside(back, _factory.Integer(1), length));
        block = ApplyGuard(access, guard, block);
        var value = _context.Temporary(_context.Type(access.Type));
        _builder!.Havoc(block, _context.Site(access), IrHavocKind.Variables, IrHavocOrigin.Approximation, value);
        return new(_factory.Variable(value), block, FrontendSubsetClassification.Exact);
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
                OperatorMethod:
                {
                    Name: "op_Implicit",
                    ContainingType:
                    {
                        MetadataName: "Index", ContainingType: null,
                        ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true }
                    }
                },
                Operand.Type.SpecialType: SpecialType.System_Int32
            } converted => (converted.Operand, false),
            _ => null
        };
    }
}
