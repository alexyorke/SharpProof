namespace SharpProof.Frontend;

internal sealed partial class TotalLoweringContext
{
    internal static bool TryGetTaskLikeBuilder(IMethodSymbol method, out INamedTypeSymbol? builder)
    {
        method = RepositoryParameterGuard.NotNull(method, nameof(method));
        builder = null;
        if (!method.IsAsync || method.ReturnType is not INamedTypeSymbol { Arity: <= 1 } task)
        { return false; }

        // An override replaces the type attribute, even when the override itself is invalid.
        var attributes = HasMethodBuilder(method) ? method.GetAttributes() : task.GetAttributes();
        AttributeData? selected = null;
        foreach (var attribute in attributes)
        {
            if (!IsMethodBuilderAttribute(attribute))
            { continue; }
            if (selected != null)
            { return false; }
            selected = attribute;
        }
        if (selected is not { AttributeClass: { ContainingAssembly: { } core } attributeClass, ConstructorArguments.Length: 1 } ||
            !SymbolEqualityComparer.Default.Equals(core, core.GetTypeByMetadataName("System.Object")?.ContainingAssembly) ||
            !SymbolEqualityComparer.Default.Equals(attributeClass, core.GetTypeByMetadataName("System.Runtime.CompilerServices.AsyncMethodBuilderAttribute")) ||
            selected.ConstructorArguments[0].Value is not INamedTypeSymbol { TypeKind: TypeKind.Class or TypeKind.Struct } definition ||
            definition.Arity != task.Arity || task.Arity == 1 && !definition.IsUnboundGenericType)
        { return false; }

        builder = task.Arity == 0 ? definition : definition.ConstructedFrom.Construct(task.TypeArguments[0]);
        return true;
    }
}
