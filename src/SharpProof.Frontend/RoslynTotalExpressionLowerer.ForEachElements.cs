using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
using SharpProof.Frontend.Host;
using SharpProof.Ir;

namespace SharpProof.Frontend;

// `foreach (var k in a)` over a one-dimensional array of references. The control-flow graph reads the array through its
// non-generic enumerator and casts each `Current` to the loop variable's type with a conversion the compiler generates
// itself. For an array that cast cannot fail: the element is an instance of the array's element type or null. The
// element is not the array's content, which the enumerator's unknown calls hide, so it is an unknown value of that type.
// A loop over a collection that is not an array (an `ArrayList`) casts a value that can have any type, and keeps its
// refusal, and so does a loop variable of another type than the array's element type.
// `foreach (var x in a)` and `foreach (var (a, b) in a)` over an array of
// structs unbox each `Current` to the element's type, which cannot fail either:
// each element of the array has that exact type (or is null for a nullable struct).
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
