using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace SharpProof.Frontend;

// A string `+=` whose target is a field, a property, an indexer or an array
// element. C# evaluates the receiver and the indices once, reads the old
// value, evaluates the right-hand side, concatenates, and stores. Each path
// that models the other compound operators on such a target holds what it
// evaluated and calls `AppendString` for the value to store.
internal sealed partial class RoslynTotalExpressionLowerer
{
    // Whether `operation` is a string `+=` this lowering admits. A callee that
    // holds one stays an unknown call when a retry refuses the extension, so
    // ask only where the answer is used.
    private bool AdmitStringAppend(IOperation operation)
    {
        return operation is ICompoundAssignmentOperation compound && CSharpOperationSemantics.IsStringAppend(compound) &&
            AdmitExtension(CalleeExtension.StringBuilding);
    }

    // `old` must be a value the right-hand side cannot change.
    private TotalBodyValue AppendString(ICompoundAssignmentOperation operation, IrTerm old, IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        var leaves = ImmutableArray.CreateBuilder<IOperation>();
        var handled = CollectSplicedOperands(operation.Value, depth, leaves);
        return ConcatenateLeaves(operation, leaves.ToImmutable(), block, depth, false, handled, old);
    }

    // The arguments of an indexer target, evaluated once and in source order,
    // where the getter and the setter both find them.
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

    // Every argument is written at the call, one for each by-value parameter.
    private static bool HasPlainArguments(ImmutableArray<IArgumentOperation> arguments)
    {
        return arguments.All(static argument => argument is { ArgumentKind: ArgumentKind.Explicit, Parameter.RefKind: RefKind.None });
    }
}
