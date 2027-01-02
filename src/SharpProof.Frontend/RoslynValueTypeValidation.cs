namespace SharpProof.Frontend;

internal static class RoslynValueTypeValidation
{
    internal static IrTypeId ResolveConstantType(
        RoslynTypeMapper mapper, ITypeSymbol? sourceType, ITypeSymbol? specializedSourceType)
    {
        var specialized = mapper.TypeSpecializer(specializedSourceType);
        if (sourceType?.TypeKind == TypeKind.Error ||
            !CSharpOperationSemantics.IsValueDomain(specialized) ||
            CSharpOperationSemantics.IsOpaqueDomain(specialized) ||
            specialized is IArrayTypeSymbol { ElementType: var element } &&
                CSharpOperationSemantics.IsPointerType(element))
        { throw new FrontendLoweringRejectionException(FrontendAbstention.UnsupportedType); }

        var type = mapper.GetTypeId(specializedSourceType);
        if (sourceType is { IsValueType: true, SpecialType: SpecialType.None })
        { throw new FrontendLoweringRejectionException(FrontendAbstention.UnsupportedType); }
        return type;
    }

    internal static IrTerm LocalStorageDefault(
        IrFactory factory, ITypeSymbol sourceType, IrVarId variable)
    {
        RepositoryParameterGuard.ThrowIfInvalid(variable.IsDefault, nameof(variable));
        factory = RepositoryParameterGuard.NotNull(factory, nameof(factory));
        if (!CSharpOperationSemantics.IsValueDomain(sourceType))
        { throw new FrontendLoweringRejectionException(FrontendAbstention.UnsupportedType); }
        var type = factory.GetVariableInfo(variable).Type;
        return CSharpOperationSemantics.DefaultValue(factory, type);
    }
}
