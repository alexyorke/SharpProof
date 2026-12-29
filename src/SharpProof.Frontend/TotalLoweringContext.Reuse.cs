namespace SharpProof.Frontend;

internal sealed partial class TotalLoweringContext
{
    internal int FirstVariable { get; private set; }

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
            ProjectsReferenceAddress, WritesBackReferences, ForgetsReferenceOutputs, CopiesReceiver, AdmitsOutParameters,
            AdmitsReferenceParameters, UsesCallSiteArguments, Receiver != null, Result != null])
        { flags |= (flag ? 1 : 0) << bit++; }
        var types = ImmutableArray.CreateBuilder<IrTypeId>();
        foreach (var variable in BindingVariables())
        { types.Add(Factory.GetVariableInfo(variable).Type); }
        var specialized = _receiverElements is not { Count: > 0 } ? [] : _receiverElements
            .Where(static pair => !SymbolEqualityComparer.IncludeNullability.Equals(pair.Key, pair.Value))
            .SelectMany(static pair => new[] { pair.Key, pair.Value }).ToImmutableArray();
        return new(Target, flags, types.ToImmutable(), specialized);
    }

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
