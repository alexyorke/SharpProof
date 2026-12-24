namespace SharpProof.Frontend;

internal sealed partial class TotalLoweringContext
{
    // How many variables the factory held when this frame was made. A later
    // one belongs to this frame or to the translation of its body.
    internal int FirstVariable { get; private set; }

    // What a call set on this frame before the callee is lowered, so that two
    // frames with equal keys lower to the same program up to their own
    // variables. Null for a frame that carries the caller's variables, facts
    // or clauses: its translation is its own.
    internal CalleeKey? ReuseKey()
    {
        if (CaptureOwner != null || CaptureCallFrames || CaptureShadowCallAncestry || _sharedReferences.Count != 0 ||
            !SourceCallPreconditions.IsEmpty || !MetadataCallPreconditions.IsEmpty || !ExportedCallPreconditions.IsEmpty ||
            _arrayReceivers.Count != 0 || _defaultComparers.Count != 0 || _entryNullableDefaultComparers.Count != 0 ||
            _exactLists.Count != 0 || _defaultDictionaryOrigins.Count != 0 || _defaultHashSetOrigins.Count != 0)
        { return null; }
        var flags = 0;
        var bit = 0;
        foreach (var flag in (ReadOnlySpan<bool>)[AwaitsAsync, DetachesAsync, BindsOpaqueAsyncCall, CopiesReferenceResult,
            WritesBackReferences, ForgetsReferenceOutputs, CopiesReceiver, AdmitsOutParameters, AdmitsReferenceParameters,
            UsesCallSiteArguments, Receiver != null, Result != null])
        { flags |= (flag ? 1 : 0) << bit++; }
        var types = ImmutableArray.CreateBuilder<IrTypeId>();
        foreach (var variable in BindingVariables())
        { types.Add(Factory.GetVariableInfo(variable).Type); }
        // A generic callee can specialize a type its signature never names.
        var specialized = _receiverElements.Count == 0 ? [] : _receiverElements
            .Where(static pair => !SymbolEqualityComparer.IncludeNullability.Equals(pair.Key, pair.Value))
            .SelectMany(static pair => new[] { pair.Key, pair.Value }).ToImmutableArray();
        return new(Target, flags, types.ToImmutable(), specialized);
    }

    // The variables a call binds: each parameter's, the receiver's and the result.
    internal ImmutableArray<IrVarId> BindingVariables()
    {
        var variables = ImmutableArray.CreateBuilder<IrVarId>((Parameters.Length + 1) * 3 + 1);
        foreach (var parameter in Parameters)
        {
            variables.Add(parameter.Entry);
            variables.Add(parameter.Current);
            variables.Add(parameter.PreState);
        }
        if (Receiver is { } receiver)
        {
            variables.Add(receiver.Entry);
            variables.Add(receiver.Current);
            variables.Add(receiver.PreState);
        }
        if (Result is { } result)
        { variables.Add(result); }
        return variables.ToImmutable();
    }
}

internal sealed class CalleeKey(IMethodSymbol method /* SPINT001: all values valid - the frame supplies its own target */, int flags,
    ImmutableArray<IrTypeId> types /* SPINT001: all values valid - built by ReuseKey */,
    ImmutableArray<ITypeSymbol> specialized /* SPINT001: all values valid - built by ReuseKey */)
    : IEquatable<CalleeKey>
{
    private readonly IMethodSymbol _method = method;
    private readonly int _flags = flags;
    private readonly ImmutableArray<IrTypeId> _types = types;
    private readonly ImmutableArray<ITypeSymbol> _specialized = specialized;

    public bool Equals(CalleeKey? other)
    {
        return other != null && _flags == other._flags &&
            SymbolEqualityComparer.IncludeNullability.Equals(_method, other._method) &&
            _types.SequenceEqual(other._types) &&
            Enumerable.SequenceEqual<ISymbol>(_specialized, other._specialized, SymbolEqualityComparer.IncludeNullability);
    }

    public override bool Equals(object? obj)
    { return Equals(obj as CalleeKey); }

    public override int GetHashCode()
    { return unchecked(SymbolEqualityComparer.IncludeNullability.GetHashCode(_method) * 397 ^ _flags * 31 ^ _specialized.Length); }
}
