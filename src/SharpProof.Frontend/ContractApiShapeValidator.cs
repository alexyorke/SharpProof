using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;

namespace SharpProof.Frontend;

internal sealed class ContractApiShapeValidator
{
    private readonly INamedTypeSymbol? _conditionalAttribute;
    private readonly ContractApiMetadataNameMatcher _metadataNames;
    private readonly MetadataReader? _contractMetadata;
    private readonly ImmutableHashSet<string>? _referencedAssemblyNames;

    // contractMetadata is the authenticated metadata of the attributes assembly, or null when it
    // could not be read. referencedAssemblyNames is the set of assemblies the compilation references,
    // or null to disable the metadata fallback. Only an unbound ConditionalAttribute depends on either.
    internal ContractApiShapeValidator(
        INamedTypeSymbol? conditionalAttribute,
        ContractApiMetadataNameMatcher metadataNames,
        MetadataReader? contractMetadata,
        ImmutableHashSet<string>? referencedAssemblyNames = null)
    {
        metadataNames = RepositoryParameterGuard.NotNull(metadataNames, nameof(metadataNames));
        _conditionalAttribute = conditionalAttribute;
        _metadataNames = metadataNames;
        _contractMetadata = contractMetadata;
        _referencedAssemblyNames = referencedAssemblyNames;
    }

    // ValueAtReturn is optional, so a contract API that predates it still
    // resolves; its postconditions just cannot name an out parameter.
    internal (IMethodSymbol Result, IMethodSymbol Old, IMethodSymbol? ValueAtReturn)? TryResolve(
        INamedTypeSymbol contract)
    {
        if (contract is not
            {
                TypeKind: TypeKind.Class,
                Arity: 0
            } ||
            !IsStaticContract(contract) ||
            !HasConditionalSymbol(contract) ||
            !HasSingleClause(contract, ContractApiMetadata.RequiresMethodName) ||
            !HasSingleClause(contract, ContractApiMetadata.EnsuresMethodName) ||
            !HasSingleClause(contract, ContractApiMetadata.AssumeMethodName))
        {
            return null;
        }

        var result = GetSingleGenericIdentityMethod(
            contract,
            ContractApiMetadata.ResultMethodName,
            parameterCount: 0);
        var old = GetSingleGenericIdentityMethod(
            contract,
            ContractApiMetadata.OldMethodName,
            parameterCount: 1);
        var valueAtReturn = GetSingleGenericIdentityMethod(
            contract,
            ContractApiMetadata.ValueAtReturnMethodName,
            parameterCount: 1,
            RefKind.Out);
        return result is { } resultMethod && old is { } oldMethod
            ? (resultMethod, oldMethod, valueAtReturn)
            : null;
    }

    private bool IsStaticContract(INamedTypeSymbol contract)
    {
        contract = RepositoryParameterGuard.NotNull(contract, nameof(contract));
        if (contract.IsStatic)
        { return true; }
        // VB imports C# static classes as NotInheritable. Verify both CLR
        // flags against the same authenticated module used for the clauses.
        if (contract.Language != LanguageNames.VisualBasic || _contractMetadata is not { } reader ||
            MetadataTokens.Handle(contract.MetadataToken).Kind != HandleKind.TypeDefinition)
        { return false; }
        var handle = (TypeDefinitionHandle)MetadataTokens.Handle(contract.MetadataToken);
        const TypeAttributes required = TypeAttributes.Abstract | TypeAttributes.Sealed;
        return (reader.GetTypeDefinition(handle).Attributes & required) == required;
    }

    private bool HasSingleClause(
        INamedTypeSymbol contract,
        string name)
    {
        return GetSingleMethod(contract, name) is
        {
            MethodKind: MethodKind.Ordinary,
            DeclaredAccessibility: Accessibility.Public,
            IsStatic: true,
            Arity: 0,
            ReturnsVoid: true
        } method &&
            method.Parameters.Length == 1 &&
            method.Parameters[0] is
            {
                RefKind: RefKind.None,
                ScopedKind: ScopedKind.None,
                IsParams: false,
                IsOptional: false,
                Type.SpecialType: SpecialType.System_Boolean
            } &&
            HasOnlyElidingConditionalAttribute(method);
    }

