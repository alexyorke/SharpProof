namespace SharpProof.Frontend;

// Type mapping has no dependency on operation visitors or variable bindings.
internal sealed class RoslynTypeMapper(IrFactory factory, RoslynTypeMapper? caller = null)
{
    private readonly IrFactory _factory =
        ArgumentNullGuard.NotNull(factory, nameof(factory));
    private Func<ITypeSymbol?, ITypeSymbol?> _typeSpecializer = static type => type;
    // The mappings every frame of one lowering shares, until a frame gives its
    // type parameters their own meaning. Frames share their caller's factory,
    // so mapping a type again would register the same facts again.
    private Dictionary<ITypeSymbol, IrTypeId>? _shared = caller?._shared ?? new(16, SymbolEqualityComparer.Default);
    private readonly HashSet<ITypeSymbol> _classTypesChecked = caller?._classTypesChecked ?? new(SymbolEqualityComparer.Default);
    // A type maps to the same IR type every time, and the factory keeps what
    // the first mapping registered. Equal symbols intern to one identity.
    private readonly Dictionary<ITypeSymbol, IrTypeId> _mapped = new(8, SymbolEqualityComparer.Default);

    internal Func<ITypeSymbol?, ITypeSymbol?> TypeSpecializer
    {
        get => _typeSpecializer;
        set
        {
            if (_shared != null)
            {
                // An array keeps the element it was mapped with, so this frame
                // first maps for itself what it has used.
                _shared = null;
                foreach (var type in _mapped.Keys.ToImmutableArray())
                { Map(type); }
            }
            _typeSpecializer = value;
        }
    }

    internal IrTypeId GetTypeId(ITypeSymbol? type)
    {
        type = TypeSpecializer(type);
        // A tuple type is its underlying ValueTuple. Interning the tuple
        // symbol itself gives the same CLR type several identities, which
        // then fail exact type equality between a variable and its value.
        if (type is INamedTypeSymbol { IsTupleType: true, TupleUnderlyingType: { } tupleUnderlying })
        {
            type = tupleUnderlying;
        }
        if (type == null)
        {
            return _factory.ObjectType;
        }
        if (!_mapped.TryGetValue(type, out var mapped))
        {
            if (_shared == null || !_shared.TryGetValue(type, out mapped))
            {
                mapped = Map(type);
                if (_shared != null)
                { _shared[type] = mapped; }
            }
            _mapped[type] = mapped;
        }
        return mapped;
    }

    private IrTypeId Map(ITypeSymbol type)
    {
        if (type.TypeKind == TypeKind.Error)
        {
            return _factory.GetOrCreateReferenceType(
                CompilerIdentityBridge.InternType(_factory, type),
                "error:" + CompilerIdentityBridge.CreateTypeDisplay(type));
        }

        if (CSharpOperationSemantics.MapType(_factory, CSharpOperationSemantics.ScalarSpecialType(type)) is { } scalar)
        {
            return scalar;
        }

        // Total IR keeps multidimensional arrays as opaque references.
        if (type is IArrayTypeSymbol array && (array.IsSZArray))
        {
            var element = GetTypeId(array.ElementType);
            return _factory.GetOrCreateSequenceType(
                CompilerIdentityBridge.InternType(_factory, array), element,
                CompilerIdentityBridge.CreateTypeDisplay(array));
        }
        var mapped = CSharpOperationSemantics.TryGetBuiltInType(
                _factory, type.SpecialType) ??
            _factory.GetOrCreateReferenceType(
                CompilerIdentityBridge.InternType(_factory, type),
                CompilerIdentityBridge.CreateTypeDisplay(type));
        if (_factory.GetTypeInfo(mapped).Kind == IrTypeKind.Reference)
        {
            var shape = RoslynTypeShape.Of(type);
            if (shape.ClosedSealed)
            { _factory.RegisterClosedSealedReferenceType(mapped); }
            if (type.TypeKind == TypeKind.Delegate)
            { _factory.RegisterDelegateReferenceType(mapped); }
            if (_classTypesChecked.Add(type))
            {
                RegisterClassChain(shape.Chain);
                if (type is INamedTypeSymbol { IsReferenceType: true } named)
                {
                    if (named.TypeKind == TypeKind.Interface)
                    { _factory.RegisterInterfaceReferenceType(mapped); }
                    if (named.AllInterfaces.Length <= 128)
                    {
                        foreach (var implemented in named.AllInterfaces)
                        {
                            var view = GetTypeId(implemented);
                            // Missing metadata can leave an error symbol in AllInterfaces.
                            // Only a mapped interface certificate establishes compatibility.
                            if (_factory.IsInterfaceReferenceType(view))
                            { _factory.RegisterImplementedReferenceInterface(mapped, view); }
                        }
                    }
                }
            }
        }
        return mapped;
    }

    private void RegisterClassChain(ImmutableArray<INamedTypeSymbol> chain)
    {
        IrTypeId? parent = null;
        for (var index = chain.Length - 1; index >= 0; index--)
        {
            var symbol = chain[index];
            var id = _factory.GetOrCreateReferenceType(CompilerIdentityBridge.InternType(_factory, symbol), CompilerIdentityBridge.CreateTypeDisplay(symbol));
            _factory.RegisterClosedClassReferenceType(id, parent);
            parent = id;
        }
    }

    internal bool IsSupportedValueDomain(ITypeSymbol? type)
    {
        return CompilerIdentityBridge.IsSupportedValueDomain(
            TypeSpecializer(type));
    }
}
