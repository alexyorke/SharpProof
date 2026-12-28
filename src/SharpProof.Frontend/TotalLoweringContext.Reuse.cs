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
        if (UncheckedTypeInitialization || CaptureOwner != null || CaptureCallFrames || CaptureShadowCallAncestry || _sharedReferences is { Count: > 0 } ||
            !SourceCallPreconditions.IsEmpty || !MetadataCallPreconditions.IsEmpty || !ExportedCallPreconditions.IsEmpty ||
            _arrayReceivers is { Count: > 0 } || _defaultComparers is { Count: > 0 } || _entryNullableDefaultComparers is { Count: > 0 } ||
            _exactLists is { Count: > 0 } || _defaultDictionaryOrigins is { Count: > 0 } || _defaultHashSetOrigins is { Count: > 0 })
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
        var specialized = _receiverElements is not { Count: > 0 } ? [] : _receiverElements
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

// What a call chose for the callee's frame. ReuseKey builds every part.
#pragma warning disable SPINT001
internal sealed record CalleeKey(IMethodSymbol Method, int Flags, ImmutableArray<IrTypeId> Types,
    ImmutableArray<ITypeSymbol> Specialized)
{
    public bool Equals(CalleeKey? other)
    {
        return other != null && Flags == other.Flags &&
            SymbolEqualityComparer.IncludeNullability.Equals(Method, other.Method) &&
            Types.SequenceEqual(other.Types) &&
            Enumerable.SequenceEqual<ISymbol>(Specialized, other.Specialized, SymbolEqualityComparer.IncludeNullability);
    }

    public override int GetHashCode()
    { return unchecked(SymbolEqualityComparer.IncludeNullability.GetHashCode(Method) * 397 ^ Flags * 31 ^ Specialized.Length); }
}
#pragma warning restore SPINT001
