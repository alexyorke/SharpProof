using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
using SharpProof.Frontend.Host;
using SharpProof.Ir;

namespace SharpProof.Frontend;

internal sealed partial class RoslynTotalExpressionLowerer
{
    private TotalBodyValue? ForEachArrayElement(IOperation operation, IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        if (operation is not IConversionOperation
            {
                IsImplicit: true, IsTryCast: false, OperatorMethod: null, Conversion.IsUserDefined: false,
                Operand: IPropertyReferenceOperation
                {
                    IsImplicit: true, Property: { Name: "Current", ContainingType.SpecialType: SpecialType.System_Collections_IEnumerator }
                },
                Syntax.Parent: CommonForEachStatementSyntax { AwaitKeyword.RawKind: 0 } loop,
                Type: { } elementType
            } cast || _context.Compilation is not { } compilation ||
            CompilationModelProvider.GetSemanticModel(compilation, loop.SyntaxTree).GetTypeInfo(loop.Expression).Type is not IArrayTypeSymbol array ||
            !CSharpOperationSemantics.IsVectorValue(array) || !SymbolEqualityComparer.Default.Equals(array.ElementType, elementType))
        { return null; }
        var current = LowerBodyValue(cast.Operand, block, depth + 1);
        if (!current.Classification.IsExact)
        { return Approximate(operation, current.Continuation, current.Classification.Abstention); }
        return new(Unknown(operation, current.Continuation, _context.Type(elementType)), current.Continuation, FrontendSubsetClassification.Exact);
    }
}
