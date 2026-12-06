using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;

namespace SharpProof.Frontend;

/// <summary>
/// Reads the <c>[Conditional]</c> symbol of a contract method from the attributes
/// assembly's own metadata. A .NET Framework compilation cannot bind the forwarded
/// <c>System.Diagnostics.ConditionalAttribute</c>, so Roslyn exposes the attribute with
/// no constructor arguments. The authenticated attributes assembly still carries the
/// argument, and this reader is the only other source of it.
/// </summary>
/// <remarks>
/// The reader accepts exactly one attribute on the method whose constructor is
/// <c>System.Diagnostics.ConditionalAttribute(string)</c>, referenced from a core
/// library that the caller's compilation also references. Any other ConditionalAttribute,
/// an overload of the method, or an unexpected blob shape is rejected. Callers must pass a
/// reader for an assembly whose payload has already been authenticated.
/// </remarks>
internal static class ContractApiConditionalMetadata
{
    // Core library assemblies a compilation can reference ConditionalAttribute from:
    // .NET Framework (mscorlib), .NET Standard (netstandard), reference assemblies
    // (System.Runtime), and implementation assemblies on .NET Core (System.Private.CoreLib).
    private static readonly ImmutableHashSet<string> CoreAssemblyNames =
        ImmutableHashSet.Create(
            StringComparer.Ordinal,
            "mscorlib",
            "netstandard",
            "System.Runtime",
            "System.Private.CoreLib",
            "System.Diagnostics.Debug");

    /// <summary>
    /// Identities of the assemblies a compilation references. The metadata fallback accepts a
    /// ConditionalAttribute only from one of these, so an attribute that the compilation cannot
    /// reach through any reference is never supplied from metadata.
    /// </summary>
    internal static ImmutableHashSet<string> ReferencedAssemblyNames(Compilation compilation)
    {
        compilation = RepositoryParameterGuard.NotNull(compilation, nameof(compilation));
        var names = ImmutableHashSet.CreateBuilder<string>(StringComparer.Ordinal);
        foreach (var reference in compilation.References)
        {
            if (compilation.GetAssemblyOrModuleSymbol(reference) is IAssemblySymbol assembly)
            {
                names.Add(assembly.Identity.Name);
            }
        }

        return names.ToImmutable();
    }

    internal static bool TryReadSingleConditionalSymbol(
        MetadataReader reader,
        string containingTypeMetadataName,
        string methodName,
        ImmutableHashSet<string> referencedAssemblyNames,
        out string? symbol)
    {
        symbol = null;
        referencedAssemblyNames = RepositoryParameterGuard.NotNull(referencedAssemblyNames, nameof(referencedAssemblyNames));
        if (!TryFindSingleMethod(reader, containingTypeMetadataName, methodName, out var method))
        {
            return false;
        }

        try
        {
            return TryReadSingleStringConditional(reader, method, referencedAssemblyNames, out symbol);
        }
        catch (BadImageFormatException)
        {
            symbol = null;
            return false;
        }
    }

    private static bool TryReadSingleStringConditional(
        MetadataReader reader,
        MethodDefinition method,
        ImmutableHashSet<string> referencedAssemblyNames,
        out string? symbol)
    {
        symbol = null;
        CustomAttribute? conditional = null;
        string? conditionalAssembly = null;
        var conditionalCount = 0;
        foreach (var handle in method.GetCustomAttributes())
        {
            var attribute = reader.GetCustomAttribute(handle);
            if (!TryGetConstructorType(reader, attribute.Constructor, out var typeNamespace, out var typeName, out var assemblyName) ||
                typeNamespace != ConditionalTypeNamespace ||
                typeName != ConditionalTypeName)
            {
                continue;
            }

            conditionalCount++;
            conditional = attribute;
            conditionalAssembly = assemblyName;
        }

        if (conditionalCount != 1 ||
            conditional is not { } attributeValue ||
            conditionalAssembly is null ||
            !CoreAssemblyNames.Contains(conditionalAssembly) ||
            !referencedAssemblyNames.Contains(conditionalAssembly) ||
            !IsSingleStringConstructor(reader, attributeValue.Constructor))
        {
            return false;
        }

        return TryDecodeSingleString(reader, attributeValue.Value, out symbol);
    }

    private const string ConditionalTypeNamespace = "System.Diagnostics";
    private const string ConditionalTypeName = "ConditionalAttribute";

