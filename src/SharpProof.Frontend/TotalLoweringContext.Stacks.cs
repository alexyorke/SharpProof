namespace SharpProof.Frontend;

internal static partial class CSharpOperationSemantics
{
    internal static bool IsStackStateDeclaration(ISymbol symbol)
    {
        symbol = RepositoryParameterGuard.NotNull(symbol, nameof(symbol));
        var method = symbol as IMethodSymbol ?? (symbol as IPropertySymbol)?.GetMethod;
        if (method == null || method.IsStatic || method.IsVirtual || !IsFrameworkCollectionMember(method) ||
            !IsFrameworkLifoStackType(method.ContainingType))
        { return false; }
        var element = method.ContainingType.TypeArguments[0];
        if (symbol is IPropertySymbol property)
        { return property.Name == "Count" && property.Parameters.IsEmpty && property.Type.SpecialType == SpecialType.System_Int32; }
        if (method.MethodKind == MethodKind.Constructor)
        { return IsParameterlessOrIntCapacityConstructor(method); }
        if (method.AssociatedSymbol is IPropertySymbol associated)
        { return IsStackStateDeclaration(associated); }
        return method.Name == "Push" && method.ReturnsVoid && method.Parameters.Length == 1 &&
                method.Parameters[0].RefKind == RefKind.None && SymbolEqualityComparer.Default.Equals(method.Parameters[0].Type, element) ||
            method.Name == "Pop" && method.Parameters.IsEmpty &&
                SymbolEqualityComparer.Default.Equals(method.ReturnType, element);
    }

    internal static bool IsStackStateMember(IMethodSymbol method, ITypeSymbol? knownElement = null)
    {
        method = RepositoryParameterGuard.NotNull(method, nameof(method));
        return IsStackStateDeclaration(method.AssociatedSymbol ?? method) && !method.IsStatic &&
            method.ContainingType is { TypeArguments.Length: 1 } type &&
            (method.MethodKind == MethodKind.Constructor || method.AssociatedSymbol is IPropertySymbol { Name: "Count" } ||
                IsValueDomain(knownElement ?? type.TypeArguments[0]));
    }
}

internal sealed partial class TotalLoweringContext
{
    internal static bool IsStackReceiverType(ITypeSymbol? type)
    {
        return CSharpOperationSemantics.IsFrameworkLifoStackType(type);
    }
}
