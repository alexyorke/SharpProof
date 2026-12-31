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
        if (classification is not (ScalarEncodingKind.Boolean or ScalarEncodingKind.Integer))
        { throw new UnsupportedIrEncodingException(); }
        var array = Encode(access.Sequence, meter);
        var index = (BitVecExpr)Encode(access.Index, meter);
        var storageType = ArrayStorageType(access.Type);
        if (!_elements.TryGetValue(storageType, out var element))
        {
            using var indexSort = context.MkBitVecSort(32);
            using Sort valueSort = classification == ScalarEncodingKind.Boolean ? context.MkBoolSort() : context.MkBitVecSort((uint)info.Width);
            element = context.MkFuncDecl("element" + _elements.Count.ToString(CultureInfo.InvariantCulture), [ReferenceSort, indexSort], valueSort);
            _elements.Add(storageType, element);
            _elementOrder.Add(element);
        }
        var length = (BitVecExpr)EncodeLength(array, meter);
        var valid = owner.Own(context.MkAnd(owner.Own(context.MkNot(owner.Own(context.MkEq(array, NullReference)))),
            owner.Own(context.MkBVSGE(index, owner.Own(context.MkBV(0, 32)))), owner.Own(context.MkBVSLT(index, length))));
        Expr empty = classification == ScalarEncodingKind.Boolean ? owner.Own(context.MkFalse()) : owner.Own(context.MkBV(0, (uint)info.Width));
        if (_arrayAccesses.Add(access))
        {
            _arrayAccessOrder.Add(access);
        }
        return owner.Own(context.MkITE(valid, owner.Own(context.MkApp(element, array, index)), empty));
    }

    private Dictionary<(IrTypeId Type, string Token), ImmutableDictionary<int, IrValue>> DecodeArrayObservations(Model model, SmtQueryResourceMeter meter)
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
            var decoded = CreateValue(factory, access.Type, value) ?? throw new UnsupportedIrEncodingException();
            var key = (ArrayStorageType(access.Type), array.ToString());
            if (!observations.TryGetValue(key, out var elements))
            {
                elements = ImmutableDictionary.CreateBuilder<int, IrValue>();
                observations[key] = elements;
            }
            elements[(int)number.UInt64] = decoded;
        }
        var result = new Dictionary<(IrTypeId Type, string Token), ImmutableDictionary<int, IrValue>>(observations.Count);
        foreach (var entry in observations)
        { result.Add(entry.Key, entry.Value.ToImmutable()); }
        return result;
    }

    private IrTypeId ArrayStorageType(IrTypeId type)
    {
        RepositoryParameterGuard.ThrowIfInvalid(type.IsDefault, nameof(type));
        var info = factory.GetTypeInfo(type);
        return info.Kind == IrTypeKind.Integer ? factory.GetOrCreateIntegerType(info.Width, false) : type;
    }

    private IrValue DecodeArrayWitness(IrTypeId type, int count, string token,
        Dictionary<(IrTypeId Type, string Token), ImmutableDictionary<int, IrValue>> observations)
    {
        var elementType = factory.GetTypeInfo(type).ElementType
            ?? throw new UnsupportedIrEncodingException();
        var elements = Enumerable.Repeat(DefaultValue(elementType), count).ToImmutableArray();
        if (observations.TryGetValue((ArrayStorageType(elementType), token), out var observed))
        {
            elements = SmtNativeUtilities.WithArrayObservations(factory, elementType, elements, observed);
        }
        return factory.CreateSequenceValue(type, elements);
    }
}
