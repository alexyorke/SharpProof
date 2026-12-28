using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;

namespace SharpProof.Frontend;

internal static partial class CSharpOperationSemantics
{
    // Nominal field slots require an owner whose instance storage cannot
    // overlap. Source pseudoattributes and metadata flags are separate authority.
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
                // The short overload and uncertain matching forms stay outside
                // this value model; assembly identity is not a pseudoattribute test.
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

    // A plain assignment needs no old value. Like a floating-point field, a
    // nullable or other unmodeled struct field records only the write effect.
    // Each read is independent. Increments and compound assignments still
    // require a supported operation on the old value.
    // initializing: the field is the backing field of an `init` accessor, which
    // the compiler declares readonly because only that accessor stores it.
    internal static bool IsSupportedFieldWrite(IFieldSymbol field, IAssemblySymbol sourceAssembly, bool simpleAssignment = false, bool initializing = false)
    {
        field = RepositoryParameterGuard.NotNull(field, nameof(field));
        sourceAssembly = RepositoryParameterGuard.NotNull(sourceAssembly, nameof(sourceAssembly));
        return HasIndependentFieldStorage(field) && SymbolEqualityComparer.Default.Equals(field.ContainingAssembly, sourceAssembly) &&
            field.ContainingType.IsReferenceType && !field.IsVolatile && (!field.IsReadOnly || initializing) && !field.IsConst &&
            (IsScalar(field.Type) || IsReferenceDomain(field.Type) || IsFloatingPoint(field.Type) ||
                simpleAssignment && IsStructFieldType(field.Type) && !IsModeledStruct(field.Type)) &&
            // Only a static store can trigger the declaring type's initializer.
            (!field.IsStatic || field.ContainingType.StaticConstructors.Length == 0);
    }

    // The backing field of an auto-property of a class whose value is a type
    // parameter or a modeled struct, stored by a plain assignment. Only the
    // accessor can write it, so a modeled struct is stored with its value. A T
    // slot has no field member, so its store forgets every field: at a
    // construction of the type it can be a modeled one.
    // readOnlyStore: the caller is an init accessor or constructor store.
    internal static bool IsAutoPropertyValueStore(IFieldSymbol field, IAssemblySymbol sourceAssembly, bool readOnlyStore = false)
    {
        field = RepositoryParameterGuard.NotNull(field, nameof(field));
        sourceAssembly = RepositoryParameterGuard.NotNull(sourceAssembly, nameof(sourceAssembly));
        return field is { IsStatic: false, IsVolatile: false, IsConst: false, ContainingType.IsReferenceType: true } &&
            (!field.IsReadOnly || readOnlyStore) && (field.Type is ITypeParameterSymbol || IsModeledStruct(field.Type)) &&
            HasIndependentFieldStorage(field) && SymbolEqualityComparer.Default.Equals(field.ContainingAssembly, sourceAssembly);
    }

    // An open type parameter can alias a modeled field at a concrete
    // instantiation. Only a known struct type is eligible here.
    private static bool IsStructFieldType(ITypeSymbol type)
    {
        return type is INamedTypeSymbol { TypeKind: TypeKind.Struct, IsRefLikeType: false };
    }

    // A source struct whose instance fields hold scalars, references or other
    // such structs. Its value is modeled as a reference to an immutable
    // object, and null stands for default(S): the two cannot be told apart,
    // because every modeled read of a struct value is guarded and returns the
    // field's default for null, boxing yields an unconstrained reference, and
    // C# has no reference comparison of struct values. Construction is the
    // only store into such an object. A readonly struct has no other
    // mutation; a mutation of a variable of a mutable one builds a new object
    // and assigns it to the variable, which is value semantics.
    internal static bool IsModeledStruct(ITypeSymbol? type)
    {
        return type is INamedTypeSymbol { TypeKind: TypeKind.Struct } named &&
            s_modeledStructs.GetValue(named, static asked => new(IsModeledStruct(asked, 0))).Value;
    }

    // The declaration alone decides it, and every read of a field and every
    // call of a member asks. A nested field's answer depends on its depth, so
    // only the answer for the type itself is kept.
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<INamedTypeSymbol, System.Runtime.CompilerServices.StrongBox<bool>>
        s_modeledStructs = new();

