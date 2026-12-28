namespace SharpProof.Ir;

internal sealed class IrFactory
{
    private static long s_nextScope;
    private readonly object _gate = new();
    // Every table below is read and written only under _gate and is never
    // enumerated in an order-dependent way, so hashed and array-backed
    // collections give the same results as persistent ones, in O(1).
    private readonly Dictionary<ExternalIdentityBucketKey, ExternalIdentityBucket> _externalIdentityBuckets = new(16, ExternalIdentityBucketKeyComparer.Instance);
    private readonly Dictionary<string, IrStringId> _stringIds = new(32, StringComparer.Ordinal);
    private readonly List<string> _strings = new(32);
    private readonly Dictionary<(IrTypeKind Kind, int Identity, int ElementType, int Width, bool Signed), IrTypeId> _typeIds = new(16);
    private readonly List<IrTypeInfo> _types = new(16);
    private IrTypeId _int8Type;
    private IrTypeId _uint8Type;
    private IrTypeId _int16Type;
    private IrTypeId _uint16Type;
    private IrTypeId _uint32Type;
    private IrTypeId _int64Type;
    private IrTypeId _uint64Type;
    private IrBooleanTerm? _falseTerm;
    private IrBooleanTerm? _trueTerm;
    private HashSet<IrTypeId>? _closedSealedReferenceTypes;
    // Types of modeled struct values this factory's programs construct. The
    // producer reads it to keep allocation-sensitive claims Unknown; it is not
    // part of the portable program.
    private HashSet<IrTypeId>? _valueStructTypes;
    // Runtime types: the exact type of each object an allocation records,
    // in registration order (a type's tag is its position plus one), and,
    // per runtime type and reference type, whether one converts to the other
    // at run time. An absent pair is not known.
    private List<IrTypeId>? _runtimeTypes;
    private Dictionary<(IrTypeId Runtime, IrTypeId Target), bool>? _runtimeConversions;
    private Dictionary<OperationId, IrTypeId>? _allocationRuntimeTypes;
    private bool _hasTypeTests;
    private readonly List<IrVariableInfo> _variables = new(16);
    // The term of each variable, by the variable's number. Variables are most of
    // a lowering's terms, and an entry of _termIds is seven times the size.
    private readonly List<IrVariableTerm?> _variableTerms = new(16);
    private readonly Dictionary<StructuralKey, IrMemberId> _memberIds = new(StructuralKeyComparer.Instance);
    private readonly List<IrMemberInfo> _members = [];
    private readonly List<IrOperationInfo> _operations = new(16);
    private readonly Dictionary<StructuralKey, IrTerm> _termIds = new(32, StructuralKeyComparer.Instance);
    private readonly List<IrTerm> _terms = new(32);
    private Dictionary<IrTypeId, IrValue>? _emptyArrays;
    private Dictionary<IrTypeId, IrTypeId?>? _closedClassReferenceBases;
    private HashSet<IrTypeId>? _interfaceReferenceTypes;
    private Dictionary<IrTypeId, HashSet<IrTypeId>>? _implementedReferenceInterfaces;
    private HashSet<IrTypeId>? _delegateReferenceTypes;
    private Dictionary<IrTypeId, ImmutableArray<ResourceStorageKind>>? _closureFrameTypes;
    private Dictionary<IrTypeId, ImmutableArray<ResourceStorageKind>>? _objectStorageTypes;
    private readonly long _scope;
    private bool _threadSafe;
    private int _identityCount;
    private long _stringEvaluations;
    // Identities and impure calls made, which no second lowering would share.
    private long _unshared;
    internal object? RuntimeTypeRelationsState;

    public IrFactory()
        : this(singleThreaded: false)
    {
    }

    internal IrFactory(bool singleThreaded)
    {
        _scope = Interlocked.Increment(ref s_nextScope);
        BooleanType = CreateBuiltInType("bool", IrBooleanTypeShape.Instance);
        IntegerType = CreateIntegerTypeCore(32, signed: true);
        StringType = CreateBuiltInType("string", IrNullableTypeShape.String);
        ObjectType = CreateBuiltInType("object", IrNullableTypeShape.Reference);
        _threadSafe = !singleThreaded;
    }

