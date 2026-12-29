namespace SharpProof.Frontend;

internal static partial class CSharpOperationSemantics
{
    private const int MaximumInitializerCollectionSize = 1 << 16;

    private enum KeyComparison
    {
        Default,
        Ordinal,
        OrdinalIgnoreCase
    }

    private static readonly ImmutableHashSet<string> InitializerCollectionConstructors = ImmutableHashSet.Create(StringComparer.Ordinal,
        "M:System.Collections.Generic.List`1.#ctor", "M:System.Collections.Generic.List`1.#ctor(System.Int32)",
        "M:System.Collections.Generic.Queue`1.#ctor", "M:System.Collections.Generic.Queue`1.#ctor(System.Int32)",
        "M:System.Collections.Generic.Stack`1.#ctor", "M:System.Collections.Generic.Stack`1.#ctor(System.Int32)",
        "M:System.Collections.Generic.Dictionary`2.#ctor", "M:System.Collections.Generic.Dictionary`2.#ctor(System.Int32)",
        "M:System.Collections.Generic.Dictionary`2.#ctor(System.Collections.Generic.IEqualityComparer{`0})",
        "M:System.Collections.Generic.Dictionary`2.#ctor(System.Int32,System.Collections.Generic.IEqualityComparer{`0})",
        "M:System.Collections.Generic.HashSet`1.#ctor", "M:System.Collections.Generic.HashSet`1.#ctor(System.Int32)",
        "M:System.Collections.Generic.HashSet`1.#ctor(System.Collections.Generic.IEqualityComparer{`0})",
        "M:System.Collections.Generic.HashSet`1.#ctor(System.Int32,System.Collections.Generic.IEqualityComparer{`0})",
        "M:System.Collections.Concurrent.ConcurrentQueue`1.#ctor",
        "M:System.Collections.Concurrent.ConcurrentDictionary`2.#ctor",
        "M:System.Collections.Concurrent.ConcurrentDictionary`2.#ctor(System.Collections.Generic.IEqualityComparer{`0})");

    private const string ListAdd = "M:System.Collections.Generic.List`1.Add(`0)";
    private const string HashSetAdd = "M:System.Collections.Generic.HashSet`1.Add(`0)";
    private const string HashSetEnsureCapacity = "M:System.Collections.Generic.HashSet`1.EnsureCapacity(System.Int32)";
    private const string DictionaryAdd = "M:System.Collections.Generic.Dictionary`2.Add(`0,`1)";
    private const string DictionaryIndexer = "P:System.Collections.Generic.Dictionary`2.Item(`0)";
    private const string ReadOnlyDictionaryCtor =
        "M:System.Collections.ObjectModel.ReadOnlyDictionary`2.#ctor(System.Collections.Generic.IDictionary{`0,`1})";
    private const string ImmutableHashSetCreateSingle =
        "M:System.Collections.Immutable.ImmutableHashSet.Create``1(System.Collections.Generic.IEqualityComparer{``0},``0)";
    private const string ImmutableHashSetCreateArray =
        "M:System.Collections.Immutable.ImmutableHashSet.Create``1(System.Collections.Generic.IEqualityComparer{``0},``0[])";
    private const string ImmutableHashSetCreateSpan =
        "M:System.Collections.Immutable.ImmutableHashSet.Create``1(System.Collections.Generic.IEqualityComparer{``0},System.ReadOnlySpan{``0})";
    private const string ImmutableHashSetCreateEmpty =
        "M:System.Collections.Immutable.ImmutableHashSet.Create``1(System.Collections.Generic.IEqualityComparer{``0})";

    private static readonly ImmutableHashSet<string> ImmutableEmptyCollectionTypes = ImmutableHashSet.Create(StringComparer.Ordinal,
        "System.Collections.Immutable.ImmutableArray`1",
        "System.Collections.Immutable.ImmutableList`1",
        "System.Collections.Immutable.ImmutableHashSet`1",
        "System.Collections.Immutable.ImmutableDictionary`2",
        "System.Collections.Immutable.ImmutableQueue`1",
        "System.Collections.Immutable.ImmutableStack`1");