    // A modeled struct that is not readonly: a store into one of its fields,
    // or a call of one of its members that is not readonly, can change a
    // variable that holds it.
    internal static bool IsMutableModeledStruct(ITypeSymbol? type)
    { return type is INamedTypeSymbol { IsReadOnly: false } && IsModeledStruct(type); }

    private static bool IsModeledStruct(ITypeSymbol? type, int depth)
    {
        if (depth > 8 || type is not INamedTypeSymbol
            {
                TypeKind: TypeKind.Struct, IsRefLikeType: false, IsRecord: false, IsGenericType: false,
                SpecialType: SpecialType.None, IsUnmanagedType: var _
            } named ||
            named.DeclaringSyntaxReferences.IsEmpty || named.ContainingType is { IsGenericType: true } ||
            named.GetAttributes().Any(static attribute => attribute.AttributeClass is
            {
                Name: "StructLayoutAttribute", ContainingNamespace: { Name: "InteropServices" }
            }))
        { return false; }
        // A primary constructor's parameters can be state that no declared
        // field holds.
        if (!named.IsReadOnly && named.DeclaringSyntaxReferences.Any(static reference =>
            reference.GetSyntax() is not Microsoft.CodeAnalysis.CSharp.Syntax.StructDeclarationSyntax { ParameterList: null }))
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

    // C# lets only an instance constructor or `init` accessor of the declaring
    // type assign a readonly instance field, and only through its own `this`:
    // the object under construction. Such a store is modeled like any other
    // instance store. A store through another instance of the type, or from any
    // other member, is not. A constructor of a mutable modeled struct stores any
    // of its own fields through `this` the same way. A struct's `init` accessor
    // stays out.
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
            HasIndependentFieldStorage(field) && SymbolEqualityComparer.Default.Equals(field.ContainingAssembly, sourceAssembly) &&
            (IsScalar(field.Type) || IsReferenceDomain(field.Type) || IsModeledStruct(field.Type) ||
                IsStructFieldType(field.Type) && field.ContainingType.IsReferenceType) &&
            (field.ContainingType.IsReferenceType || IsModeledStruct(field.ContainingType));
    }

    // The backing field of a get-only auto-property, which a constructor of
    // its type assigns by assigning the property.
    internal static IFieldSymbol? GetOnlyAutoPropertyField(IPropertySymbol property)
    {
        property = RepositoryParameterGuard.NotNull(property, nameof(property));
        if (property.IsStatic || property.IsIndexer || property.IsVirtual || property.IsOverride || property.IsAbstract ||
            property.SetMethod != null || property.GetMethod is not { } getter ||
            getter.DeclaringSyntaxReferences.Length != 1 ||
            getter.DeclaringSyntaxReferences[0].GetSyntax() is not Microsoft.CodeAnalysis.CSharp.Syntax.AccessorDeclarationSyntax { Body: null, ExpressionBody: null })
        { return null; }
        return property.ContainingType.GetMembers().OfType<IFieldSymbol>()
            .FirstOrDefault(field => SymbolEqualityComparer.Default.Equals(field.AssociatedSymbol, property));
    }

    // The backing field of an instance auto-property of a mutable modeled
    // struct whose accessors are both compiler-implemented: its setter, or
    // init accessor, only stores that field.
    internal static IFieldSymbol? StructAutoPropertyField(IPropertySymbol property)
    {
        property = RepositoryParameterGuard.NotNull(property, nameof(property));
        if (property.IsStatic || property.IsIndexer || property.IsAbstract || property.IsExtern ||
            !IsMutableModeledStruct(property.ContainingType) ||
            property.GetMethod is not { } getter || property.SetMethod is not { } setter ||
            HasSynchronizedEntry(getter) || HasSynchronizedEntry(setter) ||
            !IsCompilerAccessor(getter) || !IsCompilerAccessor(setter))
        { return null; }
        return property.ContainingType.GetMembers().OfType<IFieldSymbol>()
            .FirstOrDefault(field => SymbolEqualityComparer.Default.Equals(field.AssociatedSymbol, property));

        static bool IsCompilerAccessor(IMethodSymbol accessor)
        {
            accessor = RepositoryParameterGuard.NotNull(accessor, nameof(accessor));
            return accessor.DeclaringSyntaxReferences.Length == 1 &&
                accessor.DeclaringSyntaxReferences[0].GetSyntax() is Microsoft.CodeAnalysis.CSharp.Syntax.AccessorDeclarationSyntax { Body: null, ExpressionBody: null };
        }
    }

