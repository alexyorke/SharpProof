using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace SharpProof.Frontend;

internal sealed partial class RoslynTotalExpressionLowerer
{
    private TotalBodyValue? CapturedPrimaryParameter(IParameterReferenceOperation read, IrBlockId block)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        var parameter = read.Parameter;
        if (_context.ReadsParameter(parameter) || parameter.RefKind != RefKind.None || !IsValueUse(read) ||
            parameter.ContainingSymbol is not IMethodSymbol { MethodKind: MethodKind.Constructor, IsStatic: false } constructor ||
            constructor.ContainingType is not { TypeKind: TypeKind.Class or TypeKind.Struct } declaring ||
            constructor.DeclaringSyntaxReferences.Length != 1 || constructor.DeclaringSyntaxReferences[0].GetSyntax() is not TypeDeclarationSyntax ||
            _context.Target.ContainingType is not { } owner ||
            !SymbolEqualityComparer.Default.Equals(declaring.OriginalDefinition, owner.OriginalDefinition) ||
            !(CSharpOperationSemantics.IsReferenceDomain(parameter.Type) || CSharpOperationSemantics.IsScalar(parameter.Type) ||
                CSharpOperationSemantics.IsFloatingPoint(parameter.Type) ||
                CSharpOperationSemantics.IsAdmittedArray(parameter.Type) ||
                parameter.Type.TypeKind == TypeKind.Dynamic ||
                parameter.Type is ITypeParameterSymbol { AllowsRefLikeType: false } ||
                parameter.Type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T }))
        { return null; }
        var value = _context.Temporary(_context.Type(parameter.Type));
        _builder!.Havoc(block, _context.StateReadSite(read), IrHavocKind.Variables, IrHavocOrigin.Approximation, value);
        return new(_factory.Variable(value), block, FrontendSubsetClassification.Exact);
    }

    internal static bool ReturnsByRefOrReadonly(IMethodSymbol method)
    { return method.ReturnsByRef || method.ReturnsByRefReadonly; }

    // Pinned Roslyn 4.14.0 (Directory.Packages.props): RefKind = None|Ref|Out|In|RefReadOnly|RefReadOnlyParameter,
    // read-only = In|RefReadOnlyParameter; negation form keeps field-only RefReadOnly admitted as before.
    internal static bool IsRefOrReadOnlyParameter(RefKind kind)
    { return kind == RefKind.Ref || kind.IsReadOnlyParameter(); }

    internal static bool IsWritableRefParameter(RefKind kind)
    { return kind != RefKind.None && !kind.IsReadOnlyParameter(); }

    // A tuple component inherits the use of the whole tuple. In particular,
    // a deconstruction target consumes locations while its source reads values.
    private bool IsValueUse(IOperation read)
    { return IsValueUse(read, _context.Target); }

    private static bool IsValueUse(IOperation read, IMethodSymbol owner)
    {
        while (read.Parent is ITupleOperation or IParenthesizedOperation)
        { read = read.Parent; }
        var parent = read.Parent;
        return !(parent is IAssignmentOperation assignment && (assignment.Target == read || assignment is ISimpleAssignmentOperation { IsRef: true })) &&
            parent is not (IIncrementOrDecrementOperation or IAddressOfOperation or IConditionalOperation { IsRef: true }) &&
            !(parent is IArgumentOperation argument && argument.Parameter is not { RefKind: RefKind.None }) &&
            !(parent is IVariableInitializerOperation initializer && initializer.Parent is not IVariableDeclaratorOperation { Symbol.RefKind: RefKind.None }) &&
            (parent is not (null or IReturnOperation) || !ReturnsByRefOrReadonly(owner));
    }
}