    internal static bool IsCallbackFreeEmptyCollectionExpression(ICollectionExpressionOperation collection)
    {
        collection = RepositoryParameterGuard.NotNull(collection, nameof(collection));
        return collection is
        {
            Elements.IsEmpty: true,
            Type: INamedTypeSymbol { TypeArguments.IsEmpty: false } type,
            ConstructMethod: { MethodKind: MethodKind.Constructor, Parameters.IsEmpty: true } constructor
        } &&
            IsInitializerCollectionMember(constructor) &&
            InitializerCollectionConstructors.Contains(constructor.OriginalDefinition.GetDocumentationCommentId() ?? "") &&
            IsBoundFrameworkType(type, MetadataFullName(type.OriginalDefinition), collection.SemanticModel?.Compilation);
    }

    internal static bool IsImmutableEmptyCollection(IFieldReferenceOperation reference, out INamedTypeSymbol? type)
    {
        reference = RepositoryParameterGuard.NotNull(reference, nameof(reference));
        type = reference.Field.ContainingType;
        if (reference is not { Instance: null, Field: { IsStatic: true, IsReadOnly: true, Name: "Empty" } } || type == null)
        { return false; }
        var fullName = MetadataFullName(type.OriginalDefinition);
        return ImmutableEmptyCollectionTypes.Contains(fullName) &&
            IsBoundImmutableType(type, fullName, reference.SemanticModel?.Compilation);
    }

    internal static bool IsCallbackFreeImmutableStringSetCreation(IInvocationOperation invocation)
    {
        invocation = RepositoryParameterGuard.NotNull(invocation, nameof(invocation));
        var compilation = invocation.SemanticModel?.Compilation;
        if (invocation is not { Instance: null, TargetMethod: { IsStatic: true, IsGenericMethod: true, TypeArguments.Length: 1 } method } ||
            method.TypeArguments[0].SpecialType != SpecialType.System_String ||
            !IsBoundImmutableType(method.ContainingType, "System.Collections.Immutable.ImmutableHashSet", compilation) ||
            invocation.Arguments.IsEmpty ||
            invocation.Arguments[0] is not { ArgumentKind: ArgumentKind.Explicit, Parameter: { RefKind: RefKind.None, Ordinal: 0 } })
        { return false; }
        var id = method.OriginalDefinition.GetDocumentationCommentId();
        if (id is not (ImmutableHashSetCreateEmpty or ImmutableHashSetCreateSingle or ImmutableHashSetCreateArray or ImmutableHashSetCreateSpan) ||
            OrdinalStringComparer(invocation.Arguments[0].Value) is not { } comparison)
        { return false; }
        if (id == ImmutableHashSetCreateEmpty)
        { return true; }
        var items = invocation.Arguments[1] is { Parameter: { RefKind: RefKind.None, Ordinal: 1 } } itemsArg &&
            itemsArg.ArgumentKind is not (ArgumentKind.None or ArgumentKind.DefaultValue) ? itemsArg.Value : null;
        if (id == ImmutableHashSetCreateSingle)
        { return items != null && Key(items, method.TypeArguments[0], comparison, loadedType: null) != null; }
        while (items is IConversionOperation { OperatorMethod: null, IsTryCast: false } conversion && conversion.Conversion.IsImplicit)
        { items = conversion.Operand; }
        var elements = items switch
        {
            IArrayCreationOperation { DimensionSizes.Length: 1, Initializer: { } initializer } => initializer.ElementValues,
            ICollectionExpressionOperation { ConstructMethod: null } collection => collection.Elements,
            _ => default
        };
        return !elements.IsDefault && elements.Length <= MaximumInitializerCollectionSize &&
            elements.All(element => Key(element, method.TypeArguments[0], comparison, loadedType: null) != null);
    }

    internal static bool IsBoundImmutableType(ITypeSymbol? type, string metadataName, Compilation? compilation)
    {
        metadataName = RepositoryParameterGuard.NotNull(metadataName, nameof(metadataName));
        return type is INamedTypeSymbol named &&
            compilation?.GetTypeByMetadataName(metadataName) is { DeclaringSyntaxReferences.IsEmpty: true } bound &&
            SymbolEqualityComparer.Default.Equals(named.OriginalDefinition, bound) &&
            bound.ContainingAssembly.Identity is { Name: "System.Collections.Immutable" } identity &&
            identity.PublicKeyToken.SequenceEqual(MicrosoftToken);
    }