    // The backing field of a static get-only auto-property, whose getter
    // only reads it.
    internal static IFieldSymbol? StaticGetOnlyAutoPropertyField(IPropertySymbol property)
    {
        property = RepositoryParameterGuard.NotNull(property, nameof(property));
        if (!property.IsStatic || property.IsIndexer || property.IsAbstract || property.IsExtern ||
            property.SetMethod != null || property.GetMethod is not { } getter || HasSynchronizedEntry(getter) ||
            getter.DeclaringSyntaxReferences.Length != 1 ||
            getter.DeclaringSyntaxReferences[0].GetSyntax() is not Microsoft.CodeAnalysis.CSharp.Syntax.AccessorDeclarationSyntax { Body: null, ExpressionBody: null })
        { return null; }
        return property.ContainingType.GetMembers().OfType<IFieldSymbol>()
            .FirstOrDefault(field => SymbolEqualityComparer.Default.Equals(field.AssociatedSymbol, property));
    }

    // An instance field read runs no code; its only fault is a null receiver.
    // A static field read runs no code when its type has no initializer.
    // A scalar or reference instance field of a class is modeled; any other
    // field read is an approximation.
    internal static bool IsSupportedFieldRead(IFieldSymbol field)
    {
        field = RepositoryParameterGuard.NotNull(field, nameof(field));
        return HasIndependentFieldStorage(field) && !field.IsVolatile && !field.HasConstantValue && IsValueDomain(field.Type) &&
            (field.IsStatic ? field.ContainingType.StaticConstructors.Length == 0
                : field.ContainingType.IsReferenceType || IsModeledStruct(field.ContainingType));
    }