    internal void EnableThreadSafety()
    {
        Volatile.Write(ref _threadSafe, true);
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    private GateScope EnterGate()
    {
        return new GateScope(_threadSafe ? _gate : null);
    }

    private readonly ref struct GateScope
    {
        private readonly object? _gate;

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        internal GateScope(object? gate)
        {
            _gate = gate;
            if (gate != null)
            {
                Monitor.Enter(gate);
            }
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        public void Dispose()
        {
            if (_gate != null)
            {
                Monitor.Exit(_gate);
            }
        }
    }

    public IrTypeId BooleanType
    {
        get;
    }
    public IrTypeId IntegerType
    {
        get;
    }
    public IrTypeId StringType
    {
        get;
    }
    public IrTypeId ObjectType
    {
        get;
    }

    public IrTypeId GetOrCreateIntegerType(int width, bool signed)
    {
        if (width == 32 && signed && !IntegerType.IsDefault)
        {
            return IntegerType;
        }
        if (width is not (8 or 16 or 32 or 64))
        {
            throw new ArgumentOutOfRangeException(nameof(width), "Integer widths are 8, 16, 32, or 64 bits.");
        }
        using (EnterGate())
        {
            return CreateIntegerTypeCore(width, signed);
        }
    }

    private IrTypeId CreateIntegerTypeCore(int width, bool signed)
    {
        ref var cached = ref GetIntegerTypeSlot(width, signed);
        if (!cached.IsDefault)
        {
            return cached;
        }
        var key = (IrTypeKind.Integer, -1, -1, width, signed);
        var name = (width, signed) switch
        {
            (8, true) => "sbyte",
            (8, false) => "byte",
            (16, true) => "short",
            (16, false) => "ushort",
            (32, true) => "int",
            (32, false) => "uint",
            (64, true) => "long",
            _ => "ulong"
        };
        var created = CreateTypeCore(key, name, IrIntegerTypeShape.Instance, null);
        cached = created;
        return created;
    }

    private IrTypeId _int32Slot;

    private ref IrTypeId GetIntegerTypeSlot(int width, bool signed)
    {
        switch (width)
        {
            case 8:
                return ref signed ? ref _int8Type : ref _uint8Type;
            case 16:
                return ref signed ? ref _int16Type : ref _uint16Type;
            case 32:
                return ref signed ? ref _int32Slot : ref _uint32Type;
            default:
                return ref signed ? ref _int64Type : ref _uint64Type;
        }
    }

    public IrIdentityId CreateIdentity()
    {
        using (EnterGate())
        {
            _unshared++;
            return CreateIdentityCore();
        }
    }

    public IrIdentityId InternExternalIdentity<T>(T identity, IEqualityComparer<T> comparer) where T : notnull
    {
        ArgumentNullGuard.NotNull(identity, nameof(identity));
        ArgumentNullGuard.NotNull(comparer, nameof(comparer));

        if (identity is string)
        {
            throw new ArgumentException(
            "Semantic identities cannot be interned from strings.", nameof(identity));
        }

        var valueHashCode = comparer.GetHashCode(identity);
        var bucketKey = new ExternalIdentityBucketKey(
            typeof(T),
            comparer,
            valueHashCode);
        // A bucket's entries are an immutable snapshot, read outside the lock because the
        // comparer may call back into the factory. A hit, the usual case, takes the lock once.
        var comparedCount = 0;
        while (true)
        {
            ImmutableList<ExternalIdentityEntry<T>> candidates;
            using (EnterGate())
            {
                candidates = ExternalIdentityEntries<T>(bucketKey);
            }

            for (; comparedCount < candidates.Count; comparedCount++)
            {
                var candidate = candidates[comparedCount];
                if (comparer.Equals(candidate.Value, identity))
                {
                    return candidate.Id;
                }
            }

            using (EnterGate())
            {
                var entries = ExternalIdentityEntries<T>(bucketKey);
                if (entries.Count != comparedCount)
                {
                    continue;
                }

                var id = CreateIdentityCore();
                _externalIdentityBuckets[bucketKey] =
                    new ExternalIdentityBucket<T>(entries.Add(new ExternalIdentityEntry<T>(identity, id)));
                return id;
            }
        }
    }

    private ImmutableList<ExternalIdentityEntry<T>> ExternalIdentityEntries<T>(ExternalIdentityBucketKey key) where T : notnull
    {
        if (!_externalIdentityBuckets.TryGetValue(key, out var bucket))
        {
            return ImmutableList<ExternalIdentityEntry<T>>.Empty;
        }

        return (bucket as ExternalIdentityBucket<T> ??
            throw new InvalidOperationException("External identity bucket has an unexpected type.")).Entries;
    }

    public IrStringId InternString(string value)
    {
        ArgumentNullGuard.NotNull(value, nameof(value));

        using (EnterGate())
        {
            return InternStringCore(value);
        }
    }

    public string GetString(IrStringId id)
    {
        RepositoryParameterGuard.ThrowIfInvalid(id.IsDefault, nameof(id));
        using (EnterGate())
        {
            return GetScoped(id.Scope, id.Value, _strings, nameof(id));
        }
    }

    public IrTypeId GetOrCreateReferenceType(IrIdentityId identity, string displayName)
    {
        ValidateName(displayName, nameof(displayName));
        using (EnterGate())
        {
            EnsureScope(identity.Scope, nameof(identity));
            return GetOrCreateTypeCore(identity, displayName, IrNullableTypeShape.Reference, null);
        }
    }

    internal void RegisterRuntimeType(IrTypeId type)
    {
        RepositoryParameterGuard.ThrowIfInvalid(type.IsDefault, nameof(type));
        using (EnterGate())
        {
            if (GetTypeInfoCore(type, nameof(type)).Kind is not (IrTypeKind.Reference or IrTypeKind.Sequence))
            { throw new ArgumentException("A runtime type is a reference or sequence type.", nameof(type)); }
            var types = _runtimeTypes ??= [];
            if (!types.Contains(type))
            { types.Add(type); }
        }
    }

    internal ImmutableArray<IrTypeId> RuntimeTypes
    {
        get
        {
            using (EnterGate())
            {
                return _runtimeTypes == null ? [] : [.. _runtimeTypes];
            }
        }
    }

    // The positive tag of a registered runtime type, or 0.
    internal int RuntimeTypeTag(IrTypeId type)
    {
        RepositoryParameterGuard.ThrowIfInvalid(type.IsDefault, nameof(type));
        using (EnterGate())
        {
            return _runtimeTypes == null ? 0 : _runtimeTypes.IndexOf(type) + 1;
        }
    }

    internal void RegisterRuntimeConversion(IrTypeId runtime, IrTypeId target, bool converts)
    {
        RepositoryParameterGuard.ThrowIfInvalid(runtime.IsDefault, nameof(runtime));
        RepositoryParameterGuard.ThrowIfInvalid(target.IsDefault, nameof(target));
        using (EnterGate())
        {
            if (_runtimeTypes == null || !_runtimeTypes.Contains(runtime))
            { throw new ArgumentException("A runtime conversion starts at a registered runtime type.", nameof(runtime)); }
            GetTypeInfoCore(target, nameof(target));
            var conversions = _runtimeConversions ??= [];
            if (conversions.TryGetValue((runtime, target), out var existing) && existing != converts)
            { throw new ArgumentException("A runtime conversion was registered with both answers.", nameof(converts)); }
            conversions[(runtime, target)] = converts;
        }
    }

    internal bool TryGetRuntimeConversion(IrTypeId runtime, IrTypeId target, out bool converts)
    {
        RepositoryParameterGuard.ThrowIfInvalid(runtime.IsDefault, nameof(runtime));
        RepositoryParameterGuard.ThrowIfInvalid(target.IsDefault, nameof(target));
        using (EnterGate())
        {
            if (_runtimeConversions != null)
            { return _runtimeConversions.TryGetValue((runtime, target), out converts); }
            converts = false;
            return false;
        }
    }

    internal ImmutableArray<(IrTypeId Target, bool Converts)> GetRuntimeConversions(IrTypeId runtime)
    {
        RepositoryParameterGuard.ThrowIfInvalid(runtime.IsDefault, nameof(runtime));
        using (EnterGate())
        {
            return _runtimeConversions == null ? [] : [.. _runtimeConversions.Where(pair => pair.Key.Runtime == runtime)
                .Select(pair => (pair.Key.Target, pair.Value))];
        }
    }

    // The object an allocation at this operation creates has exactly this
    // runtime type. Operation ids are unique per instruction.
    internal void RegisterAllocationRuntimeType(OperationId operation, IrTypeId runtime)
    {
        RepositoryParameterGuard.ThrowIfInvalid(operation.IsDefault, nameof(operation));
        RepositoryParameterGuard.ThrowIfInvalid(runtime.IsDefault, nameof(runtime));
        using (EnterGate())
        {
            GetOperationInfoCore(operation, nameof(operation));
            if (_runtimeTypes == null || !_runtimeTypes.Contains(runtime))
            { throw new ArgumentException("An allocation's runtime type must be registered.", nameof(runtime)); }
            (_allocationRuntimeTypes ??= [])[operation] = runtime;
        }
    }

    internal bool TryGetAllocationRuntimeType(OperationId operation, out IrTypeId runtime)
    {
        RepositoryParameterGuard.ThrowIfInvalid(operation.IsDefault, nameof(operation));
        using (EnterGate())
        {
            if (_allocationRuntimeTypes != null)
            { return _allocationRuntimeTypes.TryGetValue(operation, out runtime); }
            runtime = default;
            return false;
        }
    }

    internal void RegisterValueStructType(IrTypeId type)
    {
        RepositoryParameterGuard.ThrowIfInvalid(type.IsDefault, nameof(type));
        using (EnterGate())
        {
            (_valueStructTypes ??= []).Add(type);
        }
    }

    internal bool IsValueStructType(IrTypeId type)
    {
        RepositoryParameterGuard.ThrowIfInvalid(type.IsDefault, nameof(type));
        using (EnterGate())
        {
            return _valueStructTypes != null && _valueStructTypes.Contains(type);
        }
    }

    internal void RegisterClosedSealedReferenceType(IrTypeId type)
    {
        using (EnterGate())
        {
            if (type == ObjectType ||
                GetTypeInfoCore(type, nameof(type)).Kind != IrTypeKind.Reference || _closureFrameTypes?.ContainsKey(type) == true)
            { throw new ArgumentException("A certificate requires a Total nominal reference type.", nameof(type)); }
            (_closedSealedReferenceTypes ??= []).Add(type);
        }
    }

    internal bool IsClosedSealedReferenceType(IrTypeId type)
    {
        RepositoryParameterGuard.ThrowIfInvalid(type.IsDefault, nameof(type));
        using (EnterGate())
        {
            GetTypeInfoCore(type, nameof(type));
            return _closedSealedReferenceTypes != null && _closedSealedReferenceTypes.Contains(type);
        }
    }

    internal void RegisterObjectStorageType(IrTypeId type, ImmutableArray<ResourceStorageKind> fields)
    {
        RepositoryParameterGuard.ThrowIfInvalid(type.IsDefault, nameof(type));
        RepositoryParameterGuard.RequireInitialized(fields.IsDefault, nameof(fields), "Array must be initialized.");
        ResourceAllocationShape.Object(fields);
        using (EnterGate())
        {
            if (type == ObjectType ||
                GetTypeInfoCore(type, nameof(type)).Kind != IrTypeKind.Reference ||
                _closedClassReferenceBases == null || !_closedClassReferenceBases.TryGetValue(type, out var parent) || parent.HasValue ||
                _interfaceReferenceTypes?.Contains(type) == true || _delegateReferenceTypes?.Contains(type) == true ||
                _closureFrameTypes?.ContainsKey(type) == true)
            { throw new ArgumentException("Object storage requires a Total direct nominal class.", nameof(type)); }
            var storage = _objectStorageTypes ??= [];
            if (storage.TryGetValue(type, out var previous) && !previous.SequenceEqual(fields))
            { throw new ArgumentException("An object type cannot change its complete field storage.", nameof(fields)); }
            storage[type] = fields;
        }
    }

    internal bool TryGetObjectStorageType(IrTypeId type, out ImmutableArray<ResourceStorageKind> fields)
    {
        RepositoryParameterGuard.ThrowIfInvalid(type.IsDefault, nameof(type));
        using (EnterGate())
        {
            GetTypeInfoCore(type, nameof(type));
            if (_objectStorageTypes != null)
            { return _objectStorageTypes.TryGetValue(type, out fields); }
            fields = default;
            return false;
        }
    }

    internal void RegisterClosureFrameType(IrTypeId type, ImmutableArray<ResourceStorageKind> fields)
    {
        RepositoryParameterGuard.ThrowIfInvalid(type.IsDefault, nameof(type));
        RepositoryParameterGuard.RequireInitialized(fields.IsDefault, nameof(fields), "Array must be initialized.");
        ResourceAllocationShape.Object(fields);
        using (EnterGate())
        {
            if (fields.IsEmpty || type == ObjectType ||
                GetTypeInfoCore(type, nameof(type)).Kind != IrTypeKind.Reference || _closedSealedReferenceTypes?.Contains(type) == true || _implementedReferenceInterfaces?.ContainsKey(type) == true ||
                _interfaceReferenceTypes?.Contains(type) == true || _closedClassReferenceBases?.ContainsKey(type) == true || _delegateReferenceTypes?.Contains(type) == true)
            { throw new ArgumentException("A closure frame requires a Total nominal frame and nonempty storage fields.", nameof(type)); }
            var frames = _closureFrameTypes ??= [];
            if (frames.TryGetValue(type, out var previous) && !previous.SequenceEqual(fields))
            { throw new ArgumentException("A closure frame cannot change storage fields.", nameof(fields)); }
            frames[type] = fields;
        }
    }

    internal bool TryGetClosureFrameType(IrTypeId type, out ImmutableArray<ResourceStorageKind> fields)
    {
        RepositoryParameterGuard.ThrowIfInvalid(type.IsDefault, nameof(type));
        using (EnterGate())
        {
            GetTypeInfoCore(type, nameof(type));
            if (_closureFrameTypes != null)
            { return _closureFrameTypes.TryGetValue(type, out fields); }
            fields = default;
            return false;
        }
    }

    internal void RegisterDelegateReferenceType(IrTypeId type)
    {
        RepositoryParameterGuard.ThrowIfInvalid(type.IsDefault, nameof(type));
        using (EnterGate())
        {
            if (type == ObjectType ||
                GetTypeInfoCore(type, nameof(type)).Kind != IrTypeKind.Reference ||
                _interfaceReferenceTypes?.Contains(type) == true || _closedClassReferenceBases?.ContainsKey(type) == true || _closureFrameTypes?.ContainsKey(type) == true)
            { throw new ArgumentException("A delegate certificate requires a Total nominal delegate type.", nameof(type)); }
            (_delegateReferenceTypes ??= []).Add(type);
        }
    }

    internal bool IsDelegateReferenceType(IrTypeId type)
    {
        RepositoryParameterGuard.ThrowIfInvalid(type.IsDefault, nameof(type));
        using (EnterGate())
        {
            GetTypeInfoCore(type, nameof(type));
            return _delegateReferenceTypes != null && _delegateReferenceTypes.Contains(type);
        }
    }

    internal void RegisterClosedClassReferenceType(IrTypeId type, IrTypeId? baseType)
    {
        using (EnterGate())
        {
            if (type == ObjectType ||
                GetTypeInfoCore(type, nameof(type)).Kind != IrTypeKind.Reference || _interfaceReferenceTypes?.Contains(type) == true || _delegateReferenceTypes?.Contains(type) == true || _closureFrameTypes?.ContainsKey(type) == true ||
                baseType.HasValue && (baseType == type || baseType == ObjectType ||
                    _closedClassReferenceBases == null || !_closedClassReferenceBases.ContainsKey(baseType.Value)))
            { throw new ArgumentException("A class certificate requires a nominal type and a certified base.", nameof(type)); }
            var bases = _closedClassReferenceBases ??= [];
            if (bases.TryGetValue(type, out var previous) && previous != baseType)
            { throw new ArgumentException("A class certificate cannot change its base.", nameof(baseType)); }
            bases[type] = baseType;
        }
    }

    internal bool TryGetClosedClassReferenceBase(IrTypeId type, out IrTypeId? baseType)
    {
        using (EnterGate())
        {
            GetTypeInfoCore(type, nameof(type));
            if (_closedClassReferenceBases != null)
            { return _closedClassReferenceBases.TryGetValue(type, out baseType); }
            baseType = null;
            return false;
        }
    }

    internal void RegisterInterfaceReferenceType(IrTypeId type)
    {
        using (EnterGate())
        {
            if (type == ObjectType ||
                GetTypeInfoCore(type, nameof(type)).Kind != IrTypeKind.Reference || _closedClassReferenceBases?.ContainsKey(type) == true || _delegateReferenceTypes?.Contains(type) == true || _closureFrameTypes?.ContainsKey(type) == true)
            { throw new ArgumentException("An interface certificate requires a Total nominal interface.", nameof(type)); }
            (_interfaceReferenceTypes ??= []).Add(type);
        }
    }

    internal bool IsInterfaceReferenceType(IrTypeId type)
    {
        using (EnterGate())
        {
            GetTypeInfoCore(type, nameof(type));
            return _interfaceReferenceTypes != null && _interfaceReferenceTypes.Contains(type);
        }
    }

    internal void RegisterImplementedReferenceInterface(IrTypeId type, IrTypeId interfaceType)
    {
        using (EnterGate())
        {
            if (type == ObjectType || type == interfaceType ||
                GetTypeInfoCore(type, nameof(type)).Kind != IrTypeKind.Reference || _closureFrameTypes?.ContainsKey(type) == true || _interfaceReferenceTypes?.Contains(interfaceType) != true)
            { throw new ArgumentException("An implemented interface requires certified nominal views.", nameof(interfaceType)); }
            var map = _implementedReferenceInterfaces ??= [];
            if (!map.TryGetValue(type, out var interfaces))
            { map.Add(type, interfaces = []); }
            interfaces.Add(interfaceType);
        }
    }

    internal ImmutableArray<IrTypeId> GetImplementedReferenceInterfaces(IrTypeId type)
    {
        RepositoryParameterGuard.ThrowIfInvalid(type.IsDefault, nameof(type));
        using (EnterGate())
        {
            GetTypeInfoCore(type, nameof(type));
            return _implementedReferenceInterfaces != null && _implementedReferenceInterfaces.TryGetValue(type, out var interfaces)
                ? [.. interfaces.OrderBy(id => id.IsDefault ? throw new ArgumentException("A type must be initialized.", nameof(id)) : id.Value)]
                : [];
        }
    }

    public IrTypeId GetOrCreateSequenceType(IrTypeId elementType)
    {
        RepositoryParameterGuard.ThrowIfInvalid(elementType.IsDefault, nameof(elementType));
        using (EnterGate())
        {
            var element = GetTypeInfoCore(elementType, nameof(elementType));
            var key = (IrTypeKind.Sequence, -1, elementType.Value, 0, false);
            if (_typeIds.TryGetValue(key, out var existing))
            {
                return existing;
            }

            return CreateTypeCore(
                key,
                GetStringCore(element.Name) + "[]",
                IrNullableTypeShape.Sequence,
                elementType);
        }
    }

    public IrTypeId GetOrCreateSequenceType(IrIdentityId identity, IrTypeId elementType, string displayName)
    {
        RepositoryParameterGuard.ThrowIfInvalid(elementType.IsDefault, nameof(elementType));
        ValidateName(displayName, nameof(displayName));
        using (EnterGate())
        {
            EnsureScope(identity.Scope, nameof(identity));
            GetTypeInfoCore(elementType, nameof(elementType));
            return GetOrCreateTypeCore(identity, displayName, IrNullableTypeShape.Sequence, elementType);
        }
    }

    public IrTypeInfo GetTypeInfo(IrTypeId id)
    {
        RepositoryParameterGuard.ThrowIfInvalid(id.IsDefault, nameof(id));
        using (EnterGate())
        {
            return GetTypeInfoCore(id, nameof(id));
        }
    }

    // What the factory has made so far. Two marks enclose what one lowering
    // made: ids count up from zero.
    internal IrFactoryMark Mark()
    {
        lock (_gate)
        { return new(_variables.Count, _operations.Count, _terms.Count, _stringEvaluations, _unshared); }
    }

    internal IrTerm TermAt(int index /* SPINT001: all values valid - the list rejects an index it lacks */)
    {
        lock (_gate)
        { return _terms[index]; }
    }

    internal IrVarId VariableAt(int index /* SPINT001: all values valid - the list rejects an index it lacks */)
    { return new(_scope, index); }

    internal OperationId OperationAt(int index /* SPINT001: all values valid - the list rejects an index it lacks */)
    { return new(_scope, index); }

    public IrVarId CreateVariable(string name, IrTypeId type)
    {
        RepositoryParameterGuard.ThrowIfInvalid(type.IsDefault, nameof(type));
        ValidateName(name, nameof(name));
        using (EnterGate())
        {
            GetTypeInfoCore(type, nameof(type));
            var id = new IrVarId(_scope, _variables.Count);
            _variables.Add(new IrVariableInfo(id, InternStringCore(name), type));
            _variableTerms.Add(null);
            return id;
        }
    }

    public IrVariableInfo GetVariableInfo(IrVarId id)
    {
        if (id.IsDefault)
        {
            throw new System.ArgumentException("Variable ID is not owned by this factory.", nameof(id));
        }
        using (EnterGate())
        {
            return GetVariableInfoCore(id, nameof(id));
        }
    }

    public IrMemberId GetOrCreateMember(IrIdentityId identity /* SPINT001: all values valid - GetOrCreateMemberSnapshot validates the identity scope under the factory gate */, IrTypeId declaringType, string name /* SPINT001: all values valid - GetOrCreateMemberSnapshot validates names after parameter types to preserve guard ordering */, IrTypeId returnType, bool isStatic,
        params IrTypeId[] parameterTypes)
    {
        RepositoryParameterGuard.ThrowIfInvalid(declaringType.IsDefault, nameof(declaringType));
        RepositoryParameterGuard.ThrowIfInvalid(returnType.IsDefault, nameof(returnType));
        ArgumentNullGuard.NotNull(parameterTypes, nameof(parameterTypes));
        return GetOrCreateMemberSnapshot(identity, declaringType, name, returnType, isStatic, ImmutableArray.CreateRange(parameterTypes));
    }

    internal IrMemberId GetOrCreateMemberSnapshot(IrIdentityId identity, IrTypeId declaringType, string name, IrTypeId returnType, bool isStatic,
        ImmutableArray<IrTypeId> parameterTypes)
    {
        RepositoryParameterGuard.ThrowIfInvalid(declaringType.IsDefault, nameof(declaringType));
        RepositoryParameterGuard.ThrowIfInvalid(returnType.IsDefault, nameof(returnType));
        RepositoryParameterGuard.RequireInitialized(parameterTypes.IsDefault, nameof(parameterTypes), "Array must be initialized.");
        var parameters = parameterTypes;
        var parameterIds = ImmutableArray.CreateRange(
            parameters.Select(static parameter => parameter.IsDefault ? throw new System.ArgumentOutOfRangeException(nameof(parameter)) : (parameter.Value)));
        ValidateName(name, nameof(name));

        using (EnterGate())
        {
            EnsureScope(identity.Scope, nameof(identity));
            GetTypeInfoCore(declaringType, nameof(declaringType));
            GetTypeInfoCore(returnType, nameof(returnType));
            foreach (var parameterType in parameters)
            {
                GetTypeInfoCore(parameterType, nameof(parameterTypes));
            }

            var key = new StructuralKey(
                default, declaringType.Value, identity.Value, returnType.Value, isStatic ? 1 : 0,
                children: parameterIds);
            if (_memberIds.TryGetValue(key, out var existing))
            {
                return existing;
            }

            var nameId = InternStringCore(name);
            var id = new IrMemberId(_scope, _members.Count);
            _memberIds.Add(key, id);
            _members.Add(new IrMemberInfo(id, identity, declaringType, nameId, returnType, isStatic, parameters));
            return id;
        }
    }

    public IrMemberInfo GetMemberInfo(IrMemberId id)
    {
        RepositoryParameterGuard.ThrowIfInvalid(id.IsDefault, nameof(id));
        using (EnterGate())
        {
            return GetMemberInfoCore(id, nameof(id));
        }
    }

    public OperationId CreateOperation(string? description = null, IrSourceSpan? sourceSpan = null)
    {
        return CreateOperation(new IrOperationLabel(description), sourceSpan);
    }

    internal OperationId CreateOperation(IrOperationLabel /* SPINT001: all values valid - the default label describes nothing */ label, IrSourceSpan? sourceSpan = null)
    {
        using (EnterGate())
        {
            var id = new OperationId(_scope, _operations.Count);
            _operations.Add(new IrOperationInfo(this, id, label, sourceSpan));
            return id;
        }
    }

    public IrOperationInfo GetOperationInfo(OperationId id)
    {
        RepositoryParameterGuard.ThrowIfInvalid(id.IsDefault, nameof(id));
        using (EnterGate())
        {
            return GetOperationInfoCore(id, nameof(id));
        }
    }

    public IrTerm GetTerm(IrId id)
    {
        RepositoryParameterGuard.ThrowIfInvalid(id.IsDefault, nameof(id));
        using (EnterGate())
        {
            return GetScoped(id.Scope, id.Value, _terms, nameof(id));
        }
    }

    public IrValue CreateBooleanValue(bool value)
    {
        return new(BooleanType, IrValueKind.Boolean, value);
    }

    public IrValue CreateIntegerValue(long value)
    {
        return CreateIntegerValue(IntegerType, value);
    }

    public IrValue CreateIntegerValue(IrTypeId type, long value)
    {
        RepositoryParameterGuard.ThrowIfInvalid(type.IsDefault, nameof(type));
        return new(type, IrValueKind.Integer, IrInteger.FromNumber(GetTypeInfo(type), value));
    }

    public IrValue CreateIntegerValue(IrTypeId type, ulong value)
    {
        RepositoryParameterGuard.ThrowIfInvalid(type.IsDefault, nameof(type));
        return new(type, IrValueKind.Integer, IrInteger.FromNumber(GetTypeInfo(type), value));
    }

    public IrValue CreateIntegerValueFromBits(IrTypeId type, ulong bits)
    {
        RepositoryParameterGuard.ThrowIfInvalid(type.IsDefault, nameof(type));
        return new(type, IrValueKind.Integer, IrInteger.FromBits(GetTypeInfo(type), bits));
    }

    public IrValue CreateStringValue(string value)
    {
        ArgumentNullGuard.NotNull(value, nameof(value));
        if (!Utf16WellFormedness.IsWellFormed(value))
        {
            throw new ArgumentException(
                "String values require well-formed UTF-16.",
                nameof(value));
        }

        return new IrValue(StringType, IrValueKind.String, value);
    }

    public IrValue CreateNullValue(IrTypeId type)
    {
        using (EnterGate())
        {
            RequireNullableTypeCore(type, nameof(type));

            return new IrValue(type, IrValueKind.Null, null);
        }
    }

    public IrValue CreateReferenceValue(IrTypeId type, object identity)
    {
        ArgumentNullGuard.NotNull(identity, nameof(identity));

        using (EnterGate())
        {
            if (GetTypeInfoCore(type, nameof(type)).Kind != IrTypeKind.Reference)
            {
                throw new ArgumentException("Reference values require a reference type.", nameof(type));
            }

            return new IrValue(type, IrValueKind.Reference, identity);
        }
    }

    public IrValue CreateSequenceValue(IrTypeId type, IEnumerable<IrValue> elements)
    {
        RepositoryParameterGuard.ThrowIfInvalid(type.IsDefault, nameof(type));
        ArgumentNullGuard.NotNull(elements, nameof(elements));

        IrTypeId elementType;
        using (EnterGate())
        {
            var info = GetTypeInfoCore(type, nameof(type));
            if (info.Kind != IrTypeKind.Sequence || info.ElementType == null)
            {
                throw new ArgumentException("Sequence values require a sequence type.", nameof(type));
            }

            elementType = info.ElementType.Value;
        }

        var values = ImmutableArray.CreateBuilder<IrValue>();
        foreach (var value in elements)
        {
            if (value == null || value.Type != elementType)
            {
                throw new ArgumentException(
                    "Every sequence element must match the sequence element type.",
                    nameof(elements));
            }

            values.Add(value);
        }

        return new IrValue(
            type,
            IrValueKind.Sequence,
            values.ToImmutable());
    }

    public IrBooleanTerm Boolean(bool value)
    {
        var cached = value ? Volatile.Read(ref _trueTerm) : Volatile.Read(ref _falseTerm);
        if (cached != null)
        {
            return cached;
        }
        using (EnterGate())
        {
            ref var slot = ref value ? ref _trueTerm : ref _falseTerm;
            var created = slot ?? Intern(
                new StructuralKey(IrTermKind.Boolean, BooleanType.Value, value ? 1 : 0),
                (BooleanType, value),
                static (id, state) => id.IsDefault ? throw new System.ArgumentOutOfRangeException(nameof(id)) : (new IrBooleanTerm(id, state.BooleanType, state.value)));
            Volatile.Write(ref slot, created);
            return created;
        }
    }

    public IrIntegerTerm Integer(long value)
    {
        return Integer(IntegerType, value);
    }

    public IrIntegerTerm Integer(IrTypeId type, long value)
    {
        RepositoryParameterGuard.ThrowIfInvalid(type.IsDefault, nameof(type));
        return IntegerCore(type, IrInteger.FromNumber(GetTypeInfo(type), value));
    }

    public IrIntegerTerm Integer(IrTypeId type, ulong value)
    {
        RepositoryParameterGuard.ThrowIfInvalid(type.IsDefault, nameof(type));
        return IntegerCore(type, IrInteger.FromNumber(GetTypeInfo(type), value));
    }

    public IrIntegerTerm IntegerBits(IrTypeId type, ulong bits)
    {
        RepositoryParameterGuard.ThrowIfInvalid(type.IsDefault, nameof(type));
        return IntegerCore(type, IrInteger.FromBits(GetTypeInfo(type), bits));
    }

    private IrIntegerTerm IntegerCore(IrTypeId type, IrInteger value)
    {
        RepositoryParameterGuard.ThrowIfInvalid(type.IsDefault, nameof(type));
        using (EnterGate())
        {
            return Intern(
                new StructuralKey(IrTermKind.Integer, type.Value, number: unchecked((long)value.Bits)),
                (type, value),
                static (id, state) => id.IsDefault ? throw new System.ArgumentOutOfRangeException(nameof(id)) : (new IrIntegerTerm(id, state.type, state.value)));
        }
    }

    public IrStringTerm String(string value)
    {
        ArgumentNullGuard.NotNull(value, nameof(value));
        if (!Utf16WellFormedness.IsWellFormed(value))
        {
            throw new ArgumentException(
                "String terms require well-formed UTF-16.",
                nameof(value));
        }

        using (EnterGate())
        {
            var stringId = InternStringCore(value);
            return Intern(
                new StructuralKey(IrTermKind.String, StringType.Value, stringId.Value),
                (StringType, stringId),
                static (id, state) => id.IsDefault ? throw new System.ArgumentOutOfRangeException(nameof(id)) : (new IrStringTerm(id, state.StringType, state.stringId)));
        }
    }

    public IrNullTerm Null(IrTypeId type)
    {
        using (EnterGate())
        {
            RequireNullableTypeCore(type, nameof(type));
            return NullCore(type);
        }
    }

    public IrEmptyArrayTerm EmptyArray(IrTypeId type)
    {
        using (EnterGate())
        {
            if (GetTypeInfo(type).Kind != IrTypeKind.Sequence)
            { throw new ArgumentException("An empty array requires a Total sequence type.", nameof(type)); }
            return Intern(new StructuralKey(IrTermKind.EmptyArray, type.Value), type,
                static (id, valueType) => id.IsDefault ? throw new System.ArgumentOutOfRangeException(nameof(id)) : valueType.IsDefault ? throw new System.ArgumentOutOfRangeException(nameof(valueType)) : (new IrEmptyArrayTerm(id, valueType)));
        }
    }

    public IrValue CreateEmptyArrayValue(IrTypeId type)
    {
        RepositoryParameterGuard.ThrowIfInvalid(type.IsDefault, nameof(type));
        using (EnterGate())
        {
            EmptyArray(type);
            var map = _emptyArrays ??= [];
            if (!map.TryGetValue(type, out var value))
            { map.Add(type, value = CreateSequenceValue(type, ImmutableArray<IrValue>.Empty)); }
            return value;
        }
    }

    public IrVariableTerm Variable(IrVarId variable)
    {
        RepositoryParameterGuard.ThrowIfInvalid(variable.IsDefault, nameof(variable));
        using (EnterGate())
        {
            var info = GetVariableInfoCore(variable, nameof(variable));
            if (_variableTerms[variable.Value] is { } existing)
            {
                return existing;
            }
            var term = new IrVariableTerm(new IrId(_scope, _terms.Count), info.Type, variable);
            _variableTerms[variable.Value] = term;
            _terms.Add(term);
            return term;
        }
    }

    public IrOpaqueTerm PureOpaque(IrMemberId member, IrTerm? receiver, params IrTerm[] arguments)
    {
        RepositoryParameterGuard.ThrowIfInvalid(member.IsDefault, nameof(member));
        ArgumentNullGuard.NotNull(arguments, nameof(arguments));
        return Opaque(member, receiver, ImmutableArray.CreateRange(arguments), IrOpaquePurity.Pure, default);
    }

    public IrOpaqueTerm ImpureOpaque(OperationId operation, IrMemberId member, IrTerm? receiver, params IrTerm[] arguments)
    {
        RepositoryParameterGuard.ThrowIfInvalid(member.IsDefault, nameof(member));
        RepositoryParameterGuard.ThrowIfInvalid(operation.IsDefault, nameof(operation));
        ArgumentNullGuard.NotNull(arguments, nameof(arguments));
        return Opaque(member, receiver, ImmutableArray.CreateRange(arguments), IrOpaquePurity.Impure, operation);
    }

    internal IrOpaqueTerm PureOpaqueSnapshot(IrMemberId member, IrTerm? receiver, ImmutableArray<IrTerm> arguments)
    {
        RepositoryParameterGuard.ThrowIfInvalid(member.IsDefault, nameof(member));
        RepositoryParameterGuard.RequireInitialized(arguments.IsDefault, nameof(arguments), "Array must be initialized.");
        return Opaque(member, receiver, arguments, IrOpaquePurity.Pure, default);
    }

    internal IrOpaqueTerm ImpureOpaqueSnapshot(OperationId operation, IrMemberId member, IrTerm? receiver, ImmutableArray<IrTerm> arguments)
    {
        RepositoryParameterGuard.ThrowIfInvalid(member.IsDefault, nameof(member));
        RepositoryParameterGuard.ThrowIfInvalid(operation.IsDefault, nameof(operation));
        RepositoryParameterGuard.RequireInitialized(arguments.IsDefault, nameof(arguments), "Array must be initialized.");
        return Opaque(member, receiver, arguments, IrOpaquePurity.Impure, operation);
    }

    public IrTerm Unary(IrUnaryOperator @operator, IrTerm operand)
    {
        ArgumentNullGuard.NotNull(operand, nameof(operand));

        using (EnterGate())
        {
            EnsureTermCore(operand, nameof(operand));
            var semantics = IrOperatorCatalog.Get(@operator);
            var expectedType = operand.Type;
            if (GetTypeInfoCore(operand.Type, nameof(operand)).Kind != semantics.Operand)
            {
                throw new ArgumentException("The operand type is not valid for the unary operator.", nameof(operand));
            }

            var folded = IrTermServices.FoldUnary(this, @operator, operand);
            if (folded != null)
            {
                return folded;
            }

            return Intern(
                new StructuralKey(IrTermKind.Unary, expectedType.Value, semantics.Key,
                    second: operand.Id.Value),
                (expectedType, @operator, operand),
                static (id, state) => id.IsDefault ? throw new System.ArgumentOutOfRangeException(nameof(id)) : (new IrUnaryTerm(
                    id, state.expectedType, state.@operator, state.operand)));
        }
    }

    public IrTerm Binary(IrBinaryOperator @operator, IrTerm left, IrTerm right)
    {
        left = RepositoryParameterGuard.NotNull(left, nameof(left));
        right = RepositoryParameterGuard.NotNull(right, nameof(right));
        return Binary(@operator, left, right, foldStringConcat: true);
    }

    internal IrTerm RewriteBinary(IrBinaryOperator @operator, IrTerm left, IrTerm right)
    {
        left = RepositoryParameterGuard.NotNull(left, nameof(left));
        right = RepositoryParameterGuard.NotNull(right, nameof(right));
        return Binary(@operator, left, right, foldStringConcat: false);
    }

    private IrTerm Binary(IrBinaryOperator @operator, IrTerm left, IrTerm right, bool foldStringConcat)
    {
        ArgumentNullGuard.NotNull(left, nameof(left));
        ArgumentNullGuard.NotNull(right, nameof(right));

        using (EnterGate())
        {
            EnsureTermCore(left, nameof(left));
            EnsureTermCore(right, nameof(right));
            var semantics = IrOperatorCatalog.Get(@operator);
            var resultType = IrTermServices.ValidateBinaryAndGetResultType(
                this,
                @operator,
                semantics.Operand,
                semantics.Result,
                left,
                right);
            var folded = foldStringConcat || @operator != IrBinaryOperator.StringConcat
                ? IrTermServices.FoldBinary(this, @operator, left, right)
                : null;
            if (folded != null)
            {
                return folded;
            }

            return Intern(
                new StructuralKey(IrTermKind.Binary, resultType.Value, semantics.Key,
                    second: left.Id.Value, third: right.Id.Value),
                (resultType, @operator, left, right),
                static (id, state) => id.IsDefault ? throw new System.ArgumentOutOfRangeException(nameof(id)) : (new IrBinaryTerm(
                    id, state.resultType, state.@operator, state.left, state.right)));
        }
    }

    // The concatenation of `left` and `right` as evaluation `allocation` of
    // this factory made it, or as a new one.
    internal IrTerm StringConcatEvaluation(IrTerm left, IrTerm right, long allocation = 0)
    {
        left = RepositoryParameterGuard.NotNull(left, nameof(left));
        right = RepositoryParameterGuard.NotNull(right, nameof(right));

        using (EnterGate())
        {
            EnsureTermCore(left, nameof(left));
            EnsureTermCore(right, nameof(right));
            var semantics = IrOperatorCatalog.Get(IrBinaryOperator.StringConcat);
            var resultType = IrTermServices.ValidateBinaryAndGetResultType(
                this,
                IrBinaryOperator.StringConcat,
                semantics.Operand,
                semantics.Result,
                left,
                right);
            var evaluation = allocation != 0 ? allocation : ++_stringEvaluations;
            var content = RewriteBinary(IrBinaryOperator.StringConcat,
                left is IrBinaryTerm { Content: { } leftContent } ? leftContent : left,
                right is IrBinaryTerm { Content: { } rightContent } ? rightContent : right);
            return Intern(
                new StructuralKey(IrTermKind.Binary, resultType.Value, semantics.Key,
                    second: left.Id.Value, third: right.Id.Value, number: evaluation),
                (resultType, left, right, evaluation, content),
                static (id, state) => id.IsDefault ? throw new System.ArgumentOutOfRangeException(nameof(id)) : (new IrBinaryTerm(
                    id, state.resultType, IrBinaryOperator.StringConcat, state.left, state.right)
                { Allocation = state.evaluation, Content = state.content }));
        }
    }

    public IrTerm Conditional(IrTerm condition, IrTerm whenTrue, IrTerm whenFalse)
    {
        ArgumentNullGuard.NotNull(condition, nameof(condition));
        ArgumentNullGuard.NotNull(whenTrue, nameof(whenTrue));
        ArgumentNullGuard.NotNull(whenFalse, nameof(whenFalse));

        using (EnterGate())
        {
            EnsureTermCore(condition, nameof(condition));
            EnsureTermCore(whenTrue, nameof(whenTrue));
            EnsureTermCore(whenFalse, nameof(whenFalse));
            if (condition.Type != BooleanType)
            {
                throw new ArgumentException("The conditional guard must be boolean.", nameof(condition));
            }

            if (whenTrue.Type != whenFalse.Type)
            {
                throw new ArgumentException(
                "Conditional branches must have the same type.", nameof(whenFalse));
            }

            if (condition is IrBooleanTerm literal)
            {
                return literal.Value ? whenTrue : whenFalse;
            }

            return Intern(new StructuralKey(
                    IrTermKind.Conditional, whenTrue.Type.Value,
                    first: condition.Id.Value, second: whenTrue.Id.Value,
                    third: whenFalse.Id.Value),
                (whenTrue.Type, condition, whenTrue, whenFalse),
                static (id, state) => id.IsDefault ? throw new System.ArgumentOutOfRangeException(nameof(id)) : (new IrConditionalTerm(
                    id, state.Type, state.condition, state.whenTrue, state.whenFalse)));
        }
    }

    public IrTerm Cast(IrTypeId targetType, IrTerm operand)
    {
        ArgumentNullGuard.NotNull(operand, nameof(operand));

        using (EnterGate())
        {
            var target = GetTypeInfoCore(targetType, nameof(targetType));
            EnsureTermCore(operand, nameof(operand));
            if (operand.Type == targetType)
            {
                return operand;
            }

            var source = GetTypeInfoCore(operand.Type, nameof(operand));
            if (source.Kind == IrTypeKind.Integer && target.Kind == IrTypeKind.Integer &&
                source.Width != 0 && target.Width != 0)
            {
                if (operand is IrIntegerTerm integer)
                {
                    return IntegerBits(targetType, integer.Integer.ConvertBits(target.Width));
                }
                return Intern(
                    new StructuralKey(IrTermKind.Cast, targetType.Value, first: operand.Id.Value),
                    (targetType, operand),
                    static (id, state) => id.IsDefault ? throw new System.ArgumentOutOfRangeException(nameof(id)) : (new IrCastTerm(id, state.targetType, state.operand)));
            }
            var isUnboxing =
                source.Kind == IrTypeKind.Reference &&
                target.Kind is IrTypeKind.Boolean or IrTypeKind.Integer;
            if (!IrOperatorCatalog.IsNullable(source.Kind))
            {
                throw new ArgumentException(
                    "Non-identity casts require a string, reference, or sequence operand.",
                    nameof(operand));
            }

            if (!IrOperatorCatalog.IsNullable(target.Kind) && !isUnboxing)
            {
                throw new ArgumentException(
                    "Non-identity casts require a reference-like target or " +
                    "a boolean or integer unboxing target.",
                    nameof(targetType));
            }

            if (operand is IrNullTerm && IrOperatorCatalog.IsNullable(target.Kind))
            {
                return NullCore(targetType);
            }

            return Intern(
                new StructuralKey(IrTermKind.Cast, targetType.Value,
                    first: operand.Id.Value),
                (targetType, operand),
                static (id, state) => id.IsDefault ? throw new System.ArgumentOutOfRangeException(nameof(id)) : (new IrCastTerm(id, state.targetType, state.operand)));
        }
    }

    // Reports whether Cast accepts this operand and target, without throwing. The guards mirror
    // Cast's, so a caller that must not crash on an unsupported cast can abstain instead.
    public bool CanCast(IrTypeId targetType, IrTerm operand)
    {
        ArgumentNullGuard.NotNull(operand, nameof(operand));

        using (EnterGate())
        {
            var target = GetTypeInfoCore(targetType, nameof(targetType));
            EnsureTermCore(operand, nameof(operand));
            if (operand.Type == targetType)
            {
                return true;
            }

            var source = GetTypeInfoCore(operand.Type, nameof(operand));
            if (source.Kind == IrTypeKind.Integer && target.Kind == IrTypeKind.Integer &&
                source.Width != 0 && target.Width != 0)
            {
                return true;
            }

            var isUnboxing =
                source.Kind == IrTypeKind.Reference &&
                target.Kind is IrTypeKind.Boolean or IrTypeKind.Integer;
            return IrOperatorCatalog.IsNullable(source.Kind) &&
                (IrOperatorCatalog.IsNullable(target.Kind) || isUnboxing);
        }
    }

    public IrTerm Length(IrTerm value)
    {
        ArgumentNullGuard.NotNull(value, nameof(value));

        using (EnterGate())
        {
            EnsureTermCore(value, nameof(value));
            var info = GetTypeInfoCore(value.Type, nameof(value));
            if (info.Kind is not (IrTypeKind.String or IrTypeKind.Sequence))
            {
                throw new ArgumentException(
                "Length requires a string or sequence value.", nameof(value));
            }

            if (value is IrStringTerm text)
            {
                return Integer(GetStringCore(text.Value).Length);
            }

            return Intern(
                new StructuralKey(IrTermKind.Length, IntegerType.Value,
                    first: value.Id.Value),
                (value, IntegerType),
                static (id, state) => id.IsDefault ? throw new System.ArgumentOutOfRangeException(nameof(id)) : (new IrLengthTerm(id, state.IntegerType, state.value)));
        }
    }

    // Whether any type test term exists in this factory.
    internal bool HasTypeTests
    {
        get
        {
            using (EnterGate())
            {
                return _hasTypeTests;
            }
        }
    }

    public IrTerm TypeTest(IrTerm value, IrTypeId tested, bool exact)
    {
        ArgumentNullGuard.NotNull(value, nameof(value));
        using (EnterGate())
        {
            _hasTypeTests = true;
            EnsureTermCore(value, nameof(value));
            if (GetTypeInfoCore(value.Type, nameof(value)).Kind is not (IrTypeKind.Reference or IrTypeKind.Sequence or IrTypeKind.String) ||
                GetTypeInfoCore(tested, nameof(tested)).Kind is not (IrTypeKind.Reference or IrTypeKind.Sequence or IrTypeKind.String))
            { throw new ArgumentException("A type test reads a reference, array or string against a reference or sequence type.", nameof(value)); }
            if (value is IrNullTerm)
            { return Boolean(false); }
            return Intern(
                new StructuralKey(IrTermKind.TypeTest, BooleanType.Value, first: value.Id.Value, second: tested.Value, third: exact ? 1 : 0),
                (value, tested, exact, BooleanType),
                static (id, state) => id.IsDefault ? throw new System.ArgumentOutOfRangeException(nameof(id))
                    : new IrTypeTestTerm(id, state.BooleanType, state.value, state.tested, state.exact));
        }
    }

    public IrTerm SequenceAccess(IrTerm sequence, IrTerm index)
    {
        ArgumentNullGuard.NotNull(sequence, nameof(sequence));
        ArgumentNullGuard.NotNull(index, nameof(index));

        using (EnterGate())
        {
            var elementType = IrTermServices.ValidateSequenceTerms(
                this,
                sequence,
                index,
                "Sequence access requires a sequence value.",
                "Sequence access requires an integer index.",
                nameof(sequence),
                nameof(index));
            return Intern(
                new StructuralKey(IrTermKind.SequenceAccess, elementType.Value,
                    first: sequence.Id.Value, second: index.Id.Value),
                (elementType, sequence, index),
                static (id, state) => id.IsDefault ? throw new System.ArgumentOutOfRangeException(nameof(id)) : (new IrSequenceAccessTerm(
                    id, state.elementType, state.sequence, state.index)));
        }
    }

    internal void EnsureTerm(IrTerm term, string parameterName)
    {
        ArgumentNullGuard.NotNull(term, parameterName);
        using (EnterGate())
        {
            EnsureTermCore(term, parameterName);
        }
    }

    internal static IrTerm RequireBooleanTerm(
        IrFactory factory,
        IrTerm? term,
        string parameterName,
        string message = "A Boolean IR term is required.")
    {
        message = RepositoryParameterGuard.NotNull(message, nameof(message));
        factory = ArgumentNullGuard.NotNull(factory, nameof(factory));
        term = ArgumentNullGuard.NotNull(term, parameterName);

        factory.EnsureTerm(term, parameterName);
        if (term.Type != factory.BooleanType)
        {
            throw new ArgumentException(message, parameterName);
        }

        return term;
    }

    internal IrTypeId ValidateSequenceTerms(
        IrTerm sequence, IrTerm index, string sequenceMessage, string indexMessage,
        string sequenceParameter, string indexParameter)
    {
        using (EnterGate())
        {
            return IrTermServices.ValidateSequenceTerms(
                this,
                sequence,
                index,
                sequenceMessage,
                indexMessage,
                sequenceParameter,
                indexParameter);
        }
    }

    internal void ValidateCallShape(
        IrMemberInfo member, IrTerm? receiver, ImmutableArray<IrTerm> arguments,
        string parameterName)
    {
        ArgumentNullGuard.NotNull(member, nameof(member));
        if (arguments.IsDefault)
        { throw new ArgumentNullException(nameof(arguments)); }
        using (EnterGate())
        {
            IrTermServices.ValidateCallShape(
                this,
                member,
                receiver,
                arguments,
                parameterName,
                opaque: false);
        }
    }

    internal IrOpaqueTerm RebuildOpaque(IrMemberId member, IrTerm? receiver, ImmutableArray<IrTerm> arguments, IrOpaquePurity purity, OperationId operation)
    {
        RepositoryParameterGuard.ThrowIfInvalid(member.IsDefault, nameof(member));
        RepositoryParameterGuard.RequireInitialized(arguments.IsDefault, nameof(arguments), "Array must be initialized.");
        var normalizedPurity = purity == IrOpaquePurity.Pure ? IrOpaquePurity.Pure : IrOpaquePurity.Impure;
        RepositoryParameterGuard.ThrowIfInvalid(normalizedPurity == IrOpaquePurity.Impure && operation.IsDefault, nameof(operation));
        return Opaque(member, receiver, arguments, normalizedPurity, normalizedPurity == IrOpaquePurity.Pure ? default : operation);
    }

    private IrOpaqueTerm Opaque(IrMemberId member, IrTerm? receiver, ImmutableArray<IrTerm> arguments, IrOpaquePurity purity, OperationId operation)
    {
        RepositoryParameterGuard.ThrowIfInvalid(member.IsDefault, nameof(member));
        // Pure opaque terms use the default operation ID as an intentional sentinel.
        RepositoryParameterGuard.ThrowIfInvalid(purity == IrOpaquePurity.Impure && operation.IsDefault, nameof(operation));
        RepositoryParameterGuard.RequireInitialized(arguments.IsDefault, nameof(arguments), "Array must be initialized.");
        var immutableArguments = arguments;

        using (EnterGate())
        {
            var memberInfo = GetMemberInfoCore(member, nameof(member));
            IrTermServices.ValidateCallShape(
                this,
                memberInfo,
                receiver,
                immutableArguments,
                nameof(arguments),
                opaque: true);
            if (purity != IrOpaquePurity.Pure)
            {
                GetOperationInfoCore(operation, nameof(operation));
                _unshared++;
            }
            var childIds = ImmutableArray.Create(receiver?.Id.Value ?? -1).AddRange(
                immutableArguments.Select(static (IrTerm /* SPINT001: all values valid - call-shape validation rejects null arguments before interning */ argument) => argument.Id.Value));

            return Intern(new StructuralKey(
                    IrTermKind.Opaque, memberInfo.ReturnType.Value, member.Value,
                    IrOperatorCatalog.GetPurityKey(purity),
                    operation.IsDefault ? -1 : operation.Value,
                    children: childIds),
                (memberInfo.ReturnType, member, receiver, immutableArguments, purity, operation),
                static (id, state) => id.IsDefault ? throw new System.ArgumentOutOfRangeException(nameof(id)) : (new IrOpaqueTerm(
                    id, state.ReturnType, state.member, state.receiver,
                    state.immutableArguments, state.purity, state.operation)));
        }
    }

    private static void ValidateName(string? value, string parameterName)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ArgumentException("A non-empty name is required.", parameterName);
        }
    }

