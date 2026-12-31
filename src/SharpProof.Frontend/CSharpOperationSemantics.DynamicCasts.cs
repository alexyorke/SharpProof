using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace SharpProof.Frontend;

internal static partial class CSharpOperationSemantics
{
    // System.Runtime.InteropServices.IDynamicInterfaceCastable (dotnet/runtime
    // v10.0.0, System.Private.CoreLib/src/System/Runtime/InteropServices/
    // IDynamicInterfaceCastable.cs): the cast-failure participation interface,
    // not a Microsoft.CSharp runtime-binder site.
    internal static bool ImplementsDynamicCasting(ITypeSymbol type)
    {
        type = RepositoryParameterGuard.NotNull(type, nameof(type));
        return type.AllInterfaces.Any(static candidate => candidate is
        {
            MetadataName: "IDynamicInterfaceCastable",
            ContainingNamespace: { Name: "InteropServices", ContainingNamespace: { Name: "Runtime", ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true } } }
        });
    }

    internal static bool MayBeInterface(ITypeSymbol type)
    {
        type = RepositoryParameterGuard.NotNull(type, nameof(type));
        return type.TypeKind == TypeKind.Interface || type is ITypeParameterSymbol { HasValueTypeConstraint: false } parameter &&
            !parameter.ConstraintTypes.Any(static constraint => constraint.TypeKind == TypeKind.Class);
    }

    internal static bool MayCastDynamically(ITypeSymbol? type)
    {
        return type?.TypeKind switch
        {
            TypeKind.Interface or TypeKind.Dynamic => true,
            TypeKind.TypeParameter => !type.IsValueType,
            TypeKind.Class => type.SpecialType is not (SpecialType.System_ValueType or SpecialType.System_Enum or
                    SpecialType.System_Array or SpecialType.System_Delegate or SpecialType.System_MulticastDelegate or
                    SpecialType.System_String) &&
                (!type.IsSealed || ImplementsDynamicCasting(type)),
            _ => false
        };
    }

    internal static bool MayCastDynamically(IOperation value, ITypeSymbol? type)
    {
        value = RepositoryParameterGuard.NotNull(value, nameof(value));
        while (value is IConversionOperation { OperatorMethod: null, IsTryCast: false, Conversion: { IsImplicit: true, IsUserDefined: false } } conversion &&
            (conversion.Conversion.IsIdentity || conversion.Conversion.IsReference))
        { value = conversion.Operand; }
        if (value.ConstantValue is { HasValue: true, Value: null })
        { return false; }
        return value is IObjectCreationOperation { Type: { TypeKind: TypeKind.Class } created }
            ? ImplementsDynamicCasting(created)
            : MayCastDynamically(type);
    }
}
