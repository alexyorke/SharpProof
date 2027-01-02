namespace SharpProof.Frontend;

internal static class ResourceStorageKinds
{
    internal static ResourceStorageKind Primitive(SpecialType type, bool includeFloatingPoint)
    {
        return type switch
        {
            SpecialType.System_Boolean => ResourceStorageKind.Byte,
            SpecialType.System_IntPtr or SpecialType.System_UIntPtr => ResourceStorageKind.NativeInteger,
            SpecialType.System_Single when includeFloatingPoint => ResourceStorageKind.Word32,
            SpecialType.System_Double when includeFloatingPoint => ResourceStorageKind.Word64,
            _ when CSharpOperationSemantics.TryGetScalarInteger(type, out var integer) => integer.BitWidth switch { 8 => ResourceStorageKind.Byte, 16 => ResourceStorageKind.Word16, 32 => ResourceStorageKind.Word32, _ => ResourceStorageKind.Word64 },
            _ => ResourceStorageKind.Unspecified
        };
    }
}