    private static bool IsBoundReadOnlyDictionary(ITypeSymbol? type, Compilation? compilation)
    {
        return type is INamedTypeSymbol named &&
            compilation?.GetTypeByMetadataName("System.Collections.ObjectModel.ReadOnlyDictionary`2") is { DeclaringSyntaxReferences.IsEmpty: true } bound &&
            SymbolEqualityComparer.Default.Equals(named.OriginalDefinition, bound) &&
            (IsFrameworkSymbol(bound) || bound.ContainingAssembly.Identity is { Name: "System.ObjectModel" } identity &&
                identity.PublicKeyToken.SequenceEqual(MicrosoftToken));
    }

    internal static bool IsCallbackFreeStringSetExpression(ICollectionExpressionOperation collection)
    {
        collection = RepositoryParameterGuard.NotNull(collection, nameof(collection));
        if (collection is not
            {
                Type: INamedTypeSymbol { TypeArguments.Length: 1 } type,
                ConstructMethod: { MethodKind: MethodKind.Constructor, Parameters.IsEmpty: true } constructor,
                Elements.Length: > 0 and <= MaximumInitializerCollectionSize
            } || type.TypeArguments[0].SpecialType != SpecialType.System_String ||
            !IsBoundFrameworkType(type, "System.Collections.Generic.HashSet`1", collection.SemanticModel?.Compilation) ||
            !IsInitializerCollectionMember(constructor) ||
            constructor.OriginalDefinition.GetDocumentationCommentId() != "M:System.Collections.Generic.HashSet`1.#ctor" ||
            !type.GetMembers("Add").OfType<IMethodSymbol>().Any(static method => ReviewedSetMethod(method, HashSetAdd)) ||
            !HasSafeEnsureCapacity(type, collection))
        { return false; }
        return collection.Elements.All(static element => element is ILiteralOperation
        {
            Type.SpecialType: SpecialType.System_String,
            ConstantValue: { HasValue: true, Value: string }
        });

        static bool HasSafeEnsureCapacity(INamedTypeSymbol setType, ICollectionExpressionOperation expression)
        {
            if (setType.GetMembers("EnsureCapacity").OfType<IMethodSymbol>().Any(static method => ReviewedSetMethod(method, HashSetEnsureCapacity)))
            { return true; }
            return expression.SemanticModel is { } model &&
                model.LookupSymbols(expression.Syntax.SpanStart, container: setType, name: "EnsureCapacity", includeReducedExtensionMethods: true).IsEmpty;
        }

        static bool ReviewedSetMethod(IMethodSymbol method, string id)
        {
            return !method.IsStatic && !method.IsVirtual && method.DeclaredAccessibility == Accessibility.Public &&
                IsInitializerCollectionMember(method) && method.OriginalDefinition.GetDocumentationCommentId() == id;
        }
    }

    internal static bool IsCallbackFreeCollectionCreation(IObjectCreationOperation creation, out ImmutableArray<IOperation> values,
        Func<ITypeOfOperation, bool>? loadedType = null)
    {
        creation = RepositoryParameterGuard.NotNull(creation, nameof(creation));
        values = ImmutableArray<IOperation>.Empty;
        if (creation.Constructor is not { } constructor || creation.Type is not INamedTypeSymbol { TypeArguments.IsEmpty: false } type)
        { return false; }
        var id = constructor.OriginalDefinition.GetDocumentationCommentId() ?? "";
        if (id == ReadOnlyDictionaryCtor && creation.Initializer == null && creation.Arguments.Length == 1 &&
            IsBoundReadOnlyDictionary(type, creation.SemanticModel?.Compilation) &&
            creation.Arguments[0] is { ArgumentKind: ArgumentKind.Explicit, Parameter.RefKind: RefKind.None } wrapped)
        {
            var inner = wrapped.Value;
            while (inner is IConversionOperation { OperatorMethod: null, IsTryCast: false } conversion &&
                (conversion.Conversion.IsIdentity || conversion.Conversion.IsReference && conversion.Conversion.IsImplicit))
            { inner = conversion.Operand; }
            return inner is IObjectCreationOperation innerCreation &&
                IsCallbackFreeCollectionCreation(innerCreation, out values, loadedType);
        }
        if (!IsInitializerCollectionMember(constructor) ||
            !InitializerCollectionConstructors.Contains(id) ||
            !IsBoundFrameworkType(type, MetadataFullName(type.OriginalDefinition), creation.SemanticModel?.Compilation) ||
            !creation.Arguments.All(static argument => argument is { ArgumentKind: ArgumentKind.Explicit, Parameter.RefKind: RefKind.None }))
        { return false; }
        var comparison = KeyComparison.Default;
        foreach (var argument in creation.Arguments)
        {
            var parameter = argument.Parameter!;
            if (parameter.Type.SpecialType == SpecialType.System_Int32)
            {
                if (argument.Value.ConstantValue is not { HasValue: true, Value: int capacity } ||
                    capacity < 0 || capacity > MaximumInitializerCollectionSize)
                { return false; }
            }
            else if (OrdinalStringComparer(argument.Value) is { } named && type.TypeArguments[0].SpecialType == SpecialType.System_String)
            { comparison = named; }
            else
            { return false; }
        }
        return creation.Initializer == null || Entries(creation.Initializer, type, comparison, loadedType, out values);
    }

