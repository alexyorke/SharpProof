using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
using SharpProof.Ir;

namespace SharpProof.Frontend;

internal sealed partial class RoslynTotalExpressionLowerer
{
    private TotalBodyValue? StackAllocation(IOperation operation, IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        var sized = operation.Syntax as StackAllocArrayCreationExpressionSyntax;
        var initializer = sized?.Initializer ?? (operation.Syntax as ImplicitStackAllocArrayCreationExpressionSyntax)?.Initializer;
        var size = sized?.Type is ArrayTypeSyntax array ? array.RankSpecifiers[0].Sizes[0] : null;
        var length = size is OmittedArraySizeExpressionSyntax ? null : size;
        var children = operation.ChildOperations.ToArray();
        var lengthValue = length == null ? null : ChildFor(children, length);
        if (!AllowOpaqueCalls || RootBody?.Invoke() == false || InConstructionInitializer?.Invoke() == true ||
            operation is not
            {
                Type: INamedTypeSymbol { Arity: 1 } span,
                Syntax: StackAllocArrayCreationExpressionSyntax or ImplicitStackAllocArrayCreationExpressionSyntax
            } ||
            length != null && lengthValue == null ||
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
