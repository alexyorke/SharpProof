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
                IsImplicit: true, IsTryCast: false, OperatorMethod: null, Conversion: { IsUserDefined: false } conversion,
                Operand: IPropertyReferenceOperation
                {
                    IsImplicit: true, Property: { Name: "Current", ContainingType.SpecialType: SpecialType.System_Collections_IEnumerator }
                },
                Type: { } elementType
            } cast ||
            !(conversion.IsReference && (elementType.SpecialType == SpecialType.System_String ||
                    elementType is { TypeKind: TypeKind.Class or TypeKind.Interface, SpecialType: not SpecialType.System_Object }) ||
                !conversion.IsReference && cast.Syntax.Parent is CommonForEachStatementSyntax &&
                    elementType is { TypeKind: TypeKind.Struct, IsRefLikeType: false } &&
                    !CSharpOperationSemantics.IsScalar(elementType) && !CSharpOperationSemantics.IsModeledStruct(elementType) &&
                    CSharpOperationSemantics.ModeledNullableUnderlying(elementType) == null &&
                    CSharpOperationSemantics.IsValueDomain(elementType)) ||
            !IsArrayLoopElement(cast, elementType))
        { return null; }
        var current = LowerBodyValue(cast.Operand, block, depth + 1);
        if (!current.Classification.IsExact)
        { return Approximate(operation, current.Continuation, current.Classification.Abstention); }
        var element = _context.Temporary(_context.Type(elementType));
        _builder!.Havoc(current.Continuation, _context.Site(operation), IrHavocKind.Variables, IrHavocOrigin.Approximation, element);
        return new(_factory.Variable(element), current.Continuation, FrontendSubsetClassification.Exact);
    }

    private bool IsArrayLoopElement(IConversionOperation cast, ITypeSymbol elementType)
    {
        return cast.Syntax.Parent is CommonForEachStatementSyntax loop && _context.Compilation is { } compilation &&
            CompilationModelProvider.GetSemanticModel(compilation, loop.SyntaxTree).GetTypeInfo(loop.Expression).Type is IArrayTypeSymbol { IsSZArray: true } array &&
            SymbolEqualityComparer.Default.Equals(array.ElementType, elementType);
    }
}
