namespace SharpProof.Frontend;

internal sealed partial class TotalLoweringContext
{
    internal int FirstVariable { get; private set; }

    internal CalleeKey? ReuseKey()
    {
        if (UncheckedTypeInitialization || AdmitsStorageInitializer || CaptureOwner != null || CaptureCallFrames || CaptureShadowCallAncestry || _sharedReferences is { Count: > 0 } ||
            !SourceCallPreconditions.IsEmpty || !MetadataCallPreconditions.IsEmpty || !ExportedCallPreconditions.IsEmpty ||
            _arrayReceivers is { Count: > 0 } || _defaultComparers is { Count: > 0 } || _entryNullableDefaultComparers is { Count: > 0 } ||
            HasCollectionOriginSpecialization())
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
        if (_runtimeTypeArguments is { Count: > 0 })
        { specialized = specialized.AddRange(_runtimeTypeArguments.SelectMany(static pair => new[] { pair.Key, pair.Value })); }
        return new(Target, flags, types.ToImmutable(), specialized);
    }

    internal ImmutableArray<IrVarId> BindingVariables()
    {
        var variables = ImmutableArray.CreateBuilder<IrVarId>((Parameters.Length + 1) * 3 + 1);
        foreach (var parameter in Parameters)
        { AddBindingVariables(variables, parameter.Input); }
        if (Receiver is { } receiver)
        { AddBindingVariables(variables, receiver); }
        if (Result is { } result)
        { variables.Add(result); }
        return variables.ToImmutable();
    }

    // Entry, current, and pre-state variables of one input binding, in
    // binding order; parameters contribute their input binding.
    private static void AddBindingVariables(ImmutableArray<IrVarId>.Builder variables, TotalInputBinding binding)
    {
        variables.Add(binding.Entry);
        variables.Add(binding.Current);
        variables.Add(binding.PreState);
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
