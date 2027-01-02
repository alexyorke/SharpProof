namespace SharpProof.Smt;

internal sealed partial class BvEncoder
{
    private Sort? _referenceSort;
    private FuncDecl? _length;
    private FuncDecl? _runtimeType;
    private readonly Dictionary<(IrTypeId Tested, bool Exact), FuncDecl> _unknownInstances = [];
    private FuncDecl? _nominalWitnessTags;
    private Expr? _nullReference;
    private readonly Dictionary<IrTypeId, Expr> _emptyArrays = [];
    private readonly List<KeyValuePair<IrTypeId, Expr>> _emptyArrayOrder = [];
    private readonly Dictionary<IrStringId, Expr> _stringLiterals = [];
    private readonly List<KeyValuePair<IrStringId, Expr>> _stringLiteralOrder = [];
    private readonly List<BoolExpr> _referenceFacts = [];
    internal List<BoolExpr> ReferenceFacts => _referenceFacts;

    private void AddReferenceFact(BoolExpr fact)
    {
        _referenceFacts.Add(fact);
    }

    internal BoolExpr? SmallReferenceBound(VerificationQuery query, SmtQueryResourceMeter meter)
    {
        meter = RepositoryParameterGuard.NotNull(meter, nameof(meter));
        query = RepositoryParameterGuard.NotNull(query, nameof(query));
        var bounds = ImmutableArray.CreateBuilder<BoolExpr>();
        foreach (var variable in query.ModelVariables)
        {
            meter.Consume();
            if (IsStringOrSequence(factory.GetTypeInfo(factory.GetVariableInfo(variable).Type)))
            {
                bounds.Add(owner.Own(context.MkBVULE((BitVecExpr)EncodeLength(GetVariable(variable, meter), meter),
                    owner.Own(context.MkBV(MaximumSmallReference, 32)))));
            }
        }
        foreach (var field in _fieldOrder)
        {
            meter.Consume();
            var member = factory.GetMemberInfo(field.Key);
            if (member.ParameterTypes.IsEmpty && member.ReturnType == factory.IntegerType && factory.GetString(member.Name) is IrFieldSites.Prefix + "list:count" or IrFieldSites.Prefix + "queue:count" or IrFieldSites.Prefix + "stack:count" or IrFieldSites.Prefix + "hash-set:count" or IrFieldSites.Prefix + "dictionary:count")
            {
                foreach (var observed in _fieldReads[field.Key])
                {
                    meter.Consume();
                    var count = owner.Own(context.MkApp(field.Value, observed.Owner));
                    var size = factory.GetString(member.Name) is IrFieldSites.Prefix + "hash-set:count" or IrFieldSites.Prefix + "dictionary:count"
                        ? (BitVecExpr)owner.Own(context.MkITE(owner.Own(context.MkBVSLT((BitVecExpr)count, owner.Own(context.MkBV(0, 32)))),
                            owner.Own(context.MkBVNeg((BitVecExpr)count)), count))
                        : owner.Own(context.MkBVAND((BitVecExpr)count, owner.Own(context.MkBV(int.MaxValue, 32))));
                    bounds.Add(owner.Own(context.MkBVULE(size, owner.Own(context.MkBV(MaximumSmallReference, 32)))));
                }
            }
        }
        return bounds.Count == 0 ? null : owner.Own(context.MkAnd(bounds.ToImmutable()));
    }

