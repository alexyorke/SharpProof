using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
using SharpProof.Ir;

namespace SharpProof.Frontend;

// A `stackalloc` that becomes a Span<T> or a ReadOnlySpan<T>, in the verified
// body. Roslyn gives it no operation of its own, only one without a public
// kind over the length and the initializer elements. Those evaluate in order.
// The result is an unknown span over memory the IR does not model, so no
// length or element is known, and a store through it may change any memory.
// It allocates nothing on the heap. A length that is not a constant may be
// negative, which may throw. A `stackalloc` that becomes a pointer stays
// unsupported.
internal sealed partial class RoslynTotalExpressionLowerer
{
    private TotalBodyValue? StackAllocation(IOperation operation, IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        if (!AllowOpaqueCalls || RootBody?.Invoke() == false || InConstructionInitializer?.Invoke() == true ||
            operation is not { Kind: OperationKind.None, Type: INamedTypeSymbol { Arity: 1 } span })
        { return null; }
        ExpressionSyntax? length;
        InitializerExpressionSyntax? initializer;
        switch (operation.Syntax)
        {
            case StackAllocArrayCreationExpressionSyntax { Type: ArrayTypeSyntax { RankSpecifiers.Count: 1 } array } sized
                when array.RankSpecifiers[0].Sizes.Count == 1:
                var size = array.RankSpecifiers[0].Sizes[0];
                length = size is OmittedArraySizeExpressionSyntax ? null : size;
                initializer = sized.Initializer;
                break;
            case ImplicitStackAllocArrayCreationExpressionSyntax inferred:
                length = null;
                initializer = inferred.Initializer;
                break;
            default:
                return null;
        }
        var compilation = _context.Compilation ?? operation.SemanticModel?.Compilation;
        if (!CSharpOperationSemantics.IsBoundFrameworkType(span, "System.Span`1", compilation) &&
            !CSharpOperationSemantics.IsBoundFrameworkType(span, "System.ReadOnlySpan`1", compilation))
        { return null; }
        // Every written expression must be a child, or its effects would be lost.
        var children = operation.ChildOperations.ToArray();
        var lengthValue = length == null ? null : ChildFor(children, length);
        if (length != null && lengthValue == null ||
            initializer != null && initializer.Expressions.Any(element => ChildFor(children, element) == null))
        { return null; }
        var current = block;
        foreach (var child in children)
        {
            var lowered = LowerBodyValue(child, current, depth + 1);
            if (!lowered.Classification.IsExact)
            { return Approximate(operation, lowered.Continuation, lowered.Classification.Abstention); }
            current = lowered.Continuation;
        }
        if (lengthValue != null && lengthValue.ConstantValue is not { HasValue: true, Value: int and >= 0 })
        {
            current = ApplyRule(operation, new TotalScalarRule(_factory.Boolean(true),
                [new(IrExceptionKind.Unknown, Unknown(operation, current))], FrontendSubsetClassification.Exact), current).Continuation;
        }
        return Capture(operation, new(Unknown(operation, current, _context.Type(span)), current, FrontendSubsetClassification.Exact));
    }

    private static IOperation? ChildFor(IOperation[] children, ExpressionSyntax written)
    {
        while (written is ParenthesizedExpressionSyntax parenthesized)
        { written = parenthesized.Expression; }
        return Array.Find(children, child => child.Syntax == written);
    }
}
