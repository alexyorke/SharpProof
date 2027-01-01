using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace SharpProof.Frontend;

internal sealed partial class RoslynTotalExpressionLowerer
{
    private TotalBodyValue? StackAllocation(IOperation operation, IrBlockId block, int depth)
    {
        var sized = operation.Syntax as StackAllocArrayCreationExpressionSyntax;
        var size = (sized?.Type as ArrayTypeSyntax)?.RankSpecifiers[0].Sizes[0];
        var initializer = sized?.Initializer ?? (operation.Syntax as ImplicitStackAllocArrayCreationExpressionSyntax)?.Initializer;
        var elements = initializer?.Expressions ?? default;
        var children = operation.ChildOperations.ToArray();
        if (!AllowOpaqueCalls || RootBody?.Invoke() == false || InConstructionInitializer?.Invoke() == true ||
            operation is not { Type: INamedTypeSymbol { Arity: 1 } span,
                Syntax: StackAllocArrayCreationExpressionSyntax or ImplicitStackAllocArrayCreationExpressionSyntax } ||
            children.Length != elements.Count + 1)
        { return null; }
        var limit = CSharpOperationSemantics.TryGetRectangularArrayElementWidth(span.TypeArguments[0], out var bytes)
            ? int.MaxValue / bytes : 0;
        for (var index = 0; index < children.Length; index++)
        {
            var child = children[index];
            var written = index == 0 ? size : elements[index - 1];
            while (written is ParenthesizedExpressionSyntax parenthesized)
            { written = parenthesized.Expression; }
            if (written is null or OmittedArraySizeExpressionSyntax
                ? child is not { IsImplicit: true, ConstantValue: { HasValue: true, Value: int inferred } } || inferred != elements.Count
                : child.Syntax != written)
            { return Approximate(operation, block, FrontendAbstention.UnsupportedOperationKind); }
            var lowered = LowerBodyValue(child, block, depth + 1);
            if (!lowered.Classification.IsExact)
            { return Approximate(operation, lowered.Continuation, lowered.Classification.Abstention); }
            block = lowered.Continuation;
            if (index == 0)
            {
                var count = _factory.Cast(_factory.IntegerType, lowered.Value);
                var outside = Outside(count, _factory.Integer(0), _factory.Integer(limit));
                block = ApplyFaults(operation, [new(IrExceptionKind.Unknown, And(outside, Unknown(operation, block)))], block);
            }
        }
        return new(Unknown(operation, block, _context.Type(span)), block, FrontendSubsetClassification.Exact);
    }
}