    private IrStringId InternStringCore(string value)
    {
        if (_stringIds.TryGetValue(value, out var existing))
        {
            return existing;
        }

        var id = new IrStringId(_scope, _strings.Count);
        _stringIds.Add(value, id);
        _strings.Add(value);
        return id;
    }

    private string GetStringCore(IrStringId id)
    {
        RepositoryParameterGuard.ThrowIfInvalid(id.IsDefault, nameof(id));
        return GetScoped(id.Scope, id.Value, _strings, nameof(id));
    }

    private IrIdentityId CreateIdentityCore()
    {
        return new(_scope, _identityCount++);
    }

    private IrTypeId CreateBuiltInType(string name, IrTypeShape shape)
    {
        return GetOrCreateTypeCore(CreateIdentityCore(), name, shape, null);
    }

    private IrTypeId GetOrCreateTypeCore(IrIdentityId identity, string name, IrTypeShape shape, IrTypeId? elementType)
    {
        RepositoryParameterGuard.ThrowIfInvalid(identity.IsDefault, nameof(identity));
        var key = (shape.Kind, identity.IsDefault ? -1 : identity.Value, elementType?.Value ?? -1,
            0, shape.Kind == IrTypeKind.Integer);
        if (_typeIds.TryGetValue(key, out var existing))
        {
            return existing;
        }

        return CreateTypeCore(key, name, shape, elementType);
    }