    private static bool IsInitializerCollectionMember(IMethodSymbol method)
    {
        if (IsFrameworkCollectionMember(method))
        { return true; }
        var identity = method.ContainingAssembly.Identity;
        return method.DeclaringSyntaxReferences.IsEmpty && identity.Name == "System.Collections.Concurrent" &&
            identity.PublicKeyToken.SequenceEqual(MicrosoftToken);
    }

    private static KeyComparison? OrdinalStringComparer(IOperation value)
    {
        while (value is IConversionOperation { OperatorMethod: null, IsTryCast: false } conversion &&
            (conversion.Conversion.IsIdentity || conversion.Conversion.IsReference && conversion.Conversion.IsImplicit))
        { value = conversion.Operand; }
        if (value is not IPropertyReferenceOperation
            {
                Instance: null, Arguments.IsEmpty: true,
                Property: { IsStatic: true, GetMethod: { } getter } property
            } || !IsFrameworkCollectionMember(getter) ||
            !IsBoundFrameworkType(property.ContainingType, "System.StringComparer", value.SemanticModel?.Compilation))
        { return null; }
        return property.Name switch
        {
            "Ordinal" => KeyComparison.Ordinal,
            "OrdinalIgnoreCase" => KeyComparison.OrdinalIgnoreCase,
            _ => null
        };
    }

