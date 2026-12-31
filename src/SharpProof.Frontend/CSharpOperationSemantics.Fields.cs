using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace SharpProof.Frontend;

internal static partial class CSharpOperationSemantics
{
    internal static bool HasIndependentFieldStorage(IFieldSymbol field)
    {
        if (field.IsStatic)
        { return true; }
        var owner = field.OriginalDefinition.ContainingType.OriginalDefinition;
        if (owner.MetadataToken != 0)
        {
            try
            {
                var metadata = owner.ContainingModule.GetMetadata();
                var reader = metadata!.GetMetadataReader();
                var entity = MetadataTokens.Handle(owner.MetadataToken);
                var handle = (TypeDefinitionHandle)entity;
                return (reader.GetTypeDefinition(handle).Attributes & TypeAttributes.LayoutMask) is
                    TypeAttributes.AutoLayout or TypeAttributes.SequentialLayout;
            }
            catch (Exception exception) when (exception is
                BadImageFormatException or ArgumentException or ObjectDisposedException)
            { }
        }
        else if (owner.DeclaringSyntaxReferences.Length != 0)
        {
            foreach (var attribute in owner.GetAttributes())
            {
                if (attribute.AttributeClass is not { } attributeType || attributeType.TypeKind == TypeKind.Error)
                { return false; }
                if (attributeType.Name != "StructLayoutAttribute" || !HasLayoutQualifier(attributeType))
                { continue; }
                if (attributeType.ContainingType != null ||
                    attribute.AttributeConstructor is not { Parameters.Length: 1 } constructor ||
                    constructor.Parameters[0].RefKind != RefKind.None ||
                    constructor.Parameters[0].Type is not INamedTypeSymbol { TypeKind: TypeKind.Enum } kindType ||
                    kindType.ContainingType != null || kindType.MetadataName != "LayoutKind" || !HasLayoutQualifier(kindType) ||
                    kindType.EnumUnderlyingType?.SpecialType != SpecialType.System_Int32 ||
                    attribute.ConstructorArguments.Length != 1)
                { return false; }
                var argument = attribute.ConstructorArguments[0];
                if (argument.Kind != TypedConstantKind.Enum || !SymbolEqualityComparer.Default.Equals(argument.Type, kindType) ||
                    argument.Value is not int kind ||
                    kind != (int)System.Runtime.InteropServices.LayoutKind.Auto &&
                    kind != (int)System.Runtime.InteropServices.LayoutKind.Sequential)
                { return false; }
            }
            return true;
        }
        return false;
    }

    private static bool HasLayoutQualifier(INamedTypeSymbol type)
    {
        var interop = type.ContainingSymbol;
        var runtime = interop.ContainingSymbol;
        var system = runtime?.ContainingSymbol;
        return interop.Name == "InteropServices" && runtime?.Name == "Runtime" && system?.Name == "System" &&
            system.ContainingSymbol is INamespaceSymbol { IsGlobalNamespace: true };
    }

    internal static bool HasSynchronizedEntry(IMethodSymbol method)
    {
        method = RepositoryParameterGuard.NotNull(method, nameof(method));
        return (method.MethodImplementationFlags & System.Reflection.MethodImplAttributes.Synchronized) != 0;
    }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<INamedTypeSymbol, System.Runtime.CompilerServices.StrongBox<bool>>
        s_synchronizedValueTypes = new();

    internal static bool HasSynchronizedValueTypeMember(INamedTypeSymbol? type)
    {
        // CoreCLR rejects the entire value type if any emitted member has the Synchronized flag.
        // A partial declaration without an implementation is erased before emission.
        return type is { IsValueType: true } &&
            s_synchronizedValueTypes.GetValue(type.OriginalDefinition, static definition => new(
                definition.GetMembers().OfType<IMethodSymbol>().Any(static method =>
                    (!method.IsPartialDefinition || method.PartialImplementationPart != null) &&
                    HasSynchronizedEntry(method.PartialImplementationPart ?? method)))).Value;
    }

    internal static bool IsSupportedFieldWrite(IFieldSymbol field, IAssemblySymbol sourceAssembly, bool simpleAssignment = false, bool initializing = false)
    {
        field = RepositoryParameterGuard.NotNull(field, nameof(field));
        sourceAssembly = RepositoryParameterGuard.NotNull(sourceAssembly, nameof(sourceAssembly));
        return HasIndependentStorageInAssembly(field, sourceAssembly) &&
            (field.IsStatic ? field.ContainingType.TypeKind is TypeKind.Class or TypeKind.Struct : field.ContainingType.IsReferenceType) &&
            !field.IsVolatile && (!field.IsReadOnly || initializing) && !field.IsConst &&
            IsSupportedFieldWriteType(field.Type, simpleAssignment) &&
            (!field.IsStatic || field.ContainingType.StaticConstructors.Length == 0);
    }

