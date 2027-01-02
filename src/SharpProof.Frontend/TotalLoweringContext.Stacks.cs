namespace SharpProof.Frontend;

internal static partial class CSharpOperationSemantics
{
    internal static bool IsStackStateDeclaration(ISymbol symbol)
    {
        symbol = RepositoryParameterGuard.NotNull(symbol, nameof(symbol));
        var method = symbol as IMethodSymbol ?? (symbol as IPropertySymbol)?.GetMethod;
        return method != null && IsLinearCollectionStateMember(method, isQueue: false, knownElement: null);
    }

    internal static bool IsStackStateMember(IMethodSymbol method, ITypeSymbol? knownElement = null)
        => IsLinearCollectionStateMember(method, isQueue: false, knownElement);

    internal static bool IsQueueStateMember(IMethodSymbol method, ITypeSymbol? knownElement = null)
        => IsLinearCollectionStateMember(method, isQueue: true, knownElement);

    internal static bool IsLinearCollectionStateMember(IMethodSymbol method, bool isQueue, ITypeSymbol? knownElement)
    {
        method = RepositoryParameterGuard.NotNull(method, nameof(method));
        var isCount = method.MethodKind == MethodKind.PropertyGet &&
            method.AssociatedSymbol is IPropertySymbol { Name: "Count", Parameters.IsEmpty: true, Type.SpecialType: SpecialType.System_Int32 };
        var isCtor = method.MethodKind == MethodKind.Constructor;
        return IsFrameworkCollectionMember(method) && !method.IsStatic && !method.IsVirtual &&
            (isQueue ? IsFrameworkFifoQueueType(method.ContainingType) : IsFrameworkLifoStackType(method.ContainingType)) &&
            method.ContainingType is { TypeArguments.Length: 1 } type &&
            (isCount || isCtor && IsParameterlessOrIntCapacityConstructor(method) ||
                method.ReturnsVoid && method.Parameters.Length == 1 && method.Parameters[0].RefKind == RefKind.None &&
                SymbolEqualityComparer.Default.Equals(method.Parameters[0].Type, type.TypeArguments[0]) ||
                method.Parameters.IsEmpty && SymbolEqualityComparer.Default.Equals(method.ReturnType, type.TypeArguments[0]) ||
                method.ReturnsVoid && method.Parameters.IsEmpty && method.Name == "Clear") &&
            (isCtor || isCount || IsAdmittedReferenceReturnType(knownElement ?? type.TypeArguments[0]));
    }
}

internal sealed partial class TotalLoweringContext
{
    internal static bool IsStackReceiverType(ITypeSymbol? type) => CSharpOperationSemantics.IsFrameworkLifoStackType(type);
    internal static bool IsQueueReceiverType(ITypeSymbol? type) => CSharpOperationSemantics.IsFrameworkFifoQueueType(type);
}
