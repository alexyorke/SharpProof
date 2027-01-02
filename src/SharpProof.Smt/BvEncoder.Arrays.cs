namespace SharpProof.Smt;

internal sealed partial class BvEncoder
{
    private readonly Dictionary<IrTypeId, FuncDecl> _elements = [];
    private readonly List<FuncDecl> _elementOrder = [];
    private readonly HashSet<IrSequenceAccessTerm> _arrayAccesses = [];
    private readonly List<IrSequenceAccessTerm> _arrayAccessOrder = [];

    private Expr EncodeArrayAccess(IrSequenceAccessTerm access, SmtQueryResourceMeter meter)
    {
        var info = factory.GetTypeInfo(access.Type);
        var classification = Classify(info);
        if (classification == ScalarEncodingKind.Unsupported)
        { throw new UnsupportedIrEncodingException(); }
        var array = Encode(access.Sequence, meter);
        var index = (BitVecExpr)Encode(access.Index, meter);
        var storageType = ArrayStorageType(access.Type);
        if (!_elements.TryGetValue(storageType, out var element))
        {
            using var indexSort = context.MkBitVecSort(32);
            using Sort? ownedSort = classification switch
            {
                ScalarEncodingKind.Boolean => context.MkBoolSort(),
                ScalarEncodingKind.Integer => context.MkBitVecSort((uint)info.Width),
                _ => null
            };
            element = context.MkFuncDecl("element" + _elements.Count.ToString(CultureInfo.InvariantCulture), [ReferenceSort, indexSort],
                ownedSort ?? ReferenceSort);
            _elements.Add(storageType, element);
            _elementOrder.Add(element);
        }
        var length = (BitVecExpr)EncodeLength(array, meter);
        var valid = owner.Own(context.MkAnd(owner.Own(context.MkNot(owner.Own(context.MkEq(array, NullReference)))),
            owner.Own(context.MkBVSGE(index, owner.Own(context.MkBV(0, 32)))), owner.Own(context.MkBVSLT(index, length))));
        Expr empty = classification switch
        {
            ScalarEncodingKind.Boolean => owner.Own(context.MkFalse()),
            ScalarEncodingKind.Integer => owner.Own(context.MkBV(0, (uint)info.Width)),
            _ => NullReference
        };
        if (_arrayAccesses.Add(access))
        {
            _arrayAccessOrder.Add(access);
        }
        return owner.Own(context.MkITE(valid, owner.Own(context.MkApp(element, array, index)), empty));
    }

    private void DecodeArrayObservations(Model model, SmtQueryResourceMeter meter,
        Dictionary<(IrTypeId Type, string Token), ImmutableDictionary<int, IrValue>> result, Func<IrTypeId, Expr, IrValue> decode)
    {
        var observations = new Dictionary<(IrTypeId Type, string Token), ImmutableDictionary<int, IrValue>.Builder>();
        foreach (var access in _arrayAccessOrder)
        {
            meter.Consume();
            using var array = model.Evaluate(Encode(access.Sequence, meter), true);
            using var index = model.Evaluate(Encode(access.Index, meter), true);
            using var length = model.Evaluate(EncodeLength(array, meter), true);
            if (index is not BitVecNum number || number.UInt64 > int.MaxValue ||
                length is not BitVecNum size || number.UInt64 >= size.UInt64)
            { continue; }
            using var value = model.Evaluate(Encode(access, meter), true);
            var decoded = decode(access.Type, value) ?? throw new UnsupportedIrEncodingException();
            var key = (factory.GetTypeInfo(access.Type).Kind == IrTypeKind.Integer ? ArrayStorageType(access.Type) : access.Type, array.ToString());
            if (!observations.TryGetValue(key, out var elements))
            {
                elements = ImmutableDictionary.CreateBuilder<int, IrValue>();
                observations[key] = elements;
            }
            elements[(int)number.UInt64] = decoded;
        }
        foreach (var entry in observations)
        { result.Add(entry.Key, entry.Value.ToImmutable()); }
    }

    private IrTypeId ArrayStorageType(IrTypeId type)
    {
        RepositoryParameterGuard.ThrowIfInvalid(type.IsDefault, nameof(type));
        var info = factory.GetTypeInfo(type);
        return info.Kind == IrTypeKind.Integer ? factory.GetOrCreateIntegerType(info.Width, false)
            : IsReference(info) ? factory.ObjectType
            : type;
    }

    private IrValue DecodeArrayWitness(IrTypeId type, int count, string token,
        Dictionary<(IrTypeId Type, string Token), ImmutableDictionary<int, IrValue>> observations)
    {
        var elementType = factory.GetTypeInfo(type).ElementType
            ?? throw new UnsupportedIrEncodingException();
        var elements = Enumerable.Repeat(DefaultValue(elementType), count).ToImmutableArray();
        var observationType = factory.GetTypeInfo(elementType).Kind == IrTypeKind.Integer ? ArrayStorageType(elementType) : elementType;
        if (observations.TryGetValue((observationType, token), out var observed))
        {
            elements = SmtNativeUtilities.WithArrayObservations(factory, elementType, elements, observed);
        }
        return factory.CreateSequenceValue(type, elements);
    }
}
