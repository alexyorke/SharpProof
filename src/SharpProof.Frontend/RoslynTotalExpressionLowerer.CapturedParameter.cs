using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace SharpProof.Frontend;

internal sealed partial class RoslynTotalExpressionLowerer
{
    // A member of a class or struct with a primary constructor reads one of its
    // parameters from storage the compiler adds to the type. The constructor
    // ran before the member, and any member may have assigned the parameter
    // since, so what the read yields is unconstrained, as a field read the IR
    // does not model is. Two reads of one parameter are not related, nor are
    // reads through two copies of a struct, which carry the same storage; that
    // loses precision and nothing else: a proof holds for every value the
    // storage could hold, and a counterexample that consumes the value cannot
    // be replayed, so it is reported as unknown. Only a read is admitted. An assignment, an increment,
    // or a reference to the parameter could change what the next read yields,
    // so each stays refused where it occurs.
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
                parameter.Type is ITypeParameterSymbol { AllowsRefLikeType: false } ||
                parameter.Type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T }))
        { return null; }
        var value = _context.Temporary(_context.Type(parameter.Type));
        _builder!.Havoc(block, _context.StateReadSite(read), IrHavocKind.Variables, IrHavocOrigin.Approximation, value);
        return new(_factory.Variable(value), block, FrontendSubsetClassification.Exact);
    }

    // Whether the reference only supplies a value. A read with no parent is the
    // value a block branches on or returns, which is a value unless the member
    // returns by reference. An assignment target, an increment, an address, a
    // tuple element, a ref or out argument, a ref local's initializer, a ref
    // return and a ref conditional all use the storage, not its value.
    private bool IsValueUse(IOperation read)
    {
        var parent = read.Parent;
        if (parent == null)
        { return !_context.Target.ReturnsByRef && !_context.Target.ReturnsByRefReadonly; }
        return !(parent is IAssignmentOperation assignment && (assignment.Target == read || assignment is ISimpleAssignmentOperation { IsRef: true })) &&
            parent is not (IIncrementOrDecrementOperation or IAddressOfOperation or ITupleOperation or IConditionalOperation { IsRef: true }) &&
            !(parent is IArgumentOperation argument && argument.Parameter is not { RefKind: RefKind.None }) &&
            !(parent is IVariableInitializerOperation initializer && initializer.Parent is not IVariableDeclaratorOperation { Symbol.RefKind: RefKind.None }) &&
            !(parent is IReturnOperation && (_context.Target.ReturnsByRef || _context.Target.ReturnsByRefReadonly));
    }
}