    internal BoolExpr? NominalReferenceBound(VerificationQuery query, SmtQueryResourceMeter meter)
    {
        query = RepositoryParameterGuard.NotNull(query, nameof(query));
        meter = RepositoryParameterGuard.NotNull(meter, nameof(meter));
        var bounds = ImmutableArray.CreateBuilder<BoolExpr>();
        var groups = new Dictionary<IrTypeId, int>();
        var groupOrder = new List<KeyValuePair<IrTypeId, int>>();
        foreach (var field in _fieldOrder)
        {
            meter.Consume();
            AddType(factory.GetMemberInfo(field.Key).ReturnType);
        }
        foreach (var access in _arrayAccessOrder)
        { AddType(access.Type); }
        foreach (var variable in query.ModelVariables)
        {
            meter.Consume();
            AddType(factory.GetVariableInfo(variable).Type);
        }
        if (groups.Count != 0)
        {
            if (_nominalWitnessTags == null)
            {
                using var result = context.MkBitVecSort(MaximumNominalWitnessTypes);
                _nominalWitnessTags = context.MkFreshFuncDecl("nominal_witness_tags", [ReferenceSort], result);
            }
            var masks = new ulong[groups.Count];
            foreach (var first in groupOrder)
            {
                var mask = 1UL << first.Value;
                foreach (var second in groupOrder)
                {
                    meter.Consume();
                    if (!KnownNominalCompatibility(first.Key, second.Key, meter))
                    { mask |= 1UL << second.Value; }
                }
                masks[first.Value] = mask;
            }
            foreach (var field in _fieldOrder)
            {
                meter.Consume();
                if (!groups.TryGetValue(factory.GetMemberInfo(field.Key).ReturnType, out var group))
                { continue; }
                foreach (var observed in _fieldReads[field.Key])
                {
                    meter.Consume();
                    var application = observed.Key == null ? context.MkApp(field.Value, observed.Owner)
                        : context.MkApp(field.Value, observed.Owner, observed.Key);
                    AddMembership(group, owner.Own(application));
                }
            }
            foreach (var access in _arrayAccessOrder)
            {
                meter.Consume();
                if (groups.TryGetValue(access.Type, out var group))
                { AddMembership(group, Encode(access, meter)); }
            }
            foreach (var variable in query.ModelVariables)
            {
                meter.Consume();
                if (groups.TryGetValue(factory.GetVariableInfo(variable).Type, out var group))
                { AddMembership(group, GetVariable(variable, meter)); }
            }

            void AddMembership(int group, Expr value)
            {
                RepositoryParameterGuard.ThrowIfInvalid(group < 0 || group >= masks.Length, nameof(group));
                meter.Consume();
                var tags = (BitVecExpr)owner.Own(context.MkApp(_nominalWitnessTags, value));
                var masked = owner.Own(context.MkBVAND(tags, owner.Own(context.MkBV(masks[group], MaximumNominalWitnessTypes))));
                bounds.Add(owner.Own(context.MkOr(owner.Own(context.MkEq(value, NullReference)),
                    owner.Own(context.MkEq(masked, owner.Own(context.MkBV(1UL << group, MaximumNominalWitnessTypes)))))));
            }
        }
        return bounds.Count == 0 ? null : owner.Own(context.MkAnd(bounds.ToImmutable()));

        void AddType(IrTypeId type)
        {
            RepositoryParameterGuard.ThrowIfInvalid(type.IsDefault, nameof(type));
            meter.Consume();
            if (groups.Count < MaximumNominalWitnessTypes && type != factory.ObjectType &&
                factory.GetTypeInfo(type).Kind == IrTypeKind.Reference && !groups.ContainsKey(type))
            {
                var group = groups.Count;
                groups.Add(type, group);
                groupOrder.Add(new(type, group));
            }
        }
    }
    private bool KnownNominalCompatibility(IrTypeId first, IrTypeId second, SmtQueryResourceMeter meter)
    {
        RepositoryParameterGuard.ThrowIfInvalid(first.IsDefault, nameof(first));
        RepositoryParameterGuard.ThrowIfInvalid(second.IsDefault, nameof(second));
        return first == second || IsBase(first, second) || IsBase(second, first) ||
            IsPointerReference(first) && IsPointerReference(second) ||
            factory.IsInterfaceReferenceType(first) && factory.IsInterfaceReferenceType(second) ||
            factory.GetImplementedReferenceInterfaces(first).Contains(second) || factory.GetImplementedReferenceInterfaces(second).Contains(first);

        bool IsBase(IrTypeId ancestor, IrTypeId descendant)
        {
            RepositoryParameterGuard.ThrowIfInvalid(ancestor.IsDefault, nameof(ancestor));
            RepositoryParameterGuard.ThrowIfInvalid(descendant.IsDefault, nameof(descendant));
            for (IrTypeId? current = descendant; current.HasValue && factory.TryGetClosedClassReferenceBase(current.Value, out var parent); current = parent)
            {
                meter.Consume();
                if (current == ancestor)
                { return true; }
            }
            return false;
        }
    }

    private const int MaximumNominalWitnessTypes = 64;
    private const int MaximumSmallReference = 64;

