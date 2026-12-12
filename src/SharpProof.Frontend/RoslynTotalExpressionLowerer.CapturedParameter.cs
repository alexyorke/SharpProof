using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace SharpProof.Frontend;

internal sealed partial class RoslynTotalExpressionLowerer
{
    // A member of a class with a primary constructor reads one of its parameters
    // from storage the compiler adds to the class. The constructor ran before
    // the member, and any member may have assigned the parameter since, so what
    // the read yields is unconstrained, as a field read the IR does not model
    // is. Two reads of one parameter are not related, which loses precision and
    // nothing else: a proof holds for every value the storage could hold, and a
    // counterexample that consumes the value cannot be replayed, so it is
    // reported as unknown. Only a read is admitted. An assignment, an increment,
    // or a reference to the parameter could change what the next read yields,
    // so each stays refused where it occurs.
    private TotalBodyValue? CapturedPrimaryParameter(IParameterReferenceOperation read, IrBlockId block)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        var parameter = read.Parameter;
        if (UnconstrainedReadAdmitted?.Invoke() == false || _context.ReadsParameter(parameter) || parameter.RefKind != RefKind.None || !IsValueUse(read) ||
            parameter.ContainingSymbol is not IMethodSymbol { MethodKind: MethodKind.Constructor, IsStatic: false } constructor ||
            constructor.ContainingType is not { TypeKind: TypeKind.Class } declaring ||
            constructor.DeclaringSyntaxReferences.Length != 1 || constructor.DeclaringSyntaxReferences[0].GetSyntax() is not TypeDeclarationSyntax ||
            _context.Target.ContainingType is not { } owner ||
            !SymbolEqualityComparer.Default.Equals(declaring.OriginalDefinition, owner.OriginalDefinition) ||
            !(parameter.Type.TypeKind is TypeKind.Class or TypeKind.Interface || parameter.Type.SpecialType == SpecialType.System_String ||
                CSharpOperationSemantics.IsScalar(parameter.Type)))
        { return null; }
        var value = _context.Temporary(_context.Type(parameter.Type));
        _builder!.Havoc(block, _context.Site(read), IrHavocKind.Variables, IrHavocOrigin.Approximation, value);
        return new(_factory.Variable(value), block, FrontendSubsetClassification.Exact);
    }

    // Whether the reference only supplies a value. A parent the flow graph did
    // not keep is not known to.
    private bool IsValueUse(IParameterReferenceOperation read)
    {
        return read.Parent switch
        {
            null => false,
            ISimpleAssignmentOperation assignment => !assignment.IsRef && assignment.Value == read,
            ICompoundAssignmentOperation compound => compound.Value == read,
            ICoalesceAssignmentOperation coalesce => coalesce.Value == read,
            IDeconstructionAssignmentOperation deconstruction => deconstruction.Value == read,
            IIncrementOrDecrementOperation or IAddressOfOperation or ITupleOperation => false,
            IArgumentOperation argument => argument.Parameter is { RefKind: RefKind.None },
            IVariableInitializerOperation initializer => initializer.Parent is IVariableDeclaratorOperation { Symbol.RefKind: RefKind.None },
            IReturnOperation => !_context.Target.ReturnsByRef && !_context.Target.ReturnsByRefReadonly,
            IConditionalOperation { IsRef: true } => false,
            _ => true
        };
    }
}
