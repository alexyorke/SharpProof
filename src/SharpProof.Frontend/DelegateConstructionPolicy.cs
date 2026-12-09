using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace SharpProof.Frontend;

// Delegate symbols can hide nonconforming metadata members. A conversion
// cannot assume its constructor and type initialization have no effects
// until the delegate's original definition has been inspected.
internal static class DelegateConstructionPolicy
{
    private const int MaximumMethods = 4096;

    internal static bool HasSafeConstruction(INamedTypeSymbol type, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        type = RepositoryParameterGuard.NotNull(type, nameof(type)).OriginalDefinition;
        if (type.TypeKind != TypeKind.Delegate || type.BaseType?.SpecialType != SpecialType.System_MulticastDelegate)
        { return false; }
        if (type.MetadataToken == 0)
        {
            return !type.DeclaringSyntaxReferences.IsEmpty && type.DeclaringSyntaxReferences.All(reference =>
                reference.GetSyntax(cancellationToken) is DelegateDeclarationSyntax);
        }
        try
        {
            if (type.ContainingModule.GetMetadata() is not { } metadata)
            { return false; }
            var reader = metadata.GetMetadataReader();
            var handle = System.Reflection.Metadata.Ecma335.MetadataTokens.Handle(type.MetadataToken);
            if (handle.Kind != System.Reflection.Metadata.HandleKind.TypeDefinition)
            { return false; }
            var delegateDefinition = reader.GetTypeDefinition((System.Reflection.Metadata.TypeDefinitionHandle)handle);
            if ((delegateDefinition.Attributes & System.Reflection.TypeAttributes.Sealed) == 0 ||
                (delegateDefinition.Attributes & (System.Reflection.TypeAttributes.Abstract | System.Reflection.TypeAttributes.Interface)) != 0)
            { return false; }
            var constructors = 0;
            var invocations = 0;
            var remaining = MaximumMethods;
            foreach (var method in delegateDefinition.GetMethods())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (--remaining < 0)
                { return false; }
                var definition = reader.GetMethodDefinition(method);
                if (reader.StringComparer.Equals(definition.Name, ".cctor"))
                { return false; }
                if (reader.StringComparer.Equals(definition.Name, "Invoke"))
                {
                    invocations++;
                    var invocationAttributes = definition.Attributes;
                    const System.Reflection.MethodAttributes invokeRequired = System.Reflection.MethodAttributes.Virtual | System.Reflection.MethodAttributes.NewSlot;
                    if ((invocationAttributes & System.Reflection.MethodAttributes.MemberAccessMask) != System.Reflection.MethodAttributes.Public ||
                        (invocationAttributes & invokeRequired) != invokeRequired ||
                        (invocationAttributes & (System.Reflection.MethodAttributes.Static | System.Reflection.MethodAttributes.Abstract |
                            System.Reflection.MethodAttributes.PinvokeImpl | System.Reflection.MethodAttributes.UnmanagedExport)) != 0 ||
                        (definition.ImplAttributes & System.Reflection.MethodImplAttributes.CodeTypeMask) != System.Reflection.MethodImplAttributes.Runtime ||
                        (definition.ImplAttributes & System.Reflection.MethodImplAttributes.ManagedMask) != System.Reflection.MethodImplAttributes.Managed ||
                        (definition.ImplAttributes & (System.Reflection.MethodImplAttributes.Synchronized | System.Reflection.MethodImplAttributes.InternalCall |
                            System.Reflection.MethodImplAttributes.ForwardRef)) != 0)
                    { return false; }
                    continue;
                }
                if (!reader.StringComparer.Equals(definition.Name, ".ctor"))
                { continue; }
                constructors++;
                var attributes = definition.Attributes;
                const System.Reflection.MethodAttributes required = System.Reflection.MethodAttributes.SpecialName | System.Reflection.MethodAttributes.RTSpecialName;
                if ((attributes & System.Reflection.MethodAttributes.MemberAccessMask) != System.Reflection.MethodAttributes.Public ||
                    (attributes & required) != required ||
                    (attributes & (System.Reflection.MethodAttributes.Static | System.Reflection.MethodAttributes.Virtual |
                        System.Reflection.MethodAttributes.Abstract | System.Reflection.MethodAttributes.PinvokeImpl |
                        System.Reflection.MethodAttributes.UnmanagedExport)) != 0 ||
                    (definition.ImplAttributes & System.Reflection.MethodImplAttributes.CodeTypeMask) != System.Reflection.MethodImplAttributes.Runtime ||
                    (definition.ImplAttributes & System.Reflection.MethodImplAttributes.ManagedMask) != System.Reflection.MethodImplAttributes.Managed ||
                    (definition.ImplAttributes & (System.Reflection.MethodImplAttributes.Synchronized | System.Reflection.MethodImplAttributes.InternalCall |
                        System.Reflection.MethodImplAttributes.ForwardRef)) != 0)
                { return false; }
                // Instance constructor: void .ctor(object, native int).
                var signature = reader.GetBlobReader(definition.Signature);
                if (signature.RemainingBytes != 5 || signature.ReadByte() != 0x20 || signature.ReadByte() != 2 ||
                    signature.ReadByte() != 1 || signature.ReadByte() != 0x1c || signature.ReadByte() != 0x18)
                { return false; }
            }
            return constructors == 1 && invocations == 1 && type.DelegateInvokeMethod != null;
        }
        catch (Exception exception) when (exception is BadImageFormatException or ArgumentException or ObjectDisposedException or InvalidOperationException)
        { return false; }
    }
}