    private Expr EncodeStringLiteral(IrStringTerm term, SmtQueryResourceMeter meter)
    {
        if (_stringLiterals.TryGetValue(term.Value, out var existing))
        { return existing; }
        var value = owner.Own(context.MkConst("text" + term.Value.Value.ToString(CultureInfo.InvariantCulture), ReferenceSort));
        AddReferenceFact(owner.Own(context.MkNot(owner.Own(context.MkEq(value, NullReference)))));
        AddReferenceFact(owner.Own(context.MkEq(EncodeLength(value, meter),
            owner.Own(context.MkBV(factory.GetString(term.Value).Length, 32)))));
        foreach (var literal in _stringLiteralOrder)
        {
            meter.Consume();
            AddDistinctReferenceFact(value, literal.Value);
        }
        foreach (var empty in _emptyArrayOrder)
        {
            meter.Consume();
            AddDistinctReferenceFact(value, empty.Value);
        }
        _stringLiterals.Add(term.Value, value);
        _stringLiteralOrder.Add(new(term.Value, value));
        if (_text != null)
        { EnsureText(meter); }
        return value;
    }

    private Expr EncodeStringConcat(IrBinaryTerm term, Expr left, Expr right, SmtQueryResourceMeter meter)
    {
        left = RepositoryParameterGuard.NotNull(left, nameof(left));
        var value = owner.Own(context.MkConst("concat" + term.Id.Value.ToString(CultureInfo.InvariantCulture), ReferenceSort));
        AddReferenceFact(owner.Own(context.MkNot(owner.Own(context.MkEq(value, NullReference)))));
        var empty = EncodeStringLiteral(factory.String(""), meter);
        RegisterConcatenation(value, left, right, meter);
        var leftEmpty = owner.Own(context.MkEq(EncodeLength(left, meter), owner.Own(context.MkBV(0, 32))));
        var rightEmpty = owner.Own(context.MkEq(EncodeLength(right, meter), owner.Own(context.MkBV(0, 32))));
        return owner.Own(context.MkITE(leftEmpty, owner.Own(context.MkITE(rightEmpty, empty, right)),
            owner.Own(context.MkITE(rightEmpty, left, value))));
    }

    private Expr EncodeStringObject(IrTerm text, SmtQueryResourceMeter meter)
    {
        meter.Consume();
        if (text is IrConditionalTerm choice)
        {
            return owner.Own(context.MkITE((BoolExpr)Encode(choice.Condition, meter),
                EncodeStringObject(choice.WhenTrue, meter), EncodeStringObject(choice.WhenFalse, meter)));
        }
        if (text is not IrBinaryTerm { Allocation: not 0 } concat)
        { return Encode(text, meter); }
        var value = owner.Own(context.MkConst("concatObject" + concat.Id.Value.ToString(CultureInfo.InvariantCulture), ReferenceSort));
        AddReferenceFact(owner.Own(context.MkNot(owner.Own(context.MkEq(value, NullReference)))));
        var content = Encode(concat, meter);
        AddReferenceFact(owner.Own(context.MkEq(EncodeLength(value, meter), EncodeLength(content, meter))));
        RegisterTextAlias(value, content, meter);
        var leftEmpty = owner.Own(context.MkEq(EncodeLength(Encode(concat.Left, meter), meter), owner.Own(context.MkBV(0, 32))));
        var rightEmpty = owner.Own(context.MkEq(EncodeLength(Encode(concat.Right, meter), meter), owner.Own(context.MkBV(0, 32))));
        var empty = EncodeStringLiteral((IrStringTerm)factory.String(""), meter);
        var left = EncodeStringObject(concat.Left, meter);
        var right = EncodeStringObject(concat.Right, meter);
        return owner.Own(context.MkITE(leftEmpty, owner.Own(context.MkITE(rightEmpty, empty, right)),
            owner.Own(context.MkITE(rightEmpty, left, value))));
    }

    private Expr EncodeEmptyArray(IrEmptyArrayTerm term, SmtQueryResourceMeter meter)
    {
        meter = RepositoryParameterGuard.NotNull(meter, nameof(meter));
        var value = owner.Own(context.MkConst("empty" + term.Type.Value.ToString(CultureInfo.InvariantCulture), ReferenceSort));
        AddReferenceFact(owner.Own(context.MkNot(owner.Own(context.MkEq(value, NullReference)))));
        AddReferenceFact(owner.Own(context.MkEq(EncodeLength(value, meter), owner.Own(context.MkBV(0, 32)))));
        foreach (var previous in _emptyArrayOrder)
        {
            meter.Consume();
            if (HaveDistinctScalarElements(term.Type, previous.Key))
            { AddDistinctReferenceFact(value, previous.Value); }
        }
        foreach (var literal in _stringLiteralOrder)
        {
            meter.Consume();
            AddDistinctReferenceFact(value, literal.Value);
        }
        _emptyArrays.Add(term.Type, value);
        _emptyArrayOrder.Add(new(term.Type, value));
        return value;
    }

