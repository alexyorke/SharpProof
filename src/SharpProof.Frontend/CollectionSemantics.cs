namespace SharpProof.Frontend;

internal enum CollectionOriginKind
{
    DefaultMap,
    DefaultMapOrigin,
    ExactSequence,
    DefaultSetOrigin
}

internal static partial class CSharpOperationSemantics
{
    internal static bool IsFrameworkAssembly(IAssemblySymbol? assembly)
    {
        if (assembly == null)
        { return false; }
        var identity = assembly.Identity;
        return MatchesFrameworkAssembly(identity, s_frameworkAssemblies) ||
            identity.Name is "System.Collections.Concurrent" or "System.ObjectModel" &&
            identity.PublicKeyToken.SequenceEqual(MicrosoftToken);
    }

    internal static bool IsSystemCollectionsGenericNamespace(INamespaceSymbol? ns)
    {
        return ns is
        {
            Name: "Generic",
            ContainingNamespace:
            {
                Name: "Collections",
                ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true }
            }
        };
    }

    internal static bool IsSystemCollectionsConcurrentNamespace(INamespaceSymbol? ns)
    {
        return ns is
        {
            Name: "Concurrent",
            ContainingNamespace:
            {
                Name: "Collections",
                ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true }
            }
        };
    }

    internal static bool IsFrameworkGenericInterface(ITypeSymbol? type, string metadataName, int arity)
    {
        return type is INamedTypeSymbol { TypeKind: TypeKind.Interface } named &&
            named.Arity == arity &&
            named.MetadataName == metadataName &&
            IsSystemCollectionsGenericNamespace(named.ContainingNamespace) &&
            IsFrameworkAssembly(named.ContainingAssembly);
    }

    internal static bool ImplementsFrameworkGenericInterface(INamedTypeSymbol type, string metadataName, int arity)
    {
        if (IsFrameworkGenericInterface(type, metadataName, arity))
        { return true; }
        foreach (var iface in type.AllInterfaces)
        {
            if (IsFrameworkGenericInterface(iface, metadataName, arity))
            { return true; }
        }
        return false;
    }

    // Sorted maps order keys with a comparer, and ordered maps are also lists.
    // Neither has the hashing state that the map model describes.
    internal static bool IsFrameworkKeyedMapType(ITypeSymbol? type)
    {
        return type is INamedTypeSymbol { TypeKind: TypeKind.Class, IsAbstract: false, Arity: 2 } named &&
            named.DeclaringSyntaxReferences.IsEmpty &&
            IsFrameworkAssembly(named.ContainingAssembly) &&
            ImplementsFrameworkGenericInterface(named, "IDictionary`2", 2) &&
            !ImplementsFrameworkGenericInterface(named, "IList`1", 1) &&
            HasDirectIntCapacityConstructor(named) &&
            HasDirectEqualityComparerConstructor(named) &&
            HasDirectVoidMember(named, "Add", 2) &&
            HasDirectBooleanMember(named, "ContainsKey", 1) &&
            HasDirectInt32CountProperty(named);
    }

    // A capacity constructor means the type owns its storage. Collection<T>
    // can wrap a caller's list, whose Count and Add run arbitrary code.
    internal static bool IsFrameworkSequenceType(ITypeSymbol? type)
    {
        return type is INamedTypeSymbol { TypeKind: TypeKind.Class, IsAbstract: false, Arity: 1 } named &&
            named.DeclaringSyntaxReferences.IsEmpty &&
            IsFrameworkAssembly(named.ContainingAssembly) &&
            ImplementsFrameworkGenericInterface(named, "IList`1", 1) &&
            HasDirectIntCapacityConstructor(named) &&
            HasDirectVoidMember(named, "Add", 1) &&
            HasDirectInt32CountProperty(named);
    }

    // The .NET Standard 2.0 HashSet has no capacity constructor.
    internal static bool IsFrameworkSetType(ITypeSymbol? type)
    {
        return type is INamedTypeSymbol { TypeKind: TypeKind.Class, IsAbstract: false, Arity: 1 } named &&
            named.DeclaringSyntaxReferences.IsEmpty &&
            IsFrameworkAssembly(named.ContainingAssembly) &&
            ImplementsFrameworkGenericInterface(named, "ISet`1", 1) &&
            HasDirectEqualityComparerConstructor(named) &&
            HasDirectBooleanMember(named, "Add", 1) &&
            HasDirectInt32CountProperty(named);
    }

    internal static bool IsFrameworkLifoStackType(ITypeSymbol? type)
    {
        return type is INamedTypeSymbol { TypeKind: TypeKind.Class, IsAbstract: false, Arity: 1 } named &&
            named.DeclaringSyntaxReferences.IsEmpty &&
            IsFrameworkAssembly(named.ContainingAssembly) &&
            HasDirectVoidMember(named, "Push", 1) &&
            HasDirectElementReturnMember(named, "Pop", 0) &&
            HasDirectInt32CountProperty(named);
    }

    internal static bool IsFrameworkFifoQueueType(ITypeSymbol? type)
    {
        return type is INamedTypeSymbol { TypeKind: TypeKind.Class, IsAbstract: false, Arity: 1 } named &&
            named.DeclaringSyntaxReferences.IsEmpty &&
            IsFrameworkAssembly(named.ContainingAssembly) &&
            HasDirectVoidMember(named, "Enqueue", 1) &&
            HasDirectElementReturnMember(named, "Dequeue", 0) &&
            HasDirectInt32CountProperty(named);
    }

    private static bool HasDirectInt32CountProperty(INamedTypeSymbol type)
    {
        foreach (var member in type.GetMembers("Count"))
        {
            if (member is IPropertySymbol { IsStatic: false, Parameters.IsEmpty: true, Type.SpecialType: SpecialType.System_Int32, GetMethod: not null })
            { return true; }
        }
        return false;
    }

    private static bool HasDirectVoidMember(INamedTypeSymbol type, string name, int parameterCount)
    {
        foreach (var member in type.GetMembers(name))
        {
            if (member is IMethodSymbol { IsStatic: false, ReturnsVoid: true } m && m.Parameters.Length == parameterCount)
            { return true; }
        }
        return false;
    }

    private static bool HasDirectBooleanMember(INamedTypeSymbol type, string name, int parameterCount)
    {
        foreach (var member in type.GetMembers(name))
        {
            if (member is IMethodSymbol { IsStatic: false, ReturnType.SpecialType: SpecialType.System_Boolean } m && m.Parameters.Length == parameterCount)
            { return true; }
        }
        return false;
    }

    private static bool HasDirectElementReturnMember(INamedTypeSymbol type, string name, int parameterCount)
    {
        foreach (var member in type.GetMembers(name))
        {
            if (member is IMethodSymbol { IsStatic: false } m && m.Parameters.Length == parameterCount &&
                SymbolEqualityComparer.Default.Equals(m.ReturnType, type.TypeArguments[0]))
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
        foreach (var ctor in type.InstanceConstructors)
        {
            if (ctor.DeclaredAccessibility == Accessibility.Public &&
                ctor.Parameters.Length == 1 && ctor.Parameters[0].RefKind == RefKind.None &&
                ctor.Parameters[0].Type.SpecialType == SpecialType.System_Int32)
            { return true; }
        }
        return false;
    }

    internal static bool IsParameterlessOrIntCapacityConstructor(IMethodSymbol method)
    {
        return method.MethodKind == MethodKind.Constructor && !method.IsStatic &&
            (method.Parameters.IsEmpty ||
                method.Parameters.Length == 1 && method.Parameters[0].RefKind == RefKind.None &&
                method.Parameters[0].Type.SpecialType == SpecialType.System_Int32);
    }
}