    internal static bool IsAutoPropertyValueStore(IFieldSymbol field, IAssemblySymbol sourceAssembly, bool readOnlyStore = false)
    {
        field = RepositoryParameterGuard.NotNull(field, nameof(field));
        sourceAssembly = RepositoryParameterGuard.NotNull(sourceAssembly, nameof(sourceAssembly));
        return field is { IsStatic: false, IsVolatile: false, IsConst: false, ContainingType.IsReferenceType: true } &&
            (!field.IsReadOnly || readOnlyStore) &&
            (field.Type is ITypeParameterSymbol or IDynamicTypeSymbol || IsModeledStruct(field.Type) || IsNestedVector(field.Type)) &&
            HasIndependentStorageInAssembly(field, sourceAssembly);
    }

    private static bool HasIndependentStorageInAssembly(IFieldSymbol field, IAssemblySymbol sourceAssembly)
    {
        return HasIndependentFieldStorage(field) &&
            SymbolEqualityComparer.Default.Equals(field.ContainingAssembly, sourceAssembly);
    }

    private static bool IsSupportedFieldWriteType(ITypeSymbol type, bool simpleAssignment)
    {
        return IsScalar(type) || IsReferenceDomain(type) || IsFloatingPoint(type) ||
            simpleAssignment && (type.TypeKind == TypeKind.Dynamic || IsNestedVector(type) ||
                IsPointerType(type) || IsStructFieldType(type) || type is ITypeParameterSymbol { AllowsRefLikeType: false });
    }

    private static bool IsStructFieldType(ITypeSymbol type)
    {
        return type is INamedTypeSymbol { TypeKind: TypeKind.Struct, IsRefLikeType: false };
    }

    internal static bool IsModeledStruct(ITypeSymbol? type)
    {
        return type is INamedTypeSymbol { TypeKind: TypeKind.Struct } named &&
            s_modeledStructs.GetValue(named, static asked => new(IsModeledStruct(asked, 0))).Value;
    }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<INamedTypeSymbol, System.Runtime.CompilerServices.StrongBox<bool>>
        s_modeledStructs = new();

    internal static bool IsMutableModeledStruct(ITypeSymbol? type)
    { return type is INamedTypeSymbol { IsReadOnly: false } && IsModeledStruct(type); }

    private static bool IsModeledStruct(ITypeSymbol? type, int depth)
    {
        if (depth > 8 || type is not INamedTypeSymbol
            {
                TypeKind: TypeKind.Struct, IsRefLikeType: false, IsGenericType: false,
                SpecialType: SpecialType.None, IsUnmanagedType: var _
            } named ||
            named.DeclaringSyntaxReferences.IsEmpty || named.ContainingType is { IsGenericType: true } ||
            named.GetAttributes().Any(static attribute => attribute.AttributeClass is
            {
                Name: "StructLayoutAttribute", ContainingNamespace: { Name: "InteropServices" }
            }))
        { return false; }
        if (!named.IsReadOnly && named.DeclaringSyntaxReferences.Any(static reference =>
            reference.GetSyntax() is not Microsoft.CodeAnalysis.CSharp.Syntax.TypeDeclarationSyntax { ParameterList: null }))
        { return false; }
        foreach (var member in named.GetMembers())
        {
            if (member is IFieldSymbol { IsStatic: false, IsConst: false } field &&
                (!HasIndependentFieldStorage(field) || field.IsVolatile || field.IsFixedSizeBuffer ||
                    !(IsScalar(field.Type) || IsReferenceDomain(field.Type) || IsModeledStruct(field.Type, depth + 1))))
            { return false; }
        }
        return true;
    }

    // A constructor body can retain writes to a generic struct without deciding
    // how a particular instantiation will store, copy, or read the value.
    internal static bool IsOpenStructConstructor(IMethodSymbol method)
    {
        return method is { MethodKind: MethodKind.Constructor, IsStatic: false, IsImplicitlyDeclared: false,
            ContainingType: { TypeKind: TypeKind.Struct, IsReadOnly: true, IsRefLikeType: false, IsGenericType: true,
                IsDefinition: true } owner } &&
            owner.TypeParameters.All(static parameter => !parameter.AllowsRefLikeType);
    }

