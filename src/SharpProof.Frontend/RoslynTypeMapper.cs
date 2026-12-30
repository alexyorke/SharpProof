namespace SharpProof.Frontend;

internal sealed class RoslynTypeMapper(IrFactory factory, RoslynTypeMapper? caller = null)
{
    private readonly IrFactory _factory =
        ArgumentNullGuard.NotNull(factory, nameof(factory));
    private Func<ITypeSymbol?, ITypeSymbol?> _typeSpecializer = static type => type;
    private Dictionary<ITypeSymbol, IrTypeId>? _shared = caller?._shared ?? new(16, SymbolEqualityComparer.Default);
    private readonly HashSet<ITypeSymbol> _classTypesChecked = caller?._classTypesChecked ?? new(SymbolEqualityComparer.Default);
    private readonly Dictionary<ITypeSymbol, IrTypeId> _mapped = new(8, SymbolEqualityComparer.Default);

    internal Func<ITypeSymbol?, ITypeSymbol?> TypeSpecializer
    {
        get => _typeSpecializer;
        set
        {
            if (_shared != null)
            {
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
        if (type.TypeKind == TypeKind.Dynamic)
        {
            return _factory.ObjectType;
        }
        if (type.TypeKind == TypeKind.Error)
        {
            return _factory.GetOrCreateReferenceType(
                CompilerIdentityBridge.InternType(_factory, type),
                "error:" + CompilerIdentityBridge.CreateTypeDisplay(type));
        }

        if (type.TypeKind == TypeKind.Dynamic)
        {
            return _factory.ObjectType;
        }

        if (CSharpOperationSemantics.MapType(_factory, CSharpOperationSemantics.ScalarSpecialType(type)) is { } scalar)
        {
            return scalar;
        }

        if (type is IArrayTypeSymbol array && (array.IsSZArray))
        {
            // dynamic[] and object[] have the same CLR identity, including their storage element.
            var element = array.ElementType.TypeKind == TypeKind.Dynamic ? _factory.ObjectType : GetTypeId(array.ElementType);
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
