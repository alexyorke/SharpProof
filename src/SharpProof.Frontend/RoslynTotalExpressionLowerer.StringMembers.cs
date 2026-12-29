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
        var leaves = ImmutableArray.CreateBuilder<IOperation>();
        var handled = CollectSplicedOperands(operation.Value, depth, leaves);
        return ConcatenateLeaves(operation, leaves.ToImmutable(), block, depth, false, handled, old);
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
