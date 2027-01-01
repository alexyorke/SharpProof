namespace SharpProof.Frontend;

internal static partial class CSharpOperationSemantics
{
    internal static bool IsIntegralConvert(IMethodSymbol method)
    {
        method = RepositoryParameterGuard.NotNull(method, nameof(method));
        return method is { IsStatic: true, Arity: 0, Parameters.Length: 1 } &&
            method.ContainingType is { MetadataName: "Convert", ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true } } &&
            IsFrameworkCollectionMember(method) && IsComparisonIntegerType(method.ReturnType) &&
            method.Name == "To" + method.ReturnType.MetadataName &&
            method.Parameters[0].RefKind == RefKind.None &&
            (IsComparisonIntegerType(method.Parameters[0].Type) ||
                method.Parameters[0].Type.SpecialType == SpecialType.System_Boolean && method.ReturnType.SpecialType != SpecialType.System_Char);
    }

    internal static TotalScalarRule IntegralConvert(IrFactory factory, IrTerm value, IrTypeId target)
    {
        factory = RepositoryParameterGuard.NotNull(factory, nameof(factory));
        value = RepositoryParameterGuard.NotNull(value, nameof(value));
        return factory.GetTypeInfo(value.Type).Kind == IrTypeKind.Boolean
            ? Exact(factory.Conditional(value, factory.Integer(target, 1), factory.Integer(target, 0)))
            : ConvertInteger(factory, value, target, true);
    }
}