    private IrTypeId CreateTypeCore(
        (IrTypeKind Kind, int Identity, int ElementType, int Width, bool Signed) key,
        string name,
        IrTypeShape shape,
        IrTypeId? elementType)
    {
        var nameId = InternStringCore(name);
        var id = new IrTypeId(_scope, _types.Count);
        _typeIds.Add(key, id);
        _types.Add(new IrTypeInfo(id, nameId, shape, elementType, key.Width, key.Signed));
        return id;
    }

    private IrTypeInfo GetTypeInfoCore(IrTypeId id, string parameterName)
    {
        RepositoryParameterGuard.ThrowIfInvalid(id.IsDefault, nameof(id));
        return GetScoped(id.Scope, id.Value, _types, parameterName);
    }

    private void RequireNullableTypeCore(IrTypeId type, string parameterName)
    {
        if (!IrOperatorCatalog.IsNullable(GetTypeInfoCore(type, parameterName).Kind))
        {
            throw new ArgumentException(
                "Null requires a string, reference, or sequence type.", parameterName);
        }
    }

    private IrNullTerm NullCore(IrTypeId type)
    {
        RepositoryParameterGuard.ThrowIfInvalid(type.IsDefault, nameof(type));
        return Intern(
            new StructuralKey(IrTermKind.Null, type.Value),
            type,
            static (id, state) => id.IsDefault ? throw new System.ArgumentOutOfRangeException(nameof(id)) : state.IsDefault ? throw new System.ArgumentOutOfRangeException(nameof(state)) : (new IrNullTerm(id, state)));
    }

