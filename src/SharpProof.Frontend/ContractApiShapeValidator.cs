using System.Reflection.Metadata;

namespace SharpProof.Frontend;

internal sealed class ContractApiShapeValidator
{
    private readonly INamedTypeSymbol? _conditionalAttribute;
    private readonly MetadataReader? _contractMetadata;
    private readonly ImmutableHashSet<string>? _referencedAssemblyNames;

    internal ContractApiShapeValidator(
        INamedTypeSymbol? conditionalAttribute,
        MetadataReader? contractMetadata,
        ImmutableHashSet<string>? referencedAssemblyNames = null)
    {
        _conditionalAttribute = conditionalAttribute;
        _contractMetadata = contractMetadata;
        _referencedAssemblyNames = referencedAssemblyNames;
    }

    internal (IMethodSymbol Result, IMethodSymbol Old, IMethodSymbol? ValueAtReturn)? TryResolve(
        INamedTypeSymbol contract)
    {
        if (contract is not
            {
                TypeKind: TypeKind.Class,
                IsStatic: true,
                Arity: 0
            } ||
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

    private bool HasSingleClause(
        INamedTypeSymbol contract,
        string name)
    {
        return GetSingleMatchingMethod(
            contract,
            name,
            method => method is
            {
                MethodKind: MethodKind.Ordinary,
                DeclaredAccessibility: Accessibility.Public,
                IsStatic: true,
                Arity: 0,
                ReturnsVoid: true
            } &&
            method.Parameters.Length == 1 &&
            method.Parameters[0] is
            {
                RefKind: RefKind.None,
                ScopedKind: ScopedKind.None,
                IsParams: false,
                IsOptional: false,
                Type.SpecialType: SpecialType.System_Boolean
            } &&
            HasOnlyElidingConditionalAttribute(method)) != null;
    }

    private bool HasOnlyElidingConditionalAttribute(IMethodSymbol method)
    {
        if (_conditionalAttribute == null)
        {
            return false;
        }

        var candidates = method.GetAttributes()
            .Where(candidate => MetadataTypeName.Matches(
                candidate.AttributeClass,
                ContractApiMetadata.ConditionalAttribute))
            .ToArray();
        if (candidates.Length != 1 || candidates[0].AttributeClass is not { } attributeClass)
        {
            return false;
        }

        var attribute = candidates[0];

        if (attributeClass.TypeKind == TypeKind.Error)
        {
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
        var fields = contract.GetMembers("ConditionalSymbol").OfType<IFieldSymbol>().ToArray();
        return fields.Length == 1 && fields[0] is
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
        return GetSingleMatchingMethod(
            contract,
            name,
            method => method is
            {
                MethodKind: MethodKind.Ordinary,
                DeclaredAccessibility: Accessibility.Public,
                IsStatic: true,
                Arity: 1,
                ReturnsByRef: false,
                ReturnsByRefReadonly: false
            } &&
            method.Parameters.Length == parameterCount &&
            HasUnconstrainedTypeParameter(method.TypeParameters[0]) &&
            SymbolEqualityComparer.Default.Equals(
                method.ReturnType,
                method.TypeParameters[0]) &&
            (parameterCount == 0 || (method.Parameters[0] is
            {
                IsParams: false,
                IsOptional: false
            } parameter && parameter.RefKind == parameterRefKind &&
            parameter.ScopedKind == (parameterRefKind == RefKind.Out ? ScopedKind.ScopedRef : ScopedKind.None) &&
            SymbolEqualityComparer.Default.Equals(
                parameter.Type,
                method.TypeParameters[0]))));
    }

    private static IMethodSymbol? GetSingleMatchingMethod(
        INamedTypeSymbol contract,
        string name,
        Func<IMethodSymbol, bool> matches)
    {
        var selected = contract.GetMembers(name).OfType<IMethodSymbol>().Where(matches).ToArray();
        return selected.Length == 1 ? selected[0] : null;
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
