namespace SharpProof.Frontend;

internal static partial class CSharpOperationSemantics
{
    internal static ImmutableArray<ResourceStorageKind>? CompleteObjectStorage(ITypeSymbol? candidate, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (candidate is not INamedTypeSymbol
            {
                TypeKind: TypeKind.Class, IsAnonymousType: false,
                IsComImport: false, BaseType.SpecialType: SpecialType.System_Object
            } type || type.DeclaringSyntaxReferences.IsEmpty)
        { return null; }
        var fields = ImmutableArray.CreateBuilder<ResourceStorageKind>();
        foreach (var member in type.GetMembers())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (member is IEventSymbol)
            { return null; }
            if (member is not IFieldSymbol { IsStatic: false, IsConst: false } field)
            { continue; }
            if (field.IsFixedSizeBuffer || fields.Count == ResourceAllocationShape.MaximumFields)
            { return null; }
            var storage = field.Type.IsReferenceType ? ResourceStorageKind.Reference
                : ResourceStorageKinds.Primitive(field.Type.SpecialType, includeFloatingPoint: false);
            if (storage == ResourceStorageKind.Unspecified)
            { return null; }
            fields.Add(storage);
        }
        return fields.ToImmutable();
    }
}