    private IrVariableInfo GetVariableInfoCore(IrVarId id, string name)
    {
        RepositoryParameterGuard.ThrowIfInvalid(id.IsDefault, nameof(id));
        return GetScoped(id.Scope, id.Value, _variables, name);
    }

    private IrMemberInfo GetMemberInfoCore(IrMemberId id, string parameterName)
    {
        RepositoryParameterGuard.ThrowIfInvalid(id.IsDefault, nameof(id));
        return GetScoped(id.Scope, id.Value, _members, parameterName);
    }

    private IrOperationInfo GetOperationInfoCore(OperationId id, string parameterName)
    {
        RepositoryParameterGuard.ThrowIfInvalid(id.IsDefault, nameof(id));
        return GetScoped(id.Scope, id.Value, _operations, parameterName);
    }

    private void EnsureTermCore(IrTerm term, string parameterName)
    {
        if (term.Id.Scope != _scope ||
            term.Id.Value < 0 ||
            term.Id.Value >= _terms.Count ||
            !ReferenceEquals(_terms[term.Id.Value], term))
        {
            throw new ArgumentException("The term belongs to a different IR factory.", parameterName);
        }
    }

    private void EnsureScope(long scope, string parameterName)
    {
        if (scope != _scope)
        {
            throw new ArgumentException("The identifier belongs to a different IR factory.", parameterName);
        }
    }