    // A static field read whose type has an initializer: the read first runs
    // that initializer, so only a caller that admits it may model the read.
    // A [ThreadStatic] field holds a separate value on each thread, so the
    // initializer's stores reach only the thread that runs it; such a read is
    // not modeled this way.
    internal static bool IsStaticFieldReadAfterInitialization(IFieldSymbol field)
    {
        field = RepositoryParameterGuard.NotNull(field, nameof(field));
        return field.IsStatic && HasIndependentFieldStorage(field) && !field.IsVolatile && !field.HasConstantValue &&
            !field.GetAttributes().Any(static attribute => attribute.AttributeClass is
            {
                Name: "ThreadStaticAttribute",
                ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true }
            }) &&
            IsValueDomain(field.Type);
    }

    // A store into a mutable static of a class whose type has an
    // initializer: the store first runs that initializer, so only a caller
    // that admits it may model the store, which is then the same static
    // write as in a type with no initializer. A readonly static stays out:
    // only the type's own initialization may store it. A thread-static one
    // stays out too: each thread runs its initializer's stores on its own.
    internal static bool IsStaticFieldWriteAfterInitialization(IFieldSymbol field, IAssemblySymbol sourceAssembly, bool simpleAssignment = false)
    {
        field = RepositoryParameterGuard.NotNull(field, nameof(field));
        sourceAssembly = RepositoryParameterGuard.NotNull(sourceAssembly, nameof(sourceAssembly));
        return field is { IsStatic: true, IsVolatile: false, IsReadOnly: false, IsConst: false } &&
            SymbolEqualityComparer.Default.Equals(field.ContainingAssembly, sourceAssembly) &&
            (IsScalar(field.Type) || IsReferenceDomain(field.Type) || IsFloatingPoint(field.Type) ||
                simpleAssignment && IsStructFieldType(field.Type)) && field.ContainingType.IsReferenceType &&
            !field.GetAttributes().Any(static attribute => attribute.AttributeClass is
            {
                Name: "ThreadStaticAttribute",
                ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true }
            });
    }

    internal static TotalScalarRule FieldRead(IrFactory factory, IrTerm value, IrTerm? receiver)
    {
        factory = RepositoryParameterGuard.NotNull(factory, nameof(factory));
        value = RepositoryParameterGuard.NotNull(value, nameof(value));
        return FieldWrite(factory, value, receiver);
    }

    // The field a nonvirtual property getter returns directly: an
    // auto-property's backing field, or a getter whose whole body returns one
    // field of the same instance or type.
    // `base.Property` calls the getter without virtual dispatch.
    internal static bool IsBaseAccess(IOperation? instance)
    {
        return instance is IInstanceReferenceOperation && instance.Syntax is Microsoft.CodeAnalysis.CSharp.Syntax.BaseExpressionSyntax;
    }

    // A read-modify-write through the property calls its getter too, so the
    // backing field stands for that read only when the getter is also
    // compiler-implemented. A C# 14 `field`-backed property may pair an
    // automatic setter with a getter that has a body.
    private static bool IsAutoGetter(IMethodSymbol? getter)
    {
        return getter is { } method && !HasSynchronizedEntry(method) && method.DeclaringSyntaxReferences.Length == 1 &&
            method.DeclaringSyntaxReferences[0].GetSyntax() is Microsoft.CodeAnalysis.CSharp.Syntax.AccessorDeclarationSyntax { Body: null, ExpressionBody: null };
    }

    // The backing field a nonvirtual auto-property's setter stores.
    internal static IFieldSymbol? SetterField(IPropertySymbol property, bool readsValue = false)
    {
        if (property.IsIndexer || property.IsVirtual || property.IsOverride || property.IsAbstract ||
            property.SetMethod is not { IsInitOnly: false } setter || HasSynchronizedEntry(setter) ||
            readsValue && !IsAutoGetter(property.GetMethod) ||
            !property.IsStatic && !property.ContainingType.IsReferenceType ||
            setter.DeclaringSyntaxReferences.Length != 1 ||
            setter.DeclaringSyntaxReferences[0].GetSyntax() is not Microsoft.CodeAnalysis.CSharp.Syntax.AccessorDeclarationSyntax { Body: null, ExpressionBody: null })
        { return null; }
        return property.ContainingType.GetMembers().OfType<IFieldSymbol>()
            .FirstOrDefault(field => SymbolEqualityComparer.Default.Equals(field.AssociatedSymbol, property));
    }

    // The backing field an `init` accessor of a nonvirtual auto-property of a
    // class stores. C# lets only an object initializer, a `with` expression and
    // the type's own constructors and init accessors call it, so a store here
    // is the one a `set` accessor of the same property would make.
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

    // admits: which backing or returned field the read may stand for;
    // IsSupportedFieldRead when none is given.
    internal static IFieldSymbol? GetterField(IPropertySymbol property, bool nonVirtual = false, Func<IFieldSymbol, bool>? admits = null)
    {
        admits ??= IsSupportedFieldRead;
        if (property.IsIndexer || !nonVirtual && (property.IsVirtual || property.IsOverride) ||
            property.IsAbstract || property.GetMethod is not { } getter || HasSynchronizedEntry(getter) ||
            !property.IsStatic && !property.ContainingType.IsReferenceType && !IsModeledStruct(property.ContainingType))
        { return null; }
        return ReturnedField(property, getter, BackingField(property), admits);
    }

    // Build the backing-field map for a type in one O(N) pass so types with
    // thousands of properties do not scan GetMembers() quadratically.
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

    // The field a property's getter only returns: its backing field, or a
    // field of its own type that its whole body names.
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

    // The receiver of a read of an instance field, or of a property whose
    // getter only returns one, of a struct the heap model does not hold. A
    // struct is a value, so nothing read from one copy says anything about
    // another: the value read is unknown. The read runs no code, since a
    // getter is one only where its type declares no static constructor for the
    // call to run.
    internal static IOperation? UnmodeledStructReadReceiver(IOperation operation)
    {
        return operation switch
        {
            IFieldReferenceOperation { Instance: { } receiver, Field: var field } when IsUnmodeledStructField(field) => receiver,
            IPropertyReferenceOperation
            {
                Instance: { } receiver, Arguments.Length: 0,
                Property: { IsStatic: false, IsIndexer: false, IsAbstract: false, IsExtern: false, GetMethod: { } getter } property
            } when HasUnmodeledContents(property.ContainingType) && !HasSynchronizedEntry(getter) &&
                property.ContainingType.StaticConstructors.All(static constructor => constructor.IsImplicitlyDeclared) &&
                ReturnedField(property, getter, BackingField(property), IsUnmodeledStructField) != null => receiver,
            _ => null
        };
    }

    // A source-defined ValueTuple can run arbitrary constructor code, so each
    // constructed type must be the framework's. Past seven elements the
    // compiler nests the rest in the eighth parameter, whose check a nested
    // framework tuple always passes.
    internal static ITupleOperation? FrameworkTupleLiteral(IOperation operation)
    {
        operation = RepositoryParameterGuard.NotNull(operation, nameof(operation));
        // A target-typed literal may have a conversion that only changes
        // element names. All actual conversions must be in the elements.
        if (operation is IConversionOperation
            {
                OperatorMethod: null, IsTryCast: false, Conversion: { Exists: true, IsUserDefined: false },
                Type: INamedTypeSymbol { IsTupleType: true } target,
                Operand: ITupleOperation { Type: INamedTypeSymbol { IsTupleType: true } source } literal
            } && SymbolEqualityComparer.Default.Equals(source.TupleUnderlyingType ?? source, target.TupleUnderlyingType ?? target))
        { operation = literal; }
        return operation is ITupleOperation { Elements.Length: >= 2, Type: INamedTypeSymbol { IsTupleType: true } type } tuple &&
            IsFrameworkTupleConstruction(type) && IsUnmodeledStruct(type) ? tuple : null;
    }

    private static bool IsFrameworkTupleConstruction(INamedTypeSymbol type)
    {
        for (var level = type; IsFrameworkSymbol(level.OriginalDefinition); level = (INamedTypeSymbol)level.TypeArguments[7])
        {
            if (level.Arity < 8)
            { return true; }
        }
        return false;
    }

    // The targets of `(a, b) = value` or `var (a, b) = value`, when `value` is
    // a framework tuple of two to seven elements and every target is a local
    // or by-value parameter of its element's type, a vector element, an
    // instance field, an auto-property or a discard. A conversion
    // between an element and its target, a nested tuple and a deconstruction
    // through a `Deconstruct` method are not admitted. Default when not.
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
            HasUnmodeledContents(field.ContainingType) && IsValueDomain(field.Type);
    }

    // A ref struct is not modeled either. A value read from one of its plain
    // fields is as unknown as one read from any other such struct.
    private static bool HasUnmodeledContents(ITypeSymbol type)
    {
        return IsUnmodeledStruct(type) ||
            type is INamedTypeSymbol { TypeKind: TypeKind.Struct, IsRefLikeType: true, SpecialType: SpecialType.None };
    }

    // A C# 14 `field` getter can do more than return the field that backs it,
    // as `get => field + 1` does, so the field stands for it only when it does
    // not. A positional record property has no accessor syntax of its own.
    private static bool ReturnsItsBackingField(IMethodSymbol getter)
    {
        return getter.DeclaringSyntaxReferences.All(static reference => reference.GetSyntax() switch
        {
            Microsoft.CodeAnalysis.CSharp.Syntax.AccessorDeclarationSyntax { Body: null, ExpressionBody: null } => true,
            Microsoft.CodeAnalysis.CSharp.Syntax.ParameterSyntax => true,
            var syntax => ReturnedExpression(syntax) is Microsoft.CodeAnalysis.CSharp.Syntax.FieldExpressionSyntax
        });
    }

    // A getter of a property with a backing field that does more than return
    // that field.
    internal static bool IsComputingFieldGetter(IMethodSymbol getter)
    {
        getter = RepositoryParameterGuard.NotNull(getter, nameof(getter));
        return getter.AssociatedSymbol is IPropertySymbol property && !ReturnsItsBackingField(getter) &&
            BackingField(property) != null;
    }

    // The expression a getter's whole body returns.
    private static Microsoft.CodeAnalysis.CSharp.Syntax.ExpressionSyntax? ReturnedExpression(SyntaxNode getter)
    {
        var expression = getter switch
        {
            Microsoft.CodeAnalysis.CSharp.Syntax.AccessorDeclarationSyntax { ExpressionBody: { } arrow } => arrow.Expression,
            Microsoft.CodeAnalysis.CSharp.Syntax.AccessorDeclarationSyntax { Body.Statements: { Count: 1 } statements } =>
                (statements[0] as Microsoft.CodeAnalysis.CSharp.Syntax.ReturnStatementSyntax)?.Expression,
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