    private bool HaveDistinctScalarElements(IrTypeId left, IrTypeId right)
    {
        var first = factory.GetTypeInfo(left).ElementType ?? throw new UnsupportedIrEncodingException();
        var second = factory.GetTypeInfo(right).ElementType ?? throw new UnsupportedIrEncodingException();
        return first != second &&
            IsBooleanIntegerOrString(factory.GetTypeInfo(first)) &&
            IsBooleanIntegerOrString(factory.GetTypeInfo(second));
    }

    private void AddDistinctReferenceFact(Expr left, Expr right)
    {
        AddReferenceFact(owner.Own(context.MkNot(owner.Own(context.MkEq(left, right)))));
    }

    private Sort ReferenceSort => _referenceSort ??= context.MkUninterpretedSort("Ref");
    private Expr NullReference => _nullReference ??= owner.Own(context.MkConst("nullRef", ReferenceSort));

    internal static bool IsBooleanIntegerOrString(IrTypeInfo type)
    {
        return type.Kind is IrTypeKind.Boolean or IrTypeKind.Integer or IrTypeKind.String;
    }

    internal static bool IsBooleanOrInteger(IrTypeInfo type)
    {
        return type.Kind is IrTypeKind.Boolean or IrTypeKind.Integer;
    }

    internal static bool IsReferenceOrSequence(IrTypeInfo type)
    {
        return type.Kind is IrTypeKind.Reference or IrTypeKind.Sequence;
    }

    private static bool IsStringOrSequence(IrTypeInfo type)
    {
        return type.Kind is IrTypeKind.String or IrTypeKind.Sequence;
    }

    internal static bool IsReference(IrTypeInfo type)
    {
        return type.Kind is IrTypeKind.Reference or IrTypeKind.Sequence or IrTypeKind.String;
    }

    private bool IsPointerReference(IrTypeId type)
    {
        var info = factory.GetTypeInfo(type);
        if (info.Kind != IrTypeKind.Reference)
        { return false; }
        var name = factory.GetString(info.Name);
        return name.StartsWith("<no-assembly>::", StringComparison.Ordinal) &&
            (name.EndsWith("*", StringComparison.Ordinal) ||
             name.StartsWith("<no-assembly>::delegate*:", StringComparison.Ordinal));
    }

    private FuncDecl RuntimeTypeFunction
    {
        get
        {
            if (_runtimeType == null)
            {
                using var tag = context.MkBitVecSort(32);
                _runtimeType = context.MkFuncDecl("rtype", ReferenceSort, tag);
            }
            return _runtimeType;
        }
    }

    private FuncDecl UnknownInstance(IrTypeId tested, bool exact)
    {
        if (!_unknownInstances.TryGetValue((tested, exact), out var predicate))
        {
            using var boolean = context.MkBoolSort();
            predicate = context.MkFuncDecl((exact ? "rtype_exact" : "rtype_is") + tested.Value.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ReferenceSort, boolean);
            _unknownInstances.Add((tested, exact), predicate);
        }
        return predicate;
    }

    private BoolExpr EncodeTypeTest(IrTypeTestTerm test, SmtQueryResourceMeter meter)
    {
        meter.Consume();
        var value = Encode(test.Value, meter);
        var tag = (BitVecExpr)owner.Own(context.MkApp(RuntimeTypeFunction, value));
        BoolExpr Is(IrTypeId runtime)
        { return (BoolExpr)owner.Own(context.MkEq(tag, owner.Own(context.MkBV(factory.RuntimeTypeTag(runtime), 32)))); }
        var decided = new List<BoolExpr>();
        var holds = new List<BoolExpr>();
        foreach (var runtime in factory.RuntimeTypes)
        {
            meter.Consume();
            bool? converts = test.Exact ? runtime == test.Tested
                : factory.TryGetRuntimeConversion(runtime, test.Tested, out var known) ? known : null;
            if (converts is not { } answer)
            { continue; }
            decided.Add(Is(runtime));
            if (answer)
            { holds.Add(Is(runtime)); }
        }
        if (!test.Exact || factory.RuntimeTypeTag(test.Tested) == 0)
        {
            holds.Add((BoolExpr)owner.Own(context.MkAnd(
                (BoolExpr)owner.Own(context.MkNot((BoolExpr)owner.Own(context.MkOr([.. decided])))),
                (BoolExpr)owner.Own(context.MkApp(UnknownInstance(test.Tested, test.Exact), value)))));
        }
        var nonNull = (BoolExpr)owner.Own(context.MkNot((BoolExpr)owner.Own(context.MkEq(value, NullReference))));
        return (BoolExpr)owner.Own(context.MkAnd(nonNull, (BoolExpr)owner.Own(context.MkOr([.. holds]))));
    }