    private T Intern<TState, T>(
        StructuralKey key,
        TState state,
        Func<IrId, TState, T> create)
        where T : IrTerm
    {
        if (_termIds.TryGetValue(key, out var existing))
        {
            return existing as T ??
                throw new InvalidOperationException("Interned term has an unexpected type.");
        }

        var id = new IrId(_scope, _terms.Count);
        var term = create(id, state);
        _termIds.Add(key, term);
        _terms.Add(term);
        return term;
    }

    private T GetScoped<T>(long scope, int value, List<T> items, string parameterName)
    {
        EnsureScope(scope, parameterName);
        return items[ArgumentNullGuard.RequireIndex(
            value,
            items.Count,
            parameterName)];
    }

    private abstract class ExternalIdentityBucket;

    private sealed class ExternalIdentityBucket<T>(ImmutableList<ExternalIdentityEntry<T>> entries) : ExternalIdentityBucket where T : notnull
    {
        public ImmutableList<ExternalIdentityEntry<T>> Entries { get; } = ArgumentNullGuard.NotNull(entries, nameof(entries));
    }

    private sealed class ExternalIdentityEntry<T>(T value, IrIdentityId id) where T : notnull
    {
        public T Value
        {
            get;
        } = ArgumentNullGuard.NotNull(value, nameof(value));

