using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace SharpProof.Frontend;

internal sealed partial class RoslynTotalExpressionLowerer
{
    private static bool AdmitStringAppend(IOperation operation)
    {
        return operation is ICompoundAssignmentOperation compound && CSharpOperationSemantics.IsStringAppend(compound);
    }

    private TotalBodyValue AppendString(ICompoundAssignmentOperation operation, IrTerm old, IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        return AppendStringValue(operation, old, block, depth);
    }

    private TotalBodyValue AppendStringValue(ICompoundAssignmentOperation operation, IrTerm old, IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        if (operation.Value is IInterpolatedStringOperation { ConstantValue.HasValue: false } interpolated &&
            CSharpOperationSemantics.StringOnlyInterpolationOperands(interpolated) is { IsDefault: false } &&
            interpolated.Parts.Length > 4 && !LacksInterpolationHandler(interpolated))
        {
            var appended = LowerInterpolatedString(interpolated, block, depth + 1);
            return appended.Classification.IsExact
                ? CaptureStringConcatenation(operation, [old, appended.Value], appended.Continuation)
                : appended;
        }
        var leaves = ImmutableArray.CreateBuilder<IOperation>();
        var handled = CollectSplicedOperands(operation.Value, depth, leaves);
        return ConcatenateLeaves(operation, leaves.ToImmutable(), block, depth, false, handled, old);
    }

    private TotalBodyValue LowerStringStaticSpanCall(IInvocationOperation invocation, IArgumentOperation spanArgument,
        ICollectionExpressionOperation elements, IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        var values = ImmutableArray.CreateBuilder<IrTerm>(invocation.Arguments.Length - 1 + elements.Elements.Length);
        var ordered = OrderOpaqueArguments(invocation.Arguments);
        for (var step = 0; step < invocation.Arguments.Length; step++)
        {
            var argument = invocation.Arguments[ordered == null ? step : ordered[step]];
            if (argument == spanArgument)
            {
                foreach (var element in elements.Elements)
                {
                    var lowered = element is IConversionOperation boxing &&
                            CSharpOperationSemantics.IsImplicitOpaqueBoxing(boxing, _context.Compilation)
                        ? LowerOpaqueBoxing(element, boxing, block, depth)
                        : LowerBodyValue(CSharpOperationSemantics.OpaqueArgument(element), block, depth + 1);
                    if (!lowered.Classification.IsExact)
                    { return Approximate(invocation, lowered.Continuation, lowered.Classification.Abstention); }
                    block = lowered.Continuation;
                    values.Add(Pin(element, lowered.Value, block));
                }
                continue;
            }
            var loweredArgument = LowerBodyValue(CSharpOperationSemantics.OpaqueArgument(argument.Value), block, depth + 1);
            if (!loweredArgument.Classification.IsExact)
            { return Approximate(invocation, loweredArgument.Continuation, loweredArgument.Classification.Abstention); }
            block = loweredArgument.Continuation;
            values.Add(Pin(argument.Value, loweredArgument.Value, block));
        }
        return EmitOpaqueCall(invocation, invocation.TargetMethod, values.MoveToImmutable(), block, null, IrOpaqueCallEffects.All);
    }

    private TotalBodyValue? PinIndexerArguments(IOperation operation, ImmutableArray<IArgumentOperation> arguments,
        ref IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        foreach (var argument in arguments.OrderBy(static argument => argument.Syntax.SpanStart))
        {
            _context.ReleaseOperand(argument.Value);
            var lowered = LowerBodyValue(argument.Value, block, depth + 1);
            if (!lowered.Classification.IsExact)
            { return Approximate(operation, lowered.Continuation, lowered.Classification.Abstention); }
            _context.PinOperand(argument.Value, Pin(argument.Value, lowered).Value);
            block = lowered.Continuation;
        }
        return null;
    }

    private static bool HasPlainArguments(ImmutableArray<IArgumentOperation> arguments)
    {
        return arguments.All(static argument => argument is { ArgumentKind: ArgumentKind.Explicit, Parameter.RefKind: RefKind.None });
    }
}
