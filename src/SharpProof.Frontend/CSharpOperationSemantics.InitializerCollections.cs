namespace SharpProof.Frontend;

// Framework collections a type initializer may make as fresh values. Each
// admitted constructor and Add only allocates and stores: it calls no user
// code and cannot throw except by running out of memory.
//
// - The parameterless and capacity constructors of List, Dictionary,
//   HashSet, Queue and Stack, and the parameterless ConcurrentQueue and
//   ConcurrentDictionary constructors, only allocate storage. For a reference-type key, the
//   Dictionary, HashSet and ConcurrentDictionary constructors read
//   EqualityComparer<T>.Default, whose framework initializer picks a
//   framework comparer by reflection and calls no member of T. A negative
//   capacity throws, so a capacity must be a constant from 0 to 65,536.
// - A comparer argument must be StringComparer.Ordinal or OrdinalIgnoreCase.
//   Those properties return framework instances that their framework
//   initializer makes. The constructors store the comparer, or compare it by
//   reference with the framework's own comparers, and call none of its
//   members. The culture comparers are excluded: CurrentCulture reads the
//   ambient culture, which may be a user subtype, and the invariant ones
//   load culture data.
// - A collection initializer calls Add, or for a Dictionary may set the
//   indexer. List.Add stores any value. HashSet.Add and Dictionary's Add and
//   indexer hash their key, so the key must be a non-null constant bool,
//   char, integer, string or enum: the default comparer for such a type, and
//   the ordinal comparers, are framework code. OrdinalIgnoreCase keys must be
//   ASCII, which every runtime folds the same way without culture data.
//   Dictionary.Add throws for a key the dictionary already holds, so its keys
//   must differ under the comparer. A key may also be `typeof(X)` of a type that
//   always loads (the caller decides), for a Type key: the runtime
//   type object hashes and compares by identity in framework code, and two
//   operands that name one runtime type count as the same key.
//
// SharpProof.Worker.Tests' CollectionInitializerTests records these on the
// supported runtime.
internal static partial class CSharpOperationSemantics
{
    // As for arrays, a larger collection could fail with
    // OutOfMemoryException.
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

    // Empty collection expression `[]` targeting one of the admitted framework
    // collections via its parameterless constructor.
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

    // `ImmutableArray<T>.Empty`, `ImmutableHashSet<T>.Empty`, etc., where the
    // caller checks that every type argument loads.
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

    // `ImmutableHashSet.Create(StringComparer.Ordinal|OrdinalIgnoreCase, "a", ...)`
    // over constant strings (ASCII for OrdinalIgnoreCase).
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

    // Collection expressions may call EnsureCapacity, including an extension
    // method. An applicable framework instance method keeps that call inside
    // the reviewed set implementation.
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

    // A `new` of one of the collections above. values receives the values it
    // stores other than its keys, which the caller must still admit; keys are
    // checked here.
    // loadedType admits a `typeof` key; without it, such keys are refused.
    internal static bool IsCallbackFreeCollectionCreation(IObjectCreationOperation creation, out ImmutableArray<IOperation> values,
        Func<ITypeOfOperation, bool>? loadedType = null)
    {
        creation = RepositoryParameterGuard.NotNull(creation, nameof(creation));
        values = ImmutableArray<IOperation>.Empty;
        if (creation.Constructor is not { } constructor || creation.Type is not INamedTypeSymbol { TypeArguments.IsEmpty: false } type)
        { return false; }
        var id = constructor.OriginalDefinition.GetDocumentationCommentId() ?? "";
        // `new ReadOnlyDictionary<K, V>(dict)` only checks non-null and stores the dictionary.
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

    // The framework assemblies that define these collections.
    // ConcurrentDictionary has its own reference and implementation assembly
    // on .NET.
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
                    // HashSet.Add keeps the set as it is for a key it holds;
                    // Dictionary.Add throws.
                    var admitted = id == ListAdd ? arguments.Length == 1
                        : id == HashSetAdd ? arguments.Length == 1 && Key(arguments[0].Value, type.TypeArguments[0], comparison, loadedType) != null
                        : id == DictionaryAdd && arguments.Length == 2 &&
                            Key(arguments[0].Value, type.TypeArguments[0], comparison, loadedType) is { } key && keys.Add(key);
                    if (!admitted)
                    { return false; }
                    if (id != HashSetAdd)
                    { stored.Add(arguments[arguments.Length - 1].Value); }
                    break;
                // The indexer replaces the value a key holds.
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

    // The key as the comparer sees it, or null when hashing it is not known
    // to be callback-free and fault-free.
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
        // A comparer applies to string keys only.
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

    // A name that two `typeof` operands share exactly when they yield the
    // same runtime type object: C# names that one runtime type has, such as
    // `nint` and `IntPtr` or tuples with different element names, share it.
    // Only types of the analyzed assembly and of the framework assemblies
    // that always load are named; the runtime type's hash and equality are
    // framework code that calls no user code.
    private static string? RuntimeTypeKey(ITypeSymbol type, IAssemblySymbol assembly)
    {
        if (type is IArrayTypeSymbol array)
        {
            return RuntimeTypeKey(array.ElementType, assembly) is { } element
                ? element + (array.IsSZArray ? "[]" : "[" + new string(',', array.Rank - 1) + "*]") : null;
        }
        // Any other shape, an error type or a type of another assembly has no name here.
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