        public IrIdentityId Id
        {
            get;
        } = (id.IsDefault ? throw new System.ArgumentOutOfRangeException(nameof(id)) : id);
    }

    // Dictionary-owned comparers keep all key equality and hashing on the
    // same typed path. These private keys never cross an object boundary.
    private readonly struct ExternalIdentityBucketKey(
        Type identityType, object comparer, int valueHashCode)
    {
        internal Type IdentityType { get; } = (identityType ?? throw new System.ArgumentNullException(nameof(identityType)));
        internal object Comparer { get; } = (comparer ?? throw new System.ArgumentNullException(nameof(comparer)));
        internal int ValueHashCode { get; } = valueHashCode;
    }

    private sealed class ExternalIdentityBucketKeyComparer : IEqualityComparer<ExternalIdentityBucketKey>
    {
        internal static ExternalIdentityBucketKeyComparer Instance { get; } = new();

        public bool Equals(ExternalIdentityBucketKey left, ExternalIdentityBucketKey right)
        {
            return ReferenceEquals(left.IdentityType, right.IdentityType) &&
                ReferenceEquals(left.Comparer, right.Comparer) &&
                left.ValueHashCode == right.ValueHashCode;
        }

        public int GetHashCode(ExternalIdentityBucketKey key /* SPINT001: all values valid - all key fields, including null defaults, support identity hashing */)
        {
            unchecked
            {
                var hash = System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(key.IdentityType);
                hash = hash * 397 ^ System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(key.Comparer);
                return hash * 397 ^ key.ValueHashCode;
            }
        }
    }