    internal static bool CanLowerOpenStructConstructor(IMethodSymbol method)
    {
        return IsOpenStructConstructor(method) && method.ContainingType.GetMembers().OfType<IFieldSymbol>().All(static field =>
            field.IsStatic || field is { IsReadOnly: true, IsFixedSizeBuffer: false, IsVolatile: false, RefKind: RefKind.None } &&
                HasIndependentFieldStorage(field) && IsValueDomain(field.Type));
    }

    internal static bool IsConstructorReadOnlyStore(IFieldSymbol field, IOperation? instance, IMethodSymbol target, IAssemblySymbol sourceAssembly)
    {
        field = RepositoryParameterGuard.NotNull(field, nameof(field));
        target = RepositoryParameterGuard.NotNull(target, nameof(target));
        sourceAssembly = RepositoryParameterGuard.NotNull(sourceAssembly, nameof(sourceAssembly));
        return field is { IsStatic: false, IsVolatile: false, IsConst: false } &&
            (field.IsReadOnly || IsMutableModeledStruct(field.ContainingType)) &&
            !target.IsStatic && (target.MethodKind == MethodKind.Constructor || target.IsInitOnly && field.ContainingType.IsReferenceType) &&
            SymbolEqualityComparer.Default.Equals(target.ContainingType.OriginalDefinition, field.ContainingType.OriginalDefinition) &&
            instance is IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance } &&
            HasIndependentStorageInAssembly(field, sourceAssembly) &&
            (IsScalar(field.Type) || IsReferenceDomain(field.Type) || IsModeledStruct(field.Type) ||
                (field.Type.TypeKind == TypeKind.Dynamic || IsNestedVector(field.Type) || IsStructFieldType(field.Type) || IsPointerType(field.Type) ||
                    field.Type is ITypeParameterSymbol { AllowsRefLikeType: false }) && field.ContainingType.IsReferenceType ||
                field.Type is ITypeParameterSymbol { AllowsRefLikeType: false } && IsOpenStructConstructor(target)) &&
            (field.ContainingType.IsReferenceType || IsModeledStruct(field.ContainingType) || IsOpenStructConstructor(target));
    }

    internal static IFieldSymbol? GetOnlyAutoPropertyField(IPropertySymbol property)
    {
        property = RepositoryParameterGuard.NotNull(property, nameof(property));
        if (property.IsStatic || property.IsIndexer || property.IsVirtual || property.IsOverride || property.IsAbstract ||
            property.SetMethod != null || property.GetMethod is not { } getter ||
            !IsBodyFreeAccessor(getter))
        { return null; }
        return property.ContainingType.GetMembers().OfType<IFieldSymbol>()
            .FirstOrDefault(field => SymbolEqualityComparer.Default.Equals(field.AssociatedSymbol, property));
    }

    internal static IFieldSymbol? StructAutoPropertyField(IPropertySymbol property)
    {
        property = RepositoryParameterGuard.NotNull(property, nameof(property));
        if (property.IsStatic || property.IsIndexer || property.IsAbstract || property.IsExtern ||
            !IsMutableModeledStruct(property.ContainingType) ||
            property.GetMethod is not { } getter || property.SetMethod is not { } setter ||
            HasSynchronizedEntry(getter) || HasSynchronizedEntry(setter) ||
            !IsBodyFreeAccessor(getter) || !IsBodyFreeAccessor(setter))
        { return null; }
        return property.ContainingType.GetMembers().OfType<IFieldSymbol>()
            .FirstOrDefault(field => SymbolEqualityComparer.Default.Equals(field.AssociatedSymbol, property));
    }

    internal static IFieldSymbol? UnmodeledStructAutoPropertyField(IPropertySymbol property)
    {
        property = RepositoryParameterGuard.NotNull(property, nameof(property));
        if (property.IsStatic || property.IsIndexer || property.IsAbstract || property.IsExtern ||
            property.ContainingType.TypeKind != TypeKind.Struct || IsModeledStruct(property.ContainingType) ||
            property.GetMethod is not { } getter || HasSynchronizedEntry(getter) ||
            !IsBodyFreeAccessor(getter))
        { return null; }
        if (property.SetMethod is { } setter && (HasSynchronizedEntry(setter) || !IsBodyFreeAccessor(setter)))
        { return null; }
        return BackingField(property);
    }

    internal static IFieldSymbol? StaticGetOnlyAutoPropertyField(IPropertySymbol property)
    {
        property = RepositoryParameterGuard.NotNull(property, nameof(property));
        if (!property.IsStatic || property.IsIndexer || property.IsAbstract || property.IsExtern ||
            property.SetMethod != null || property.GetMethod is not { } getter || HasSynchronizedEntry(getter) ||
            !IsBodyFreeAccessor(getter))
        { return null; }
        return property.ContainingType.GetMembers().OfType<IFieldSymbol>()
            .FirstOrDefault(field => SymbolEqualityComparer.Default.Equals(field.AssociatedSymbol, property));
    }

    internal static bool IsNestedVectorField(IFieldSymbol field)
    {
        return !field.IsStatic && !field.IsVolatile && field.ContainingType.IsReferenceType &&
            IsNestedVector(field.Type) && HasIndependentFieldStorage(field);
    }

    internal static bool IsSupportedFieldRead(IFieldSymbol field)
    {
        field = RepositoryParameterGuard.NotNull(field, nameof(field));
        return HasIndependentFieldStorage(field) && !field.IsVolatile && !field.HasConstantValue &&
            (IsValueDomain(field.Type) || IsNestedVectorField(field) || field.IsStatic && IsNestedVector(field.Type)) &&
            (field.IsStatic ? field.ContainingType.StaticConstructors.Length == 0
                : field.ContainingType.IsReferenceType || IsModeledStruct(field.ContainingType));
    }

    internal static bool IsStaticFieldReadAfterInitialization(IFieldSymbol field)
    {
        field = RepositoryParameterGuard.NotNull(field, nameof(field));
        return IsStaticFieldValue(field) && !HasThreadStaticAttribute(field);
    }

    // Thread-local storage can supply an unknown value, but its initializer
    // cannot establish a shared value or authorize a writable location.
    internal static bool IsThreadStaticValueRead(IFieldSymbol field, IAssemblySymbol sourceAssembly)
    {
        field = RepositoryParameterGuard.NotNull(field, nameof(field));
        sourceAssembly = RepositoryParameterGuard.NotNull(sourceAssembly, nameof(sourceAssembly));
        return field.ContainingType.TypeKind is TypeKind.Class or TypeKind.Struct &&
            SymbolEqualityComparer.Default.Equals(field.ContainingAssembly, sourceAssembly) &&
            (IsStaticFieldValue(field) || IsStaticDynamicFieldValue(field)) && HasThreadStaticAttribute(field);
    }

    private static bool IsStoredStaticField(IFieldSymbol field)
    {
        return field.IsStatic && HasIndependentFieldStorage(field) && !field.IsVolatile && !field.HasConstantValue;
    }

    private static bool IsStaticFieldValue(IFieldSymbol field)
    {
        return IsStoredStaticField(field) &&
            (IsValueDomain(field.Type) || IsNestedVector(field.Type));
    }

    internal static bool IsStaticDynamicFieldReadAfterInitialization(IFieldSymbol field)
    {
        field = RepositoryParameterGuard.NotNull(field, nameof(field));
        return IsStaticDynamicFieldValue(field) && !HasThreadStaticAttribute(field);
    }

    private static bool IsStaticDynamicFieldValue(IFieldSymbol field)
    {
        return IsStoredStaticField(field) && field.Type.TypeKind == TypeKind.Dynamic;
    }

    internal static bool IsStaticFieldWriteAfterInitialization(IFieldSymbol field, IAssemblySymbol sourceAssembly, bool simpleAssignment = false)
    {
        field = RepositoryParameterGuard.NotNull(field, nameof(field));
        sourceAssembly = RepositoryParameterGuard.NotNull(sourceAssembly, nameof(sourceAssembly));
        return field is { IsStatic: true, IsVolatile: false, IsReadOnly: false, IsConst: false } &&
            SymbolEqualityComparer.Default.Equals(field.ContainingAssembly, sourceAssembly) &&
            IsSupportedFieldWriteType(field.Type, simpleAssignment) &&
            field.ContainingType.TypeKind is TypeKind.Class or TypeKind.Struct &&
            !HasThreadStaticAttribute(field);
    }

    internal static TotalScalarRule FieldRead(IrFactory factory, IrTerm value, IrTerm? receiver)
    {
        factory = RepositoryParameterGuard.NotNull(factory, nameof(factory));
        value = RepositoryParameterGuard.NotNull(value, nameof(value));
        return FieldWrite(factory, value, receiver);
    }

    internal static bool IsBaseAccess(IOperation? instance)
    {
        return instance is IInstanceReferenceOperation && instance.Syntax is Microsoft.CodeAnalysis.CSharp.Syntax.BaseExpressionSyntax;
    }

    private static bool IsBodyFreeAccessor(IMethodSymbol accessor)
    {
        return accessor.DeclaringSyntaxReferences.Length == 1 &&
            accessor.DeclaringSyntaxReferences[0].GetSyntax() is Microsoft.CodeAnalysis.CSharp.Syntax.AccessorDeclarationSyntax { Body: null, ExpressionBody: null };
    }

    private static bool IsAutoGetter(IMethodSymbol? getter)
    {
        return getter is { } method && !HasSynchronizedEntry(method) && IsBodyFreeAccessor(method);
    }

    internal static IFieldSymbol? SetterField(IPropertySymbol property, bool readsValue = false)
    {
        if (property.IsIndexer || property.IsVirtual || property.IsOverride || property.IsAbstract ||
            property.SetMethod is not { IsInitOnly: false } setter || HasSynchronizedEntry(setter) ||
            readsValue && !IsAutoGetter(property.GetMethod) ||
            !property.IsStatic && !property.ContainingType.IsReferenceType ||
            !IsBodyFreeAccessor(setter))
        { return null; }
        return property.ContainingType.GetMembers().OfType<IFieldSymbol>()
            .FirstOrDefault(field => SymbolEqualityComparer.Default.Equals(field.AssociatedSymbol, property));
    }

    internal static IFieldSymbol? InitSetterField(IPropertySymbol property)
    {
        property = RepositoryParameterGuard.NotNull(property, nameof(property));
        if (property.IsIndexer || property.IsStatic || property.IsVirtual || property.IsOverride || property.IsAbstract ||
            property.SetMethod is not { IsInitOnly: true } setter || HasSynchronizedEntry(setter) ||
            !property.ContainingType.IsReferenceType || setter.DeclaringSyntaxReferences.Length != 1 ||
            setter.DeclaringSyntaxReferences[0].GetSyntax() is not (Microsoft.CodeAnalysis.CSharp.Syntax.AccessorDeclarationSyntax { Body: null, ExpressionBody: null } or
                Microsoft.CodeAnalysis.CSharp.Syntax.ParameterSyntax))
        { return null; }
        return BackingField(property);
    }

    internal static IFieldSymbol? GetterField(IPropertySymbol property, bool nonVirtual = false, Func<IFieldSymbol, bool>? admits = null)
    {
        admits ??= IsSupportedFieldRead;
        if (property.IsIndexer || !nonVirtual && (property.IsVirtual || property.IsOverride) ||
            property.IsAbstract || property.GetMethod is not { } getter || HasSynchronizedEntry(getter) ||
            !property.IsStatic && !property.ContainingType.IsReferenceType && !IsModeledStruct(property.ContainingType))
        { return null; }
        return ReturnedField(property, getter, BackingField(property), admits);
    }

    // A property whose value is a pure stored field: a supported getter
    // field, or the backing field of an unmodeled struct auto-property.
    internal static bool HasPureBackingField(IPropertySymbol property)
    {
        return GetterField(property) != null || UnmodeledStructAutoPropertyField(property) != null;
    }

    private static IFieldSymbol? BackingField(IPropertySymbol property)
    {
        var map = s_typeBackingFields.GetValue(property.ContainingType, static type =>
        {
            Dictionary<IPropertySymbol, IFieldSymbol>? fields = null;
            var members = type.GetMembers();
            for (var index = 0; index < members.Length; index++)
            {
                if (members[index] is IFieldSymbol { AssociatedSymbol: IPropertySymbol owner } field)
                {
                    fields ??= new Dictionary<IPropertySymbol, IFieldSymbol>(SymbolEqualityComparer.Default);
                    if (!fields.ContainsKey(owner))
                    { fields.Add(owner, field); }
                }
            }
            return fields ?? s_emptyBackingFields;
        });
        return map.TryGetValue(property, out var backing) ? backing : null;
    }

    private static readonly Dictionary<IPropertySymbol, IFieldSymbol> s_emptyBackingFields = new(SymbolEqualityComparer.Default);

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<INamedTypeSymbol, Dictionary<IPropertySymbol, IFieldSymbol>>
        s_typeBackingFields = new();

    private static IFieldSymbol? ReturnedField(IPropertySymbol property, IMethodSymbol getter, IFieldSymbol? backing,
        Func<IFieldSymbol, bool> admits)
    {
        if (backing != null)
        { return ReturnsItsBackingField(getter) && admits(backing) ? backing : null; }
        if (getter.DeclaringSyntaxReferences.Length != 1)
        { return null; }
        var name = ReturnedExpression(getter.DeclaringSyntaxReferences[0].GetSyntax()) switch
        {
            Microsoft.CodeAnalysis.CSharp.Syntax.IdentifierNameSyntax identifier => identifier.Identifier.ValueText,
            Microsoft.CodeAnalysis.CSharp.Syntax.MemberAccessExpressionSyntax
            {
                Expression: Microsoft.CodeAnalysis.CSharp.Syntax.ThisExpressionSyntax,
                Name: Microsoft.CodeAnalysis.CSharp.Syntax.IdentifierNameSyntax member
            } => member.Identifier.ValueText,
            _ => null
        };
        var field = name == null ? null : property.ContainingType.GetMembers(name).OfType<IFieldSymbol>().SingleOrDefault();
        return field != null && field.IsStatic == property.IsStatic && SymbolEqualityComparer.Default.Equals(field.Type, property.Type) &&
            admits(field) ? field : null;
    }

    internal static IOperation? UnmodeledStructReadReceiver(IOperation operation, INamedTypeSymbol? initializedOwner = null)
    {
        return operation switch
        {
            IFieldReferenceOperation { Instance: { } receiver, Field: var field } when IsUnmodeledStructField(field) => receiver,
            IPropertyReferenceOperation
            {
                Instance: { } receiver, Arguments.Length: 0,
                Property: { IsStatic: false, IsIndexer: false, IsAbstract: false, IsExtern: false, GetMethod: { } getter } property
            } when HasUnmodeledContents(property.ContainingType) && !HasSynchronizedEntry(getter) &&
                (property.ContainingType.StaticConstructors.All(static constructor => constructor.IsImplicitlyDeclared) ||
                    initializedOwner != null && SymbolEqualityComparer.Default.Equals(property.ContainingType, initializedOwner)) &&
                ReturnedField(property, getter, BackingField(property), IsUnmodeledStructField) != null => receiver,
            _ => null
        };
    }

    internal static ITupleOperation? TupleLiteral(IOperation operation)
    {
        operation = RepositoryParameterGuard.NotNull(operation, nameof(operation));
        if (operation is IConversionOperation
            {
                OperatorMethod: null, IsTryCast: false, Conversion: { Exists: true, IsUserDefined: false },
                Type: INamedTypeSymbol target,
                Operand: ITupleOperation { Type: INamedTypeSymbol { IsTupleType: true } source } literal
            } && SymbolEqualityComparer.Default.Equals(source.TupleUnderlyingType ?? source, target.TupleUnderlyingType ?? target))
        { operation = literal; }
        return operation is ITupleOperation { Elements.Length: >= 2, Type: INamedTypeSymbol { IsTupleType: true } type } tuple &&
            HasTupleConstruction(type, allowSource: true) && IsUnmodeledStruct(type) ? tuple : null;
    }

    internal static bool IsFrameworkTupleConstruction(INamedTypeSymbol type)
    {
        return HasTupleConstruction(type, allowSource: false);
    }

    private static bool HasTupleConstruction(INamedTypeSymbol type, bool allowSource)
    {
        var level = type;
        while (IsFrameworkSymbol(level.OriginalDefinition) ||
            allowSource && IsSourceTupleCopy((level.TupleUnderlyingType ?? level).OriginalDefinition))
        {
            if (level.Arity < 8)
            { return true; }
            if (level.TypeArguments[7] is not INamedTypeSymbol rest)
            { return false; }
            level = rest;
        }
        return false;
    }

    // Some older targets supply ValueTuple in source. Only elide a primary constructor
    // that copies each parameter directly into its corresponding field.
    private static bool IsSourceTupleCopy(INamedTypeSymbol type)
    {
        if (type is not
            {
                Name: "ValueTuple", TypeKind: TypeKind.Struct, IsRecord: false, IsRefLikeType: false,
                ContainingType: null, ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true },
                DeclaringSyntaxReferences.Length: 1, StaticConstructors.IsEmpty: true
            } || HasSynchronizedValueTypeMember(type))
        { return false; }

        var constructors = type.InstanceConstructors.Where(static ctor => !ctor.IsImplicitlyDeclared).ToArray();
        if (constructors.Length != 1)
        { return false; }
        var constructor = constructors[0];
        if (constructor.Parameters.Length != type.Arity || constructor.IsExtern ||
            constructor.MethodImplementationFlags != MethodImplAttributes.IL || !IsPrimaryConstructor(constructor, default))
        { return false; }

        var fields = type.GetMembers().OfType<IFieldSymbol>().ToArray();
        if (fields.Length != type.Arity)
        { return false; }
        for (var i = 0; i < fields.Length; i++)
        {
            var field = fields[i];
            var parameter = constructor.Parameters[i];
            if (parameter.RefKind != RefKind.None || !SymbolEqualityComparer.Default.Equals(parameter.Type, type.TypeParameters[i]) ||
                field is not { IsStatic: false, DeclaredAccessibility: Accessibility.Public, DeclaringSyntaxReferences.Length: 1 } ||
                // Retained name literal: Item1..Item7/Rest are the pinned
                // ValueTuple field metadata names (System.Private.CoreLib)
                // that define the source-supplied tuple shape recognized here.
                field.Name != (i == 7 ? "Rest" : "Item" + (i + 1).ToString(System.Globalization.CultureInfo.InvariantCulture)) ||
                !SymbolEqualityComparer.Default.Equals(field.Type, parameter.Type) ||
                field.DeclaringSyntaxReferences[0].GetSyntax() is not VariableDeclaratorSyntax
                {
                    Initializer.Value: IdentifierNameSyntax initializer
                } || initializer.Identifier.ValueText != parameter.Name)
            { return false; }
        }
        return true;
    }

    internal static bool TryGetFrameworkTupleElementTypes(ITypeSymbol? type, out ImmutableArray<ITypeSymbol> elementTypes)
    {
        elementTypes = default;
        if (type is not INamedTypeSymbol named || !IsUnmodeledStruct(named))
        { return false; }
        if (named.IsTupleType)
        {
            if (named.TupleElements.Length < 2 || !IsFrameworkTupleConstruction(named))
            { return false; }
            elementTypes = [.. named.TupleElements.Select(static element => element.Type)];
            return true;
        }
        if (named.Name != "ValueTuple" || named.Arity < 2 || !IsFrameworkTupleConstruction(named))
        { return false; }
        var builder = ImmutableArray.CreateBuilder<ITypeSymbol>();
        var current = named;
        var depth = 0;
        while (true)
        {
            if (++depth > 32)
            { return false; }
            if (current.Arity < 8)
            {
                for (var i = 0; i < current.TypeArguments.Length; i++)
                { builder.Add(current.TypeArguments[i]); }
                elementTypes = builder.ToImmutable();
                return elementTypes.Length >= 2;
            }
            for (var i = 0; i < 7; i++)
            { builder.Add(current.TypeArguments[i]); }
            if (current.TypeArguments[7] is not INamedTypeSymbol { Name: "ValueTuple" } rest)
            { return false; }
            current = rest;
        }
    }

    internal static ImmutableArray<IOperation> FrameworkDeconstruction(IDeconstructionAssignmentOperation operation)
    {
        operation = RepositoryParameterGuard.NotNull(operation, nameof(operation));
        var target = operation.Target is IDeclarationExpressionOperation declaration ? declaration.Expression : operation.Target;
        if (operation.Value.Type is not INamedTypeSymbol { IsTupleType: true, TupleElements: { Length: >= 2 and <= 7 } elements } type ||
            !IsFrameworkSymbol(type.OriginalDefinition) || !IsUnmodeledStruct(type) ||
            target is not ITupleOperation { Elements.Length: var count } tuple || count != elements.Length)
        { return default; }
        var targets = ImmutableArray.CreateBuilder<IOperation>(count);
        for (var index = 0; index < count; index++)
        {
            var element = tuple.Elements[index] is IDeclarationExpressionOperation declared ? declared.Expression : tuple.Elements[index];
            switch (element)
            {
                case IDiscardOperation:
                    break;
                case ILocalReferenceOperation { Local: { RefKind: RefKind.None, IsFixed: false, HasConstantValue: false } } local
                    when SymbolEqualityComparer.Default.Equals(local.Type, elements[index].Type) && IsValueDomain(local.Type):
                    break;
                case IParameterReferenceOperation { Parameter.RefKind: RefKind.None } parameter
                    when SymbolEqualityComparer.Default.Equals(parameter.Type, elements[index].Type) && IsValueDomain(parameter.Type):
                    break;
                case IFieldReferenceOperation { Field.IsStatic: false, Instance: IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance } } field
                    when SymbolEqualityComparer.Default.Equals(field.Type, elements[index].Type) && IsValueDomain(field.Type):
                    break;
                case IPropertyReferenceOperation { Property.IsStatic: false, Instance: IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance } } property
                    when SymbolEqualityComparer.Default.Equals(property.Type, elements[index].Type) && IsValueDomain(property.Type):
                    break;
                case IArrayElementReferenceOperation
                {
                    ArrayReference: IParameterReferenceOperation { Parameter.RefKind: RefKind.None } or
                        ILocalReferenceOperation { Local.RefKind: RefKind.None },
                    ArrayReference.Type: IArrayTypeSymbol { IsSZArray: true },
                    Indices.Length: 1
                } access when SymbolEqualityComparer.Default.Equals(access.Type, elements[index].Type) &&
                    (IsScalar(access.Type) || access.Type is ITypeParameterSymbol { AllowsRefLikeType: false } or
                    { TypeKind: TypeKind.Class or TypeKind.Delegate, SpecialType: not SpecialType.System_Object }) &&
                    IsModeledElementAccess(access):
                    break;
                default:
                    return default;
            }
            targets.Add(element);
        }
        return targets.MoveToImmutable();
    }

    internal static bool IsUnmodeledStruct(ITypeSymbol type)
    {
        type = RepositoryParameterGuard.NotNull(type, nameof(type));
        return type is INamedTypeSymbol { TypeKind: TypeKind.Struct, IsRefLikeType: false, SpecialType: SpecialType.None } &&
            !IsModeledStruct(type);
    }

    private static bool IsUnmodeledStructField(IFieldSymbol field)
    {
        return field is { IsStatic: false, IsConst: false, IsVolatile: false, IsFixedSizeBuffer: false, RefKind: RefKind.None } &&
            HasUnmodeledContents(field.ContainingType) &&
            (IsValueDomainOrDynamic(field.Type) || IsNestedVector(field.Type));
    }

    internal static bool HasUnmodeledContents(ITypeSymbol type)
    {
        return IsUnmodeledStruct(type) ||
            type is INamedTypeSymbol { TypeKind: TypeKind.Struct, IsRefLikeType: true, SpecialType: SpecialType.None };
    }

    // Pinned runtime intrinsics: System.String.Length is a get-only Int32
    // property, and System.Array.Length (Int32) / LongLength (Int64) are
    // get-only. CompilerIdentityBridge.IsIntrinsicSequenceLength encodes
    // exactly those definitions (original definition, metadata name and
    // result type); the receiver-type guard keeps the other intrinsic kind
    // out. Selector classifications reuse this instead of re-hardcoding
    // the member names.
    internal static bool IsIntrinsicStringLength(IPropertyReferenceOperation property)
    {
        return property.Instance?.Type?.SpecialType == SpecialType.System_String &&
            CompilerIdentityBridge.IsIntrinsicSequenceLength(property);
    }

    internal static bool IsIntrinsicArrayLength(IPropertyReferenceOperation property)
    {
        return property.Instance?.Type is IArrayTypeSymbol &&
            CompilerIdentityBridge.IsIntrinsicSequenceLength(property);
    }


    private static bool ReturnsItsBackingField(IMethodSymbol getter)
    {
        return getter.DeclaringSyntaxReferences.All(static reference => reference.GetSyntax() switch
        {
            Microsoft.CodeAnalysis.CSharp.Syntax.AccessorDeclarationSyntax { Body: null, ExpressionBody: null } => true,
            Microsoft.CodeAnalysis.CSharp.Syntax.ParameterSyntax => true,
            var syntax => ReturnedExpression(syntax) is Microsoft.CodeAnalysis.CSharp.Syntax.FieldExpressionSyntax
        });
    }

    internal static bool IsComputingFieldGetter(IMethodSymbol getter)
    {
        getter = RepositoryParameterGuard.NotNull(getter, nameof(getter));
        return getter.AssociatedSymbol is IPropertySymbol property && !ReturnsItsBackingField(getter) &&
            BackingField(property) != null;
    }

    internal static Microsoft.CodeAnalysis.CSharp.Syntax.ExpressionSyntax? ReturnedExpression(SyntaxNode getter)
    {
        var expression = getter switch
        {
            Microsoft.CodeAnalysis.CSharp.Syntax.AccessorDeclarationSyntax { ExpressionBody: { } arrow } => arrow.Expression,
            Microsoft.CodeAnalysis.CSharp.Syntax.AccessorDeclarationSyntax { Body.Statements: { Count: 1 } statements } =>
                (statements[0] as Microsoft.CodeAnalysis.CSharp.Syntax.ReturnStatementSyntax)?.Expression,
            Microsoft.CodeAnalysis.CSharp.Syntax.PropertyDeclarationSyntax { ExpressionBody: { } propertyArrow } => propertyArrow.Expression,
            Microsoft.CodeAnalysis.CSharp.Syntax.ArrowExpressionClauseSyntax arrow => arrow.Expression,
            _ => null
        };
        while (expression is Microsoft.CodeAnalysis.CSharp.Syntax.ParenthesizedExpressionSyntax parenthesized)
        { expression = parenthesized.Expression; }
        return expression;
    }

    internal static TotalScalarRule FieldWrite(IrFactory factory, IrTerm value, IrTerm? receiver)
    {
        factory = RepositoryParameterGuard.NotNull(factory, nameof(factory));
        value = RepositoryParameterGuard.NotNull(value, nameof(value));
        return receiver == null ? Exact(value) : new(value,
            [new(IrExceptionKind.NullReference,
                factory.Binary(IrBinaryOperator.Equal, receiver, factory.Null(receiver.Type)))],
            FrontendSubsetClassification.Exact);
    }
}