    private bool HasOnlyElidingConditionalAttribute(IMethodSymbol method)
    {
        if (_conditionalAttribute == null)
        {
            return false;
        }

        AttributeData? attribute = null;
        var count = 0;
        foreach (var candidate in method.GetAttributes())
        {
            if (!_metadataNames.Matches(
                    candidate.AttributeClass,
                    ContractApiMetadata.ConditionalAttribute))
            {
                continue;
            }

            count++;
            attribute ??= candidate;
        }

        var attributeClass = attribute?.AttributeClass;
        if (count != 1 || attributeClass is null)
        {
            return false;
        }

        if (attributeClass.TypeKind == TypeKind.Error)
        {
            // The compilation cannot bind the attribute through the core assembly it names, so Roslyn
            // gives it no constructor arguments. The authenticated metadata of the attributes assembly
            // supplies the symbol only when the compilation references that core assembly. Without the
            // reference the attribute cannot be bound at all, so the metadata must not stand in for it.
            return _contractMetadata is { } metadata &&
                _referencedAssemblyNames is { } referencedAssemblyNames &&
                ContractApiConditionalMetadata.TryReadSingleConditionalSymbol(
                    metadata,
                    ContractApiMetadata.Contract,
                    method.Name,
                    referencedAssemblyNames,
                    out var symbol) &&
                symbol == ContractApiCatalog.ConditionalSymbol;
        }

        return SymbolEqualityComparer.Default.Equals(
                attributeClass.OriginalDefinition,
                _conditionalAttribute.OriginalDefinition) &&
            attribute!.ConstructorArguments.Length == 1 &&
            attribute.ConstructorArguments[0] is
            {
                Kind: TypedConstantKind.Primitive,
                Value: ContractApiCatalog.ConditionalSymbol
            };
    }

    private static bool HasConditionalSymbol(INamedTypeSymbol contract)
    {
        var members = contract.GetMembers("ConditionalSymbol");
        return members.Length == 1 &&
            members[0] is IFieldSymbol
            {
                DeclaredAccessibility: Accessibility.Public,
                IsStatic: true,
                IsConst: true,
                Type.SpecialType: SpecialType.System_String,
                ConstantValue: ContractApiCatalog.ConditionalSymbol
            };
    }

    private static IMethodSymbol? GetSingleGenericIdentityMethod(
        INamedTypeSymbol contract,
        string name,
        int parameterCount,
        RefKind parameterRefKind = RefKind.None)
    {
        if (GetSingleMethod(contract, name) is not
            {
                MethodKind: MethodKind.Ordinary,
                DeclaredAccessibility: Accessibility.Public,
                IsStatic: true,
                Arity: 1,
                ReturnsByRef: false,
                ReturnsByRefReadonly: false
            } method ||
            method.Parameters.Length != parameterCount ||
            !HasUnconstrainedTypeParameter(method.TypeParameters[0]) ||
            !SymbolEqualityComparer.Default.Equals(
                method.ReturnType,
                method.TypeParameters[0]) ||
            (parameterCount != 0 && (method.Parameters[0] is not
            {
                IsParams: false,
                IsOptional: false
            } parameter || parameter.RefKind != parameterRefKind ||
            // An out parameter is implicitly scoped.
            parameter.ScopedKind != (parameterRefKind == RefKind.Out ? ScopedKind.ScopedRef : ScopedKind.None) ||
            !SymbolEqualityComparer.Default.Equals(
                parameter.Type,
                method.TypeParameters[0]))))
        {
            return null;
        }

        return method;
    }

    private static IMethodSymbol? GetSingleMethod(
        INamedTypeSymbol contract,
        string name)
    {
        IMethodSymbol? member = null;
        var count = 0;
        foreach (var candidate in contract.GetMembers(name))
        {
            if (candidate is not IMethodSymbol candidateMethod)
            {
                continue;
            }

            count++;
            if (count > 1)
            {
                return null;
            }
            member = candidateMethod;
        }
        return member;
    }

    private static bool HasUnconstrainedTypeParameter(
        ITypeParameterSymbol parameter)
    {
        return !parameter.HasConstructorConstraint &&
            !parameter.HasReferenceTypeConstraint &&
            !parameter.HasValueTypeConstraint &&
            !parameter.HasNotNullConstraint &&
            !parameter.HasUnmanagedTypeConstraint &&
            parameter.ConstraintTypes.IsDefaultOrEmpty;
    }

}
