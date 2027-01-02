namespace SharpProof.Frontend;

internal static class RoslynValueTypeValidation
{
    internal static IrTerm LocalStorageDefault(
        IrFactory factory, ITypeSymbol sourceType, IrVarId variable)
    {
        RepositoryParameterGuard.ThrowIfInvalid(variable.IsDefault, nameof(variable));
        factory = RepositoryParameterGuard.NotNull(factory, nameof(factory));
        if (!CSharpOperationSemantics.IsAdmittedReferenceReturnType(sourceType))
        { throw new FrontendLoweringRejectionException(FrontendAbstention.UnsupportedType); }
        var type = factory.GetVariableInfo(variable).Type;
        return CSharpOperationSemantics.DefaultValue(factory, type);
    }
}