    private readonly struct StructuralKey(
        IrTermKind kind, int type, int first = 0, int second = 0, int third = 0,
        long number = 0, ImmutableArray<int> /* SPINT001: all values valid - default is normalized to an empty child list */ children = default)
    {
        internal (IrTermKind Kind, int Type, int First, int Second, int Third, long Number) Prefix { get; } =
            (kind, type, first, second, third, number);
        internal ImmutableArray<int> Children { get; } = children.IsDefault ? [] : children;
    }

    private sealed class StructuralKeyComparer : IEqualityComparer<StructuralKey>
    {
        internal static StructuralKeyComparer Instance { get; } = new();

        public bool Equals(StructuralKey left, StructuralKey right)
        {
            return left.Prefix.Equals(right.Prefix) &&
                IntSequenceComparer.Instance.Equals(left.Children, right.Children);
        }

        public int GetHashCode(StructuralKey key)
        {
            RepositoryParameterGuard.RequireInitialized(key.Children.IsDefault, nameof(key), "Value must be initialized.");

            // Preserve the original seven-element tuple hash: the sequence
            // comparer returns exactly the hash of the former sequence key.
            return (key.Prefix.Kind, key.Prefix.Type, key.Prefix.First,
                key.Prefix.Second, key.Prefix.Third, key.Prefix.Number,
                IntSequenceComparer.Instance.GetHashCode(key.Children)).GetHashCode();
        }
    }

    private sealed class IntSequenceComparer : IEqualityComparer<ImmutableArray<int>>
    {
        internal static IntSequenceComparer Instance { get; } = new();

        public bool Equals(ImmutableArray<int> left, ImmutableArray<int> right)
        {
            if (left.Length != right.Length)
            {
                return false;
            }

            for (var index = 0; index < left.Length; index++)
            {
                if (left[index] != right[index])
                {
                    return false;
                }
            }

            return true;
        }

        public int GetHashCode(ImmutableArray<int> values)
        {
            RepositoryParameterGuard.RequireInitialized(values.IsDefault, nameof(values), "Values must be initialized.");

            unchecked
            {
                var hash = 0;
                foreach (var value in values)
                {
                    hash = hash * 397 ^ value;
                }

                return hash;
            }
        }
    }
}

// Made only by IrFactory.Mark, from its own counts.
#pragma warning disable SPINT001
internal readonly record struct IrFactoryMark(int Variables, int Operations, int Terms, long Evaluations, long Unshared);
#pragma warning restore SPINT001