    private Expr EncodeLength(Expr value, SmtQueryResourceMeter meter)
    {
        meter.Consume();
        if (_length == null)
        {
            using var result = context.MkBitVecSort(31);
            _length = context.MkFuncDecl("len", ReferenceSort, result);
        }
        var length = owner.Own(context.MkZeroExt(1, (BitVecExpr)owner.Own(context.MkApp(_length, value))));
        return owner.Own(context.MkITE(owner.Own(context.MkEq(value, NullReference)), owner.Own(context.MkBV(0, 32)), length));
    }

    internal ImmutableDictionary<IrVarId, IrValue> DecodeModel(VerificationQuery query, Model model, SmtQueryResourceMeter meter)
    {
        meter = RepositoryParameterGuard.NotNull(meter, nameof(meter));
        model = RepositoryParameterGuard.NotNull(model, nameof(model));
        query = RepositoryParameterGuard.NotNull(query, nameof(query));
        var values = ImmutableDictionary.CreateBuilder<IrVarId, IrValue>();
        var aliases = new Dictionary<(IrTypeId Type, string Token), IrValue>();
        var certifiedTypes = new Dictionary<string, IrTypeId>(StringComparer.Ordinal);
        var shared = new Dictionary<string, object>(StringComparer.Ordinal);
        var classTypes = new Dictionary<string, List<IrTypeId>>(StringComparer.Ordinal);
        var unknownRuntimeTypes = new HashSet<string>(StringComparer.Ordinal);
        var cacheTypes = new Dictionary<string, HashSet<IrTypeId>>(StringComparer.Ordinal);
        foreach (var cache in _defaultComparerOrder)
        {
            meter.Consume();
            if (ConcreteOpaqueValueProvider?.Invoke(cache.Term) is not { } observed)
            { continue; }
            if (observed.Type != cache.Type || observed.Kind != IrValueKind.Reference)
            { throw new UnsupportedIrEncodingException(); }
            using var evaluated = model.Evaluate(cache.Value, true);
            var token = evaluated.ToString();
            if (shared.TryGetValue(token, out var previous) && !ReferenceEquals(previous, observed.Reference))
            { throw new UnsupportedIrEncodingException(); }
            shared[token] = observed.Reference!;
            aliases[(cache.Type, token)] = observed;
            if (!cacheTypes.TryGetValue(token, out var cacheViews))
            { cacheTypes.Add(token, cacheViews = []); }
            cacheViews.Add(cache.Type);
            if (cache.Type != factory.ObjectType)
            {
                if (!classTypes.TryGetValue(token, out var types))
                { classTypes.Add(token, types = []); }
                if (!types.Contains(cache.Type))
                { types.Add(cache.Type); }
            }
        }
        foreach (var empty in _emptyArrayOrder)
        {
            meter.Consume();
            using var evaluated = model.Evaluate(empty.Value, true);
            var token = evaluated.ToString();
            var value = factory.CreateEmptyArrayValue(empty.Key);
            CertifyType(token, empty.Key);
            aliases.Add((empty.Key, token), value);
            if (!shared.ContainsKey(token))
            { shared.Add(token, value); }
        }
        var identities = new Dictionary<string, object>(StringComparer.Ordinal);
        string? emptyStringToken = null;
        foreach (var literal in _stringLiteralOrder)
        {
            meter.Consume();
            using var evaluated = model.Evaluate(literal.Value, true);
            var token = evaluated.ToString();
            var text = factory.GetString(literal.Key);
            CertifyType(token, factory.StringType);
            aliases.Add((factory.StringType, token), factory.CreateStringValue(text));
            if (!shared.ContainsKey(token))
            { shared.Add(token, text); }
            if (text.Length == 0)
            { emptyStringToken = token; }
        }
        using var nullValue = model.Evaluate(NullReference, true);
        var observations = new Dictionary<(IrTypeId Type, string Token), ImmutableDictionary<int, IrValue>>();
        DecodeArrayObservations(model, meter, observations, Decode);
        foreach (var variable in query.ModelVariables.OrderBy(variable =>
        {
            RepositoryParameterGuard.ThrowIfInvalid(variable.IsDefault, nameof(variable));
            var type = factory.GetVariableInfo(variable).Type;
            return factory.GetTypeInfo(type).Kind != IrTypeKind.Reference ? 0 : type == factory.ObjectType ? 2 : 1;
        }))
        {
            meter.Consume();
            using var evaluated = model.Evaluate(GetVariable(variable, meter), true);
            var value = Decode(factory.GetVariableInfo(variable).Type, evaluated);
            values.AddUnique(variable, value);
        }
        return values.ToImmutable();

        void CertifyType(string token, IrTypeId type)
        {
            if (certifiedTypes.TryGetValue(token, out var previous) && previous != type)
            { throw new UnsupportedIrEncodingException(); }
            certifiedTypes[token] = type;
        }

        void DecodeRuntimeType(IrObjectState state, string token, IrTypeId view, Expr evaluated)
        {
            if (_runtimeType == null || unknownRuntimeTypes.Contains(token))
            { state.RuntimeType = null; return; }
            meter.Consume();
            using var tagValue = model.Evaluate(owner.Own(context.MkApp(_runtimeType, evaluated)), true);
            var tag = tagValue is BitVecNum number ? number.BigInteger : -1;
            IrTypeId? runtime = null;
            foreach (var candidate in factory.RuntimeTypes)
            {
                if (factory.RuntimeTypeTag(candidate) == tag)
                { runtime = candidate; }
            }
            if (runtime is not { } known)
            { unknownRuntimeTypes.Add(token); state.RuntimeType = null; return; }
            if (view != factory.ObjectType && view != known)
            {
                if (!factory.TryGetRuntimeConversion(known, view, out var converts))
                { unknownRuntimeTypes.Add(token); state.RuntimeType = null; return; }
                _ = converts ? true : throw new UnsupportedIrEncodingException();
            }
            state.RuntimeType = known;
        }

        bool IsClassBase(IrTypeId ancestor, IrTypeId descendant)
        {
            RepositoryParameterGuard.ThrowIfInvalid(ancestor.IsDefault, nameof(ancestor));
            RepositoryParameterGuard.ThrowIfInvalid(descendant.IsDefault, nameof(descendant));
            for (IrTypeId? current = descendant; current.HasValue && factory.TryGetClosedClassReferenceBase(current.Value, out var parent); current = parent)
            {
                meter.Consume();
                if (current == ancestor)
                { return true; }
            }
            return false;
        }

        IrValue Decode(IrTypeId type, Expr evaluated)
        {
            var info = factory.GetTypeInfo(type);
            if (!IsReference(info))
            { return CreateValue(factory, type, evaluated)!; }
            if (evaluated.Equals(nullValue))
            { return factory.CreateNullValue(type); }
            var modelToken = evaluated.ToString();
            var token = modelToken;
            if (info.Kind == IrTypeKind.Reference && cacheTypes.TryGetValue(token, out var caches))
            {
                foreach (var declared in caches)
                {
                    meter.Consume();
                    if (!IrOpaqueCallSite.IsDefaultComparerValueView(factory, declared, type))
                    { throw new UnsupportedIrEncodingException(); }
                }
            }
            if (info.Kind == IrTypeKind.Reference && type != factory.ObjectType &&
                certifiedTypes.TryGetValue(token, out var runtimeType) &&
                IsStringOrSequence(factory.GetTypeInfo(runtimeType)) &&
                !(factory.TryGetRuntimeConversion(runtimeType, type, out var converts) && converts))
            { token = "nominal:" + token; }
            if (factory.IsClosedSealedReferenceType(type))
            {
                meter.Consume();
                CertifyType(token, type);
            }
            if (info.Kind == IrTypeKind.Reference && type != factory.ObjectType)
            {
                if (!classTypes.TryGetValue(token, out var previousTypes))
                { classTypes.Add(token, previousTypes = []); }
                foreach (var previous in previousTypes)
                {
                    meter.Consume();
                    if (type != previous && !IsClassBase(type, previous) && !IsClassBase(previous, type) &&
                        !(IsPointerReference(type) && IsPointerReference(previous)) &&
                        !(factory.IsInterfaceReferenceType(type) && factory.IsInterfaceReferenceType(previous)) &&
                        !factory.GetImplementedReferenceInterfaces(type).Contains(previous) && !factory.GetImplementedReferenceInterfaces(previous).Contains(type))
                    { throw new UnsupportedIrEncodingException(); }
                }
                if (!previousTypes.Contains(type))
                { previousTypes.Add(type); }
            }
            if (aliases.TryGetValue((type, token), out var value))
            { return value; }
            if (info.Kind == IrTypeKind.Reference)
            {
                if (!identities.TryGetValue(token, out var identity))
                {
                    // An array or string may claim an object's model value after the object was first decoded.
                    if (token != modelToken && identities.TryGetValue(modelToken, out var earlier) && earlier is IrObjectState)
                    { identities.Add(token, identity = earlier); }
                    else if (shared.TryGetValue(token, out var view))
                    { identities.Add(token, identity = view); }
                    else
                    {
                        var state = new IrObjectState();
                        identities.Add(token, identity = state);
                        if (token != modelToken)
                        { identities[modelToken] = state; }
                        FillObjectState(state, evaluated, model, meter, Decode);
                    }
                }
                if (identity is IrObjectState decodedState)
                { DecodeRuntimeType(decodedState, token, type, evaluated); }
                value = factory.CreateReferenceValue(type, identity);
            }
            else
            {
                if (certifiedTypes.TryGetValue(token, out var previous) && previous != type &&
                    factory.GetTypeInfo(previous).Kind == IrTypeKind.Reference)
                { throw new UnsupportedIrEncodingException(); }
                if (!certifiedTypes.ContainsKey(token))
                { certifiedTypes.Add(token, type); }
                using var length = model.Evaluate(EncodeLength(evaluated, meter), true);
                var count = SmtNativeUtilities.ReadNonnegativeInt32(length)!.Value;
                meter.Consume(count + 1L);
                var isString = info.Kind == IrTypeKind.String;
                var distinctEmpty = isString && count == 0 &&
                    emptyStringToken != null && emptyStringToken != token;
                if (isString && count == 0 && !distinctEmpty)
                { emptyStringToken = token; }
                var text = isString ? DecodeText(evaluated, model, meter) : null;
                value = isString
                    ? factory.CreateStringValue(distinctEmpty ? DistinctEmptyString()
                        : text?.Length == count ? text : new string('\0', count))
                    : DecodeArrayWitness(type, count, token, observations);
                if (value.Kind == IrValueKind.Sequence && shared.TryGetValue(token, out var storage) &&
                    storage is IrValue { Kind: IrValueKind.Sequence } array &&
                    IrArrayStorage.CompatibleIntegerViews(factory, array.Type, type))
                { value = IrValue.WithSequenceIdentity(value, array); }
                if (!shared.ContainsKey(token))
                { shared.Add(token, isString ? value.String : value); }
            }
            aliases[(type, token)] = value;
            return value;
        }
    }

    private static string DistinctEmptyString()
    {
        return string.Copy(string.Empty);
    }

    private IrValue DefaultValue(IrTypeId type)
    {
        RepositoryParameterGuard.ThrowIfInvalid(type.IsDefault, nameof(type));
        var info = factory.GetTypeInfo(type);
        return Classify(info) switch
        {
            ScalarEncodingKind.Boolean => factory.CreateBooleanValue(false),
            ScalarEncodingKind.Integer => factory.CreateIntegerValue(type, 0L),
            ScalarEncodingKind.Reference => factory.CreateNullValue(type),
            _ => throw new UnsupportedIrEncodingException(),
        };
    }

    internal void DisposeReferences()
    {
        foreach (var element in _elementOrder)
        { element.Dispose(); }
        _length?.Dispose();
        _runtimeType?.Dispose();
        foreach (var predicate in _unknownInstances.Values)
        { predicate.Dispose(); }
        _nominalWitnessTags?.Dispose();
        DisposeStrings();
        DisposeFields();
        _referenceSort?.Dispose();
    }
}