    private static bool Entries(IObjectOrCollectionInitializerOperation initializer, INamedTypeSymbol type, KeyComparison comparison,
        Func<ITypeOfOperation, bool>? loadedType, out ImmutableArray<IOperation> values)
    {
        values = ImmutableArray<IOperation>.Empty;
        if (initializer.Initializers.Length > MaximumInitializerCollectionSize)
        { return false; }
        var keys = new HashSet<object>();
        var stored = ImmutableArray.CreateBuilder<IOperation>();
        foreach (var entry in initializer.Initializers)
        {
            switch (entry)
            {
                case IInvocationOperation
                {
                    Instance: IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ImplicitReceiver },
                    TargetMethod: { IsStatic: false, IsVirtual: false } add
                } invocation when IsFrameworkCollectionMember(add) && PositionalArguments(invocation.Arguments):
                    var id = add.OriginalDefinition.GetDocumentationCommentId();
                    var arguments = invocation.Arguments;
                    var admitted = id == ListAdd ? arguments.Length == 1
                        : id == HashSetAdd ? arguments.Length == 1 && Key(arguments[0].Value, type.TypeArguments[0], comparison, loadedType) != null
                        : id == DictionaryAdd && arguments.Length == 2 &&
                            Key(arguments[0].Value, type.TypeArguments[0], comparison, loadedType) is { } key && keys.Add(key);
                    if (!admitted)
                    { return false; }
                    if (id != HashSetAdd)
                    { stored.Add(arguments[arguments.Length - 1].Value); }
                    break;
                case ISimpleAssignmentOperation
                {
                    IsRef: false,
                    Target: IPropertyReferenceOperation
                    {
                        Instance: IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ImplicitReceiver },
                        Property: { IsStatic: false, IsVirtual: false, SetMethod: { } setter } indexer,
                        Arguments.Length: 1
                    } target
                } assignment when IsFrameworkCollectionMember(setter) && PositionalArguments(target.Arguments) &&
                    indexer.OriginalDefinition.GetDocumentationCommentId() == DictionaryIndexer &&
                    Key(target.Arguments[0].Value, type.TypeArguments[0], comparison, loadedType) is { } replaced:
                    keys.Add(replaced);
                    stored.Add(assignment.Value);
                    break;
                default:
                    return false;
            }
        }
        values = stored.ToImmutable();
        return true;
    }

    private static bool PositionalArguments(ImmutableArray<IArgumentOperation> arguments)
    {
        return arguments.Select(static (argument, index) =>
            argument is { ArgumentKind: ArgumentKind.Explicit, Parameter: { RefKind: RefKind.None } parameter } && parameter.Ordinal == index)
            .All(static positional => positional);
    }

    private static object? Key(IOperation value, ITypeSymbol keyType, KeyComparison comparison, Func<ITypeOfOperation, bool>? loadedType)
    {
        if (value is ITypeOfOperation typeOf)
        {
            return comparison == KeyComparison.Default && loadedType != null && loadedType(typeOf) &&
                IsBoundFrameworkType(keyType, "System.Type", value.SemanticModel?.Compilation) &&
                SymbolEqualityComparer.Default.Equals(value.Type, keyType) &&
                value.SemanticModel?.Compilation.Assembly is { } assembly && RuntimeTypeKey(typeOf.TypeOperand, assembly) is { } runtime
                ? runtime : null;
        }
        if (value.ConstantValue is not { HasValue: true, Value: { } constant } || !IsHashedKeyType(keyType) ||
            !SymbolEqualityComparer.Default.Equals(value.Type, keyType))
        { return null; }
        if (comparison == KeyComparison.Default || constant is not string text)
        { return comparison == KeyComparison.Default ? constant : null; }
        if (comparison == KeyComparison.Ordinal)
        { return text; }
        var folded = new StringBuilder(text.Length);
        foreach (var character in text)
        {
            if (character > '\u007f')
            { return null; }
            folded.Append(character is >= 'a' and <= 'z' ? (char)(character - ('a' - 'A')) : character);
        }
        return folded.ToString();
    }

    private static string? RuntimeTypeKey(ITypeSymbol type, IAssemblySymbol assembly)
    {
        if (type is IArrayTypeSymbol array)
        {
            return RuntimeTypeKey(array.ElementType, assembly) is { } element
                ? element + (array.IsSZArray ? "[]" : "[" + new string(',', array.Rank - 1) + "*]") : null;
        }
        var named = type as INamedTypeSymbol;
        var definition = named?.OriginalDefinition;
        var source = SymbolEqualityComparer.Default.Equals(definition?.ContainingAssembly, assembly);
        var outer = named is not { TypeKind: not TypeKind.Error } || !source && !IsFrameworkSymbol(definition!) ? null
            : named.ContainingType != null ? RuntimeTypeKey(named.ContainingType, assembly)
            : (source ? "source:" : "framework:") + NamespaceName(definition!.ContainingNamespace);
        var arguments = outer == null || named!.IsUnboundGenericType ? [] : named.TypeArguments.Select(argument => RuntimeTypeKey(argument, assembly)).ToArray();
        return outer == null || !arguments.All(static key => key != null) ? null
            : outer + "/" + definition!.MetadataName + (named!.IsUnboundGenericType ? "<>" : string.Concat(arguments.Select(static key => "<" + key + ">")));
    }

    private static string NamespaceName(INamespaceSymbol? space)
    {
        return space is null or { IsGlobalNamespace: true } ? "" : NamespaceName(space.ContainingNamespace) + "." + space.Name;
    }

    private static bool IsHashedKeyType(ITypeSymbol type)
    {
        return type.TypeKind == TypeKind.Enum || type.SpecialType is SpecialType.System_Boolean or SpecialType.System_Char or
            SpecialType.System_SByte or SpecialType.System_Byte or SpecialType.System_Int16 or SpecialType.System_UInt16 or
            SpecialType.System_Int32 or SpecialType.System_UInt32 or SpecialType.System_Int64 or SpecialType.System_UInt64 or
            SpecialType.System_String;
    }
}
