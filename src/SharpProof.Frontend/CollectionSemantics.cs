namespace SharpProof.Frontend;

internal enum CollectionOriginKind
{
    DefaultMapOrigin,
    ExactSequence,
    DefaultSetOrigin
}

internal static partial class CSharpOperationSemantics
{
    internal static bool IsFrameworkAssembly(IAssemblySymbol? assembly)
    {
        return assembly != null && (MatchesFrameworkAssembly(assembly.Identity, s_frameworkAssemblies) ||
            assembly.Identity.Name is "System.Collections.Concurrent" or "System.ObjectModel" &&
            assembly.Identity.PublicKeyToken.SequenceEqual(MicrosoftToken));
    }

    internal static bool IsFrameworkGenericInterface(ITypeSymbol? type, string metadataName, int arity)
    {
        return type is INamedTypeSymbol { TypeKind: TypeKind.Interface } named &&
            named.Arity == arity &&
            named.MetadataName == metadataName &&
            MetadataTypeName.IsNamespace(named.ContainingNamespace, "System.Collections.Generic") &&
            IsFrameworkAssembly(named.ContainingAssembly);
    }

    internal static bool ImplementsFrameworkGenericInterface(INamedTypeSymbol type, string metadataName, int arity)
    {
        return IsFrameworkGenericInterface(type, metadataName, arity) ||
            type.AllInterfaces.Any(iface => IsFrameworkGenericInterface(iface, metadataName, arity));
    }

    // Sorted maps order keys with a comparer, and ordered maps are also lists.
    // Neither has the hashing state that the map model describes.
    internal static bool IsFrameworkKeyedMapType(ITypeSymbol? type)
    {
        return IsFrameworkCollectionShape(type, 2, static named =>
            ImplementsFrameworkGenericInterface(named, "IDictionary`2", 2) &&
            !ImplementsFrameworkGenericInterface(named, "IList`1", 1) &&
            HasDirectIntCapacityConstructor(named) &&
            HasDirectEqualityComparerConstructor(named) &&
            HasDirectVoidMember(named, "Add", 2) &&
            HasDirectBooleanMember(named, "ContainsKey", 1) &&
            HasDirectInt32CountProperty(named));
    }

    // A capacity constructor means the type owns its storage. Collection<T>
    // can wrap a caller's list, whose Count and Add run arbitrary code.
    internal static bool IsFrameworkSequenceType(ITypeSymbol? type)
    {
        return IsFrameworkCollectionShape(type, 1, static named =>
            ImplementsFrameworkGenericInterface(named, "IList`1", 1) &&
            HasDirectIntCapacityConstructor(named) &&
            HasDirectVoidMember(named, "Add", 1) &&
            HasDirectInt32CountProperty(named));
    }

    // The .NET Standard 2.0 HashSet has no capacity constructor.
    internal static bool IsFrameworkSetType(ITypeSymbol? type)
    {
        return IsFrameworkCollectionShape(type, 1, static named =>
            ImplementsFrameworkGenericInterface(named, "ISet`1", 1) &&
            HasDirectEqualityComparerConstructor(named) &&
            HasDirectBooleanMember(named, "Add", 1) &&
            HasDirectInt32CountProperty(named));
    }

    internal static bool IsFrameworkLifoStackType(ITypeSymbol? type)
    {
        return IsFrameworkCollectionShape(type, 1, static named =>
            HasDirectVoidMember(named, "Push", 1) &&
            HasDirectElementReturnMember(named, "Pop", 0) &&
            HasDirectInt32CountProperty(named));
    }

    internal static bool IsFrameworkFifoQueueType(ITypeSymbol? type)
    {
        return IsFrameworkCollectionShape(type, 1, static named =>
            HasDirectVoidMember(named, "Enqueue", 1) &&
            HasDirectElementReturnMember(named, "Dequeue", 0) &&
            HasDirectInt32CountProperty(named));
    }

    private static bool IsFrameworkCollectionShape(ITypeSymbol? type, int arity, Func<INamedTypeSymbol, bool> members)
    {
        return type is INamedTypeSymbol { TypeKind: TypeKind.Class, IsAbstract: false } named &&
            named.Arity == arity && named.DeclaringSyntaxReferences.IsEmpty &&
            IsFrameworkAssembly(named.ContainingAssembly) && members(named);
    }

    internal static bool HasDirectInt32CountProperty(INamedTypeSymbol type)
    {
        return type.GetMembers("Count").Any(member =>
            member is IPropertySymbol { IsStatic: false, Parameters.IsEmpty: true, Type.SpecialType: SpecialType.System_Int32, GetMethod: not null });
    }

    private static bool HasDirectVoidMember(INamedTypeSymbol type, string name, int parameterCount) =>
        HasDirectMember(type, name, method => method.ReturnsVoid && method.Parameters.Length == parameterCount);

    private static bool HasDirectBooleanMember(INamedTypeSymbol type, string name, int parameterCount) =>
        HasDirectMember(type, name, method => method.ReturnType.SpecialType == SpecialType.System_Boolean && method.Parameters.Length == parameterCount);

    private static bool HasDirectElementReturnMember(INamedTypeSymbol type, string name, int parameterCount) =>
        HasDirectMember(type, name, method => method.Parameters.Length == parameterCount &&
            SymbolEqualityComparer.Default.Equals(method.ReturnType, type.TypeArguments[0]));

    private static bool HasDirectMember(INamedTypeSymbol type, string name, Func<IMethodSymbol, bool> matches)
    {
        foreach (var member in type.GetMembers(name))
        {
            if (member is IMethodSymbol method && !method.IsStatic && matches(method))
            { return true; }
        }
        return false;
    }

    private static bool HasDirectEqualityComparerConstructor(INamedTypeSymbol type)
    {
        return type.InstanceConstructors.Any(constructor =>
            constructor.DeclaredAccessibility == Accessibility.Public && constructor.Parameters.Length == 1 &&
            IsEqualityComparerParameter(constructor.Parameters[0], type.TypeArguments[0]));
    }

    private static bool HasDirectIntCapacityConstructor(INamedTypeSymbol type)
    {
        return type.InstanceConstructors.Any(constructor =>
            constructor.DeclaredAccessibility == Accessibility.Public &&
            constructor.Parameters.Length == 1 && constructor.Parameters[0].RefKind == RefKind.None &&
            constructor.Parameters[0].Type.SpecialType == SpecialType.System_Int32);
    }

    internal static bool IsParameterlessOrIntCapacityConstructor(IMethodSymbol method)
    {
        return method.MethodKind == MethodKind.Constructor && !method.IsStatic &&
            (method.Parameters.IsEmpty ||
                method.Parameters.Length == 1 && method.Parameters[0].RefKind == RefKind.None &&
                method.Parameters[0].Type.SpecialType == SpecialType.System_Int32);
    }
}
