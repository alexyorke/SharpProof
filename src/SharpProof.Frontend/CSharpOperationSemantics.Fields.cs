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

    // The compiler honors only the well-known System.Runtime.InteropServices.StructLayoutAttribute
    // (dotnet/runtime System/Runtime/InteropServices/StructLayoutAttribute.cs; Roslyn
    // WellKnownType.System_Runtime_InteropServices_StructLayoutAttribute): a same-named type in any
    // other InteropServices namespace, or nested in one, has no layout effect, so the struct keeps
    // its default layout. This is the full metadata-name identity also used by
    // CSharpOperationSemantics.ObjectStorage and TypeInitialization.IsInteropAttribute.
    private static bool IsStructLayoutAttribute(INamedTypeSymbol type)
    {
        return type is
        {
            MetadataName: "StructLayoutAttribute", ContainingType: null,
            ContainingNamespace:
            {
                Name: "InteropServices", ContainingNamespace:
                {
                    Name: "Runtime", ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true }
                }
            }
        };
    }

    // HasLayoutQualifier walks ContainingSymbol (not ContainingNamespace) so a StructLayoutAttribute
    // nested in a type named InteropServices still matches here; HasIndependentFieldStorage then
    // rejects it through its explicit ContainingType check instead of merely skipping the attribute.
    // Roslyn's source layout recognition uses the same containing-symbol name walk: the emitted-PE
    // audit in ExplicitLayoutFieldAdmissionTests ("source-nested-attribute") pins an Explicit layout
    // for that nested shape, so the two walks must not be unified.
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
            (field.IsStatic ? HasClassOrStructOwner(field) : field.ContainingType.IsReferenceType) &&
            !field.IsVolatile && (!field.IsReadOnly || initializing) && !field.IsConst &&
            IsSupportedFieldWriteType(field.Type, simpleAssignment) &&
            (!field.IsStatic || HasNoStaticConstructors(field));
    }

    internal static bool IsAutoPropertyValueStore(IFieldSymbol field, IAssemblySymbol sourceAssembly, bool readOnlyStore = false)
    {
        field = RepositoryParameterGuard.NotNull(field, nameof(field));
        sourceAssembly = RepositoryParameterGuard.NotNull(sourceAssembly, nameof(sourceAssembly));
        return IsPlainInstanceField(field) && field.ContainingType.IsReferenceType &&
            (!field.IsReadOnly || readOnlyStore) &&
            (field.Type is ITypeParameterSymbol or IDynamicTypeSymbol || IsModeledStruct(field.Type) || IsNestedVector(field.Type)) &&
            HasIndependentStorageInAssembly(field, sourceAssembly);
    }

    private static bool HasClassOrStructOwner(IFieldSymbol field)
    {
        return field.ContainingType.TypeKind is TypeKind.Class or TypeKind.Struct;
    }

    private static bool IsInSourceAssembly(IFieldSymbol field, IAssemblySymbol sourceAssembly)
    {
        return SymbolEqualityComparer.Default.Equals(field.ContainingAssembly, sourceAssembly);
    }

    private static bool HasNoStaticConstructors(IFieldSymbol field)
    {
        return field.ContainingType.StaticConstructors.Length == 0;
    }

    // Instance fields admitted as plain storage by the auto-property and
    // constructor stores and by unmodeled-struct field classification.
    private static bool IsPlainInstanceField(IFieldSymbol field)
    {
        return field is { IsStatic: false, IsVolatile: false, IsConst: false };
    }

    private static bool HasIndependentStorageInAssembly(IFieldSymbol field, IAssemblySymbol sourceAssembly)
    {
        return HasIndependentFieldStorage(field) && IsInSourceAssembly(field, sourceAssembly);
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
            named.GetAttributes().Any(static attribute => attribute.AttributeClass is { } attributeClass &&
                IsStructLayoutAttribute(attributeClass)))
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
        return IsPlainInstanceField(field) &&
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
        if (property.IsStatic || !IsPlainProperty(property) ||
            property.SetMethod != null || property.GetMethod is not { } getter ||
            !IsBodyFreeAccessor(getter))
        { return null; }
        return BackingField(property);
    }

    internal static IFieldSymbol? StructAutoPropertyField(IPropertySymbol property)
    {
        property = RepositoryParameterGuard.NotNull(property, nameof(property));
        if (property.IsStatic || IsIndexerAbstractOrExtern(property) ||
            !IsMutableModeledStruct(property.ContainingType) ||
            property.GetMethod is not { } getter || property.SetMethod is not { } setter ||
            !IsAutoAccessor(getter) || !IsAutoAccessor(setter))
        { return null; }
        return BackingField(property);
    }

    internal static IFieldSymbol? UnmodeledStructAutoPropertyField(IPropertySymbol property)
    {
        property = RepositoryParameterGuard.NotNull(property, nameof(property));
        if (property.IsStatic || IsIndexerAbstractOrExtern(property) ||
            property.ContainingType.TypeKind != TypeKind.Struct || IsModeledStruct(property.ContainingType) ||
            property.GetMethod is not { } getter || !IsAutoAccessor(getter))
        { return null; }
        if (property.SetMethod is { } setter && !IsAutoAccessor(setter))
        { return null; }
        return BackingField(property);
    }

    internal static IFieldSymbol? StaticGetOnlyAutoPropertyField(IPropertySymbol property)
    {
        property = RepositoryParameterGuard.NotNull(property, nameof(property));
        if (!property.IsStatic || IsIndexerAbstractOrExtern(property) ||
            property.SetMethod != null || property.GetMethod is not { } getter || !IsAutoAccessor(getter))
        { return null; }
        return BackingField(property);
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
            (field.IsStatic ? HasNoStaticConstructors(field)
                : field.ContainingType.IsReferenceType || IsModeledStruct(field.ContainingType));
    }

    internal static bool IsStaticFieldReadAfterInitialization(IFieldSymbol field)
    {
        field = RepositoryParameterGuard.NotNull(field, nameof(field));
        return IsStaticAfterInitialization(field, IsStaticFieldValue);
    }

    private static bool IsStaticAfterInitialization(IFieldSymbol field, Func<IFieldSymbol, bool> isAdmittedStaticValue)
    {
        return isAdmittedStaticValue(field) && !HasThreadStaticAttribute(field);
    }

    // Thread-local storage can supply an unknown value, but its initializer
    // cannot establish a shared value or authorize a writable location.
    internal static bool IsThreadStaticValueRead(IFieldSymbol field, IAssemblySymbol sourceAssembly)
    {
        field = RepositoryParameterGuard.NotNull(field, nameof(field));
        sourceAssembly = RepositoryParameterGuard.NotNull(sourceAssembly, nameof(sourceAssembly));
        return HasClassOrStructOwner(field) &&
            IsInSourceAssembly(field, sourceAssembly) &&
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
        return IsStaticAfterInitialization(field, IsStaticDynamicFieldValue);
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
            IsInSourceAssembly(field, sourceAssembly) &&
            IsSupportedFieldWriteType(field.Type, simpleAssignment) &&
            HasClassOrStructOwner(field) &&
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

    private static bool HasNoAccessorBody(SyntaxNode syntax)
    {
        return syntax is Microsoft.CodeAnalysis.CSharp.Syntax.AccessorDeclarationSyntax { Body: null, ExpressionBody: null };
    }

    private static bool IsBodyFreeAccessor(IMethodSymbol accessor)
    {
        return accessor.DeclaringSyntaxReferences.Length == 1 &&
            HasNoAccessorBody(accessor.DeclaringSyntaxReferences[0].GetSyntax());
    }

    // Record positional properties declare their accessors on the parameter, so the
    // init setter (and a getter returning its backing field) may be body-free there too.
    private static bool IsBodyFreeAccessorOrParameter(IMethodSymbol accessor)
    {
        return accessor.DeclaringSyntaxReferences.Length == 1 &&
            IsBodyFreeAccessorSyntax(accessor.DeclaringSyntaxReferences[0].GetSyntax());
    }

    private static bool IsBodyFreeAccessorSyntax(SyntaxNode syntax)
    {
        return HasNoAccessorBody(syntax) || syntax is Microsoft.CodeAnalysis.CSharp.Syntax.ParameterSyntax;
    }

    private static bool IsAutoAccessor(IMethodSymbol accessor)
    {
        return !HasSynchronizedEntry(accessor) && IsBodyFreeAccessor(accessor);
    }

    private static bool IsAutoGetter(IMethodSymbol? getter)
    {
        return getter is { } method && IsAutoAccessor(method);
    }

    // The property shape rejected by the struct and static auto-property finders. Virtual and
    // override are deliberately not rejected there (unlike IsPlainProperty): those finders keep
    // admitting a virtual/override declaration whose accessors are themselves body-free.
    private static bool IsIndexerAbstractOrExtern(IPropertySymbol property)
    {
        return property.IsIndexer || property.IsAbstract || property.IsExtern;
    }

    // Indexers and dispatchable (virtual, override, abstract) properties have
    // no single backing field a caller may read or store through directly.
    private static bool IsPlainProperty(IPropertySymbol property)
    {
        return !property.IsIndexer && !property.IsVirtual && !property.IsOverride && !property.IsAbstract;
    }

    // Static properties and reference-type instance properties have a receiver
    // shape SetterField admits outright; GetterField additionally admits a
    // modeled-struct instance.
    private static bool IsStaticOrReferenceTypeProperty(IPropertySymbol property)
    {
        return property.IsStatic || property.ContainingType.IsReferenceType;
    }

    internal static IFieldSymbol? SetterField(IPropertySymbol property, bool readsValue = false)
    {
        if (!IsPlainProperty(property) ||
            property.SetMethod is not { IsInitOnly: false } setter || !IsAutoAccessor(setter) ||
            readsValue && !IsAutoGetter(property.GetMethod) ||
            !IsStaticOrReferenceTypeProperty(property))
        { return null; }
        return BackingField(property);
    }

    internal static IFieldSymbol? InitSetterField(IPropertySymbol property)
    {
        property = RepositoryParameterGuard.NotNull(property, nameof(property));
        if (!IsPlainProperty(property) || property.IsStatic ||
            property.SetMethod is not { IsInitOnly: true } setter || HasSynchronizedEntry(setter) ||
            !property.ContainingType.IsReferenceType || !IsBodyFreeAccessorOrParameter(setter))
        { return null; }
        return BackingField(property);
    }

    internal static IFieldSymbol? GetterField(IPropertySymbol property, bool nonVirtual = false, Func<IFieldSymbol, bool>? admits = null)
    {
        admits ??= IsSupportedFieldRead;
        if ((nonVirtual ? property.IsIndexer || property.IsAbstract : !IsPlainProperty(property)) ||
            property.GetMethod is not { } getter || HasSynchronizedEntry(getter) ||
            !IsStaticOrReferenceTypeProperty(property) && !IsModeledStruct(property.ContainingType))
        { return null; }
        return ReturnedField(property, getter, BackingField(property), admits);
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
                Property: { IsStatic: false, GetMethod: { } getter } property
            } when !IsIndexerAbstractOrExtern(property) && HasUnmodeledContents(property.ContainingType) && !HasSynchronizedEntry(getter) &&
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
    // that copies each parameter directly into its corresponding field. The names checked
    // below are the runtime contract, not an arbitrary spelling: dotnet/runtime
    // System/ValueTuple.cs defines fields Item1..Item7 and Rest, and every source copy
    // must reproduce them (in order) before it can stand in for System.ValueTuple`N.
    // The metadata name ValueTuple (arity excluded) is the runtime contract
    // pinned above: dotnet/runtime System/ValueTuple.cs.
    private static bool IsValueTupleName(INamedTypeSymbol type)
    {
        return type.Name == "ValueTuple";
    }

    private static bool IsSourceTupleCopy(INamedTypeSymbol type)
    {
        if (!IsValueTupleName(type) || type is not
            {
                TypeKind: TypeKind.Struct, IsRecord: false, IsRefLikeType: false,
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
        // System.ValueTuple`N is the ECMA-335 metadata name of the framework tuple underlying
        // type (dotnet/runtime System/ValueTuple.cs); IsFrameworkTupleConstruction above has
        // already pinned the symbol to a framework assembly, so the name only selects ValueTuple
        // among framework structs (e.g. Guid) whose arity is also below eight.
        if (!IsValueTupleName(named) || named.Arity < 2 || !IsFrameworkTupleConstruction(named))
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
            if (current.TypeArguments[7] is not INamedTypeSymbol rest || !IsValueTupleName(rest))
            { return false; }
            current = rest;
        }
    }

    private static bool IsValueDomainElementType(IOperation element, ITypeSymbol? expectedType)
    {
        return SymbolEqualityComparer.Default.Equals(element.Type, expectedType) && IsValueDomain(element.Type);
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
                    when IsValueDomainElementType(local, elements[index].Type):
                    break;
                case IParameterReferenceOperation { Parameter.RefKind: RefKind.None } parameter
                    when IsValueDomainElementType(parameter, elements[index].Type):
                    break;
                case IFieldReferenceOperation { Field.IsStatic: false, Instance: IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance } } field
                    when IsValueDomainElementType(field, elements[index].Type):
                    break;
                case IPropertyReferenceOperation { Property.IsStatic: false, Instance: IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance } } property
                    when IsValueDomainElementType(property, elements[index].Type):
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
        return IsPlainInstanceField(field) && field is { IsFixedSizeBuffer: false, RefKind: RefKind.None } &&
            HasUnmodeledContents(field.ContainingType) &&
            (IsValueDomainOrDynamic(field.Type) || IsNestedVector(field.Type));
    }

    internal static bool HasUnmodeledContents(ITypeSymbol type)
    {
        return IsUnmodeledStruct(type) ||
            type is INamedTypeSymbol { TypeKind: TypeKind.Struct, IsRefLikeType: true, SpecialType: SpecialType.None };
    }

    private static bool ReturnsItsBackingField(IMethodSymbol getter)
    {
        return getter.DeclaringSyntaxReferences.All(static reference => reference.GetSyntax() switch
        {
            var syntax when IsBodyFreeAccessorSyntax(syntax) => true,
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
