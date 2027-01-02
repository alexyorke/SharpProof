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

    private static bool IsLinearCollectionStateMember(IMethodSymbol method, bool isQueue, ITypeSymbol? knownElement)
    {
        method = RepositoryParameterGuard.NotNull(method, nameof(method));
        var isType = isQueue ? IsFrameworkFifoQueueType(method.ContainingType) : IsFrameworkLifoStackType(method.ContainingType);
        if (!IsFrameworkCollectionMember(method) || method.IsStatic || method.IsVirtual || !isType ||
            method.ContainingType is not { TypeArguments.Length: 1 } type)
        { return false; }
        var element = type.TypeArguments[0];
        var isCount = method.MethodKind == MethodKind.PropertyGet &&
            method.AssociatedSymbol is IPropertySymbol { Name: "Count", Parameters.IsEmpty: true, Type.SpecialType: SpecialType.System_Int32 };
        var isCtor = method.MethodKind == MethodKind.Constructor;
        var isMember = isCount || isCtor && IsParameterlessOrIntCapacityConstructor(method) ||
            method.Name == (isQueue ? "Enqueue" : "Push") && method.ReturnsVoid && method.Parameters.Length == 1 &&
                method.Parameters[0].RefKind == RefKind.None && SymbolEqualityComparer.Default.Equals(method.Parameters[0].Type, element) ||
            method.Name == (isQueue ? "Dequeue" : "Pop") && method.Parameters.IsEmpty &&
                SymbolEqualityComparer.Default.Equals(method.ReturnType, element);
        return isMember && (isCtor || isCount || IsAdmittedReferenceReturnType(knownElement ?? element));
    }
}

internal sealed partial class TotalLoweringContext
{
    internal static bool IsStackReceiverType(ITypeSymbol? type) => CSharpOperationSemantics.IsFrameworkLifoStackType(type);
    internal static bool IsQueueReceiverType(ITypeSymbol? type) => CSharpOperationSemantics.IsFrameworkFifoQueueType(type);
}
