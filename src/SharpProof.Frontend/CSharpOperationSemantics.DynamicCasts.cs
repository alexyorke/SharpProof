using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace SharpProof.Frontend;

// An object whose class implements IDynamicInterfaceCastable answers for
// interfaces it does not declare: a cast, a type test or an array store that
// asks it runs its code (SEMANTICS.md). These decide which
// values can be such an object and which types can ask one.
internal static partial class CSharpOperationSemantics
{
    internal static bool ImplementsDynamicCasting(ITypeSymbol type)
    {
        type = RepositoryParameterGuard.NotNull(type, nameof(type));
        return type.AllInterfaces.Any(static candidate => candidate is
        {
            MetadataName: "IDynamicInterfaceCastable",
            ContainingNamespace: { Name: "InteropServices", ContainingNamespace: { Name: "Runtime", ContainingNamespace.Name: "System" } }
        });
    }

    // Whether a type may be an interface at run time.
    internal static bool MayBeInterface(ITypeSymbol type)
    {
        type = RepositoryParameterGuard.NotNull(type, nameof(type));
        // A class constraint makes the argument a class, delegate, array or enum.
        return type.TypeKind == TypeKind.Interface || type is ITypeParameterSymbol { HasValueTypeConstraint: false } parameter &&
            !parameter.ConstraintTypes.Any(static constraint => constraint.TypeKind == TypeKind.Class);
    }

    // Whether a value of this static type may be an object that answers for
    // interfaces at run time. The runtime ignores the interface on a struct,
    // and arrays, delegates and strings cannot implement it.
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

    // As above for an evaluated value: null is no object, and a `new`
    // expression's class is exact.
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
