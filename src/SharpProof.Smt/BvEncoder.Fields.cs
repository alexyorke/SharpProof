namespace SharpProof.Smt;

internal sealed partial class BvEncoder
{
    private readonly Dictionary<IrMemberId, FuncDecl> _fields = [];
    private readonly List<KeyValuePair<IrMemberId, FuncDecl>> _fieldOrder = [];
    private readonly ImmutableDictionary<IrMemberId, ImmutableList<(IrOpaqueTerm Read, Expr Owner, Expr? Key)>.Builder>.Builder _fieldReads = ImmutableDictionary.CreateBuilder<IrMemberId, ImmutableList<(IrOpaqueTerm Read, Expr Owner, Expr? Key)>.Builder>();

    private Expr EncodeFieldRead(IrOpaqueTerm read, SmtQueryResourceMeter meter)
    {
        var receiver = Encode(read.Receiver ?? throw new System.IO.InvalidDataException("An instance field read has no receiver."), meter);
        if (!_fields.TryGetValue(read.Member, out var field))
        {
            var type = factory.GetTypeInfo(read.Type);
            using Sort? ownedSort = Classify(type) switch
            {
                ScalarEncodingKind.Reference => null,
                ScalarEncodingKind.Boolean => context.MkBoolSort(),
                ScalarEncodingKind.Integer => context.MkBitVecSort((uint)type.Width),
                _ => throw new UnsupportedIrEncodingException(),
            };
            var result = ownedSort ?? ReferenceSort;
            if (read.Arguments.IsEmpty)
            { field = context.MkFuncDecl("field" + read.Member.Value.ToString(CultureInfo.InvariantCulture), ReferenceSort, result); }
            else
            {
                var key = factory.GetTypeInfo(read.Arguments[0].Type);
                using var keySort = IsInteger(key) ? context.MkBitVecSort((uint)key.Width) : throw new UnsupportedIrEncodingException();
                field = context.MkFuncDecl("field" + read.Member.Value.ToString(CultureInfo.InvariantCulture), [ReferenceSort, keySort], result);
            }
            _fields.Add(read.Member, field);
            _fieldOrder.Add(new(read.Member, field));
        }
        var keyValue = read.Arguments.IsEmpty ? null : Encode(read.Arguments[0], meter);
        if (!_fieldReads.TryGetValue(read.Member, out var observations))
        {
            observations = ImmutableList.CreateBuilder<(IrOpaqueTerm Read, Expr Owner, Expr? Key)>();
            _fieldReads.AddUnique(read.Member, observations);
        }
        var observationIndex = observations.FindIndex(observed => observed.Read.Id == read.Id);
        var observation = (read, receiver, keyValue);
        if (observationIndex < 0)
        { observations.Add(observation); }
        else
        { observations[observationIndex] = observation; }
        return owner.Own(keyValue == null ? context.MkApp(field, receiver) : context.MkApp(field, receiver, keyValue));
    }

    private void FillObjectState(IrObjectState state, Expr reference, Model model, SmtQueryResourceMeter meter,
        Func<IrTypeId, Expr, IrValue?> decode)
    {
        foreach (var field in _fieldOrder)
        {
            meter.Consume();
            var observations = new List<(IrOpaqueTerm Read, Expr Owner, Expr? Key)>();
            foreach (var observed in _fieldReads[field.Key])
            {
                meter.Consume();
                using var observedOwner = model.Evaluate(observed.Owner, true);
                if (observedOwner.Equals(reference))
                { observations.Add(observed); }
            }
            if (observations.Count == 0)
            { continue; }
            var member = factory.GetMemberInfo(field.Key);
            if (member.ParameterTypes.IsEmpty)
            {
                using var application = context.MkApp(field.Value, reference);
                using var value = model.Evaluate(application, true);
                if (decode(member.ReturnType, value) is { } decoded)
                {
                    if (observations.Count != 0 && decoded.Kind == IrValueKind.Integer && factory.GetString(member.Name) is IrFieldSites.Prefix + "list:count" or IrFieldSites.Prefix + "queue:count" or IrFieldSites.Prefix + "stack:count" or IrFieldSites.Prefix + "hash-set:count" or IrFieldSites.Prefix + "dictionary:count")
                    {
                        var size = factory.GetString(member.Name) is IrFieldSites.Prefix + "hash-set:count" or IrFieldSites.Prefix + "dictionary:count"
                            ? System.Numerics.BigInteger.Abs(decoded.IntegerNumericValue) : decoded.IntegerBits & int.MaxValue;
                        meter.Consume((long)size + 1L);
                    }
                    state.Fields[field.Key] = decoded;
                }
                continue;
            }
            foreach (var observed in observations)
            {
                meter.Consume();
                using var key = model.Evaluate(observed.Key!, true);
                using var application = context.MkApp(field.Value, reference, key);
                using var value = model.Evaluate(application, true);
                if (decode(observed.Read.Arguments[0].Type, key) is { } decodedKey &&
                    decode(member.ReturnType, value) is { } decodedValue)
                { state.WithKeyedField(field.Key, decodedKey, decodedValue); }
            }
        }
    }

    private void DisposeFields()
    {
        foreach (var field in _fieldOrder)
        { field.Value.Dispose(); }
    }
}
