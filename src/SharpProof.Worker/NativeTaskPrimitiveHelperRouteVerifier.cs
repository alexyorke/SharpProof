namespace SharpProof.Worker;

internal enum NativeTaskPrimitiveHelperAlternative
{
    NewArrayDirect, NewArrayValueDynamic, ReadyToRunNewArray,
    OverflowThrow, DivideByZeroThrow, NullReferenceThrow, RangeCheckThrow, JitOrHardwareFault
}

internal sealed record NativeTaskPrimitiveHelperRouteCheck(string? UnknownReason)
{
    internal ImmutableArray<NativeTaskPrimitiveHelperAlternative> UnprovedAlternatives { get; init; } = [];
}

internal static class NativeTaskPrimitiveHelperRouteVerifier
{
    internal static NativeTaskPrimitiveHelperRouteCheck Check(CompilerForkJoinProjection projection,
        CompilerTotalEntryPreparation root, ResourceRuntimeLayoutContext layout, CancellationToken cancellation)
    {
        projection = ArgumentNullGuard.NotNull(projection, nameof(projection));
        root = ArgumentNullGuard.NotNull(root, nameof(root));
        layout = ArgumentNullGuard.NotNull(layout, nameof(layout));
        cancellation.ThrowIfCancellationRequested();
        var emitted = NativeTaskEmittedFaultSiteVerifier.Check(projection, root, layout, cancellation);
        if (emitted.Sites is not { } sites)
        { return new(emitted.UnknownReason); }
        var alternatives = new HashSet<NativeTaskPrimitiveHelperAlternative>();
        foreach (var site in sites)
        {
            cancellation.ThrowIfCancellationRequested();
            if ((site.Faults & CompilerTaskPrimitiveFaultKind.NewArray) != 0)
            {
                alternatives.Add(NativeTaskPrimitiveHelperAlternative.NewArrayDirect);
                alternatives.Add(NativeTaskPrimitiveHelperAlternative.NewArrayValueDynamic);
                alternatives.Add(NativeTaskPrimitiveHelperAlternative.ReadyToRunNewArray);
            }
            if ((site.Faults & CompilerTaskPrimitiveFaultKind.Overflow) != 0)
            { alternatives.Add(NativeTaskPrimitiveHelperAlternative.OverflowThrow); }
            if ((site.Faults & CompilerTaskPrimitiveFaultKind.DivideByZero) != 0)
            { alternatives.Add(NativeTaskPrimitiveHelperAlternative.DivideByZeroThrow); }
            if ((site.Faults & CompilerTaskPrimitiveFaultKind.NullReference) != 0)
            { alternatives.Add(NativeTaskPrimitiveHelperAlternative.NullReferenceThrow); }
            if ((site.Faults & CompilerTaskPrimitiveFaultKind.RangeCheck) != 0)
            { alternatives.Add(NativeTaskPrimitiveHelperAlternative.RangeCheckThrow); }
            if ((site.Faults & ~CompilerTaskPrimitiveFaultKind.NewArray) != 0)
            {
                alternatives.Add(NativeTaskPrimitiveHelperAlternative.JitOrHardwareFault);
            }
        }
        var reason = alternatives.Contains(NativeTaskPrimitiveHelperAlternative.NewArrayValueDynamic)
            ? "TaskPrimitiveHelperDynamicArrayRouteUnproved" : alternatives.Count > 0
                ? "TaskPrimitiveHelperOpcodeRouteUnproved" : "TaskRuntimeFaultFrameCompositionUnproved";
        return new(reason) { UnprovedAlternatives = [.. alternatives.OrderBy(static alternative => alternative)] };
    }
}