    private static bool TryFindSingleMethod(
        MetadataReader reader,
        string containingTypeMetadataName,
        string methodName,
        out MethodDefinition method)
    {
        method = default;
        var (typeNamespace, typeName) = SplitMetadataName(containingTypeMetadataName);
        TypeDefinition? type = null;
        var typeCount = 0;
        foreach (var handle in reader.TypeDefinitions)
        {
            var candidate = reader.GetTypeDefinition(handle);
            if (!candidate.GetDeclaringType().IsNil ||
                reader.GetString(candidate.Namespace) != typeNamespace ||
                reader.GetString(candidate.Name) != typeName)
            {
                continue;
            }

            typeCount++;
            type = candidate;
        }

        if (typeCount != 1 || type is not { } containing)
        {
            return false;
        }

        MethodDefinition? found = null;
        var methodCount = 0;
        foreach (var handle in containing.GetMethods())
        {
            var candidate = reader.GetMethodDefinition(handle);
            if (reader.GetString(candidate.Name) != methodName)
            {
                continue;
            }

            methodCount++;
            found = candidate;
        }

        if (methodCount != 1 || found is not { } single)
        {
            return false;
        }

        method = single;
        return true;
    }

    private static (string Namespace, string Name) SplitMetadataName(string metadataName)
    {
        var separator = metadataName.LastIndexOf('.');
        return separator < 0
            ? (string.Empty, metadataName)
            : (metadataName.Substring(0, separator), metadataName.Substring(separator + 1));
    }

    private static bool TryGetConstructorType(
        MetadataReader reader,
        EntityHandle constructor,
        out string typeNamespace,
        out string typeName,
        out string? assemblyName)
    {
        typeNamespace = string.Empty;
        typeName = string.Empty;
        assemblyName = null;
        switch (constructor.Kind)
        {
            case HandleKind.MemberReference:
                var member = reader.GetMemberReference((MemberReferenceHandle)constructor);
                return TryGetTypeIdentity(reader, member.Parent, out typeNamespace, out typeName, out assemblyName);
            case HandleKind.MethodDefinition:
                var owner = reader.GetMethodDefinition((MethodDefinitionHandle)constructor).GetDeclaringType();
                return !owner.IsNil &&
                    TryGetTypeIdentity(reader, owner, out typeNamespace, out typeName, out assemblyName);
            default:
                return false;
        }
    }

    private static bool TryGetTypeIdentity(
        MetadataReader reader,
        EntityHandle type,
        out string typeNamespace,
        out string typeName,
        out string? assemblyName)
    {
        typeNamespace = string.Empty;
        typeName = string.Empty;
        assemblyName = null;
        switch (type.Kind)
        {
            case HandleKind.TypeReference:
                var reference = reader.GetTypeReference((TypeReferenceHandle)type);
                typeNamespace = reader.GetString(reference.Namespace);
                typeName = reader.GetString(reference.Name);
                if (reference.ResolutionScope.Kind == HandleKind.AssemblyReference)
                {
                    var scope = reader.GetAssemblyReference((AssemblyReferenceHandle)reference.ResolutionScope);
                    assemblyName = reader.GetString(scope.Name);
                }
                return true;
            case HandleKind.TypeDefinition:
                var definition = reader.GetTypeDefinition((TypeDefinitionHandle)type);
                typeNamespace = reader.GetString(definition.Namespace);
                typeName = reader.GetString(definition.Name);
                return true;
            default:
                return false;
        }
    }

    private static bool IsSingleStringConstructor(MetadataReader reader, EntityHandle constructor)
    {
        if (constructor.Kind != HandleKind.MemberReference)
        {
            return false;
        }

        var member = reader.GetMemberReference((MemberReferenceHandle)constructor);
        if (reader.GetString(member.Name) != ".ctor")
        {
            return false;
        }

        var signature = reader.GetBlobReader(member.Signature);
        var header = signature.ReadSignatureHeader();
        if (header.Kind != SignatureKind.Method || !header.IsInstance)
        {
            return false;
        }

        return signature.ReadCompressedInteger() == 1 &&
            signature.ReadSignatureTypeCode() == SignatureTypeCode.Void &&
            signature.ReadSignatureTypeCode() == SignatureTypeCode.String &&
            signature.RemainingBytes == 0;
    }

    private static bool TryDecodeSingleString(
        MetadataReader reader,
        BlobHandle value,
        out string? symbol)
    {
        symbol = null;
        var blob = reader.GetBlobReader(value);
        if (blob.RemainingBytes < 4 || blob.ReadUInt16() != 1)
        {
            return false;
        }

        var decoded = blob.ReadSerializedString();
        if (decoded is null || blob.ReadUInt16() != 0 || blob.RemainingBytes != 0)
        {
            return false;
        }

        symbol = decoded;
        return true;
    }
}
