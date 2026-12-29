namespace SharpProof.Worker;

internal sealed record NativeTaskSchedulerExceptionInstanceCheck(ResourceExpression? InstanceUpper, string? UnknownReason)
{
    internal string? RequiredRuntimeModel => InstanceUpper is null ? null : NativeTaskFaultCarrierStorageVerifier.SchedulerExceptionInstanceModel;
}

internal sealed record NativeTaskContextDispatchInstanceCheck(ResourceExpression? InstanceUpper, string? UnknownReason)
{
    internal string? RequiredRuntimeModel => InstanceUpper is null ? null : NativeTaskFaultCarrierStorageVerifier.ContextDispatchInstanceModel;
}

internal sealed record NativeTaskFaultCarrierCheck(ResourceExpression? BookkeepingUpper, string? UnknownReason)
{
    internal string? RequiredRuntimeModel => BookkeepingUpper is null ? null : ResourceTaskFaultCarrierCatalog.Model;
    internal ResourceExpression? ContextDispatchInstanceUpper { get; init; }
    internal string? RequiredContextDispatchInstanceModel => ContextDispatchInstanceUpper is null ? null : NativeTaskFaultCarrierStorageVerifier.ContextDispatchInstanceModel;
    internal int? TaskTraceCaptureCountUpper { get; init; }
    internal int? TaskNonEmptyTraceCaptureCountUpper { get; init; }
    internal int? TaskTraceRestoreCountUpper { get; init; }
    internal int? ContextTraceCaptureCountUpper { get; init; }
    internal int? ContextTraceRestoreCountUpper { get; init; }
    internal int? TaskDispatchArrayCopiesUpper => TaskNonEmptyTraceCaptureCountUpper is { } captures && TaskTraceRestoreCountUpper is { } restores
        ? 2 * (captures + restores) : null;
    internal string? RequiredTraceCopyModel => TaskDispatchArrayCopiesUpper is null ? null : NativeTaskFaultCarrierStorageVerifier.TraceCopyModel;
    internal int? CombinedDispatchArrayCopiesUpper => TaskDispatchArrayCopiesUpper is { } taskCopies &&
        ContextTraceCaptureCountUpper is { } captures && ContextTraceRestoreCountUpper is { } restores
        ? taskCopies + 2 * (captures + restores) : null;
    internal string? RequiredCombinedTraceCopyModel => CombinedDispatchArrayCopiesUpper is null ? null : NativeTaskFaultCarrierStorageVerifier.CombinedTraceCopyModel;
}

internal static class NativeTaskFaultCarrierStorageVerifier
{
    internal const string ContextDispatchInstanceModel = "task-join-context-dispatch-instances-v1";
    internal const string ContextDispatchSource = "https://github.com/dotnet/runtime/blob/b9a49e4a6d3a444a3685e318c74a7892d01873f7/src/libraries/System.Private.CoreLib/src/System/Threading/ExecutionContext.cs";

    internal static NativeTaskContextDispatchInstanceCheck CheckContextDispatchInstances(CompilerForkJoinProjection projection,
        CompilerTotalEntryPreparation root, ResourceRuntimeLayoutContext layout, CancellationToken cancellation)
    {
        var carriers = Check(projection, root, layout, cancellation);
        return new(carriers.ContextDispatchInstanceUpper, carriers.UnknownReason);
    }

    internal const string SchedulerExceptionInstanceModel = "task-join-scheduler-exception-instances-v1";
    internal const string SchedulerExceptionSource = "https://github.com/dotnet/runtime/blob/b9a49e4a6d3a444a3685e318c74a7892d01873f7/src/libraries/System.Private.CoreLib/src/System/Threading/Tasks/TaskSchedulerException.cs";

    internal static NativeTaskSchedulerExceptionInstanceCheck CheckSchedulerExceptionInstances(CompilerForkJoinProjection projection,
        CompilerTotalEntryPreparation root, ResourceRuntimeLayoutContext layout, CancellationToken cancellation)
    {
        projection = ArgumentNullGuard.NotNull(projection, nameof(projection));
        root = ArgumentNullGuard.NotNull(root, nameof(root));
        layout = ArgumentNullGuard.NotNull(layout, nameof(layout));
        cancellation.ThrowIfCancellationRequested();
        var source = NativeForkJoinSourceCostVerifier.Check(projection, root, cancellation);
        if (!source.HasSourceCosts)
        { return new(null, source.UnknownReason); }
        var instance = ResourceRuntimeLayout.Bound(ResourceAllocationShape.Object(ResourceTaskFaultNotificationCatalog.ExceptionFields),
            layout, cancellation);
        if (instance.Bounds is not { } bytes)
        { return new(null, instance.UnknownReason); }
        return new(ResourceExpression.Multiply(bytes.Upper, ResourceExpression.Literal(projection.Children.Length)), null);
    }

    internal const string TraceCopyModel = "task-join-task-dispatch-copy-counts-v2";
    internal const string CombinedTraceCopyModel = "task-join-context-dispatch-copy-counts-v2";
    internal static NativeTaskFaultCarrierCheck Check(CompilerForkJoinProjection projection, CompilerTotalEntryPreparation root,
        ResourceRuntimeLayoutContext layout, CancellationToken cancellation)
    {
        projection = ArgumentNullGuard.NotNull(projection, nameof(projection));
        root = ArgumentNullGuard.NotNull(root, nameof(root));
        layout = ArgumentNullGuard.NotNull(layout, nameof(layout));
        cancellation.ThrowIfCancellationRequested();
        var source = NativeForkJoinSourceCostVerifier.Check(projection, root, cancellation);
        if (!source.HasSourceCosts)
        { return new(null, source.UnknownReason); }
        var compatible = ResourceRuntimeLayout.Bound(ResourceAllocationShape.Array(ResourceStorageKind.Byte,
            ResourceExpression.Zero), layout, cancellation);
        if (!compatible.Verified)
        { return new(null, compatible.UnknownReason); }

        var count = projection.Children.Length;
        var contingent = ObjectBytes(ResourceTaskFaultCarrierCatalog.ContingentFields);
        var holder = ObjectBytes(ResourceTaskFaultCarrierCatalog.HolderFields);
        var dispatch = ObjectBytes(ResourceTaskFaultCarrierCatalog.DispatchFields);
        var fixedRecord = ResourceExpression.Add(contingent, ResourceExpression.Add(holder, dispatch));
        var faultsPerChild = ResourceTaskFaultCarrierCatalog.MaximumChildFaultRecords;
        var leafRecord = ResourceExpression.Add(fixedRecord, ListBytes(faultsPerChild));
        var leaf = ResourceExpression.Multiply(leafRecord, ResourceExpression.Literal(faultsPerChild));
        var total = ResourceExpression.Multiply(leaf, ResourceExpression.Literal(count));
        var joinList = ListBytes(count * faultsPerChild);
        total = ResourceExpression.Add(total, ResourceExpression.Add(fixedRecord, joinList));
        total = ResourceExpression.Add(total, ResourceExpression.Multiply(joinList, ResourceExpression.Literal(count)));
        if (projection.ConfiguredAwait)
        { total = ResourceExpression.Add(total, ResourceExpression.Add(fixedRecord, ListBytes(1))); }
        var contextCaptures = count + (projection.ConfiguredAwait ? 1 : 0);
        var contextInstances = ResourceExpression.Multiply(dispatch, ResourceExpression.Literal(contextCaptures));
        total = ResourceExpression.Add(total, contextInstances);
        return new(total, null)
        {
            ContextDispatchInstanceUpper = contextInstances,
            TaskTraceCaptureCountUpper = count * faultsPerChild + (projection.ConfiguredAwait ? 1 : 0),
            TaskNonEmptyTraceCaptureCountUpper = count + (projection.ConfiguredAwait ? 1 : 0),
            TaskTraceRestoreCountUpper = projection.ConfiguredAwait ? 1 : 0,
            ContextTraceCaptureCountUpper = contextCaptures,
            ContextTraceRestoreCountUpper = contextCaptures
        };

        ResourceExpression ObjectBytes(ImmutableArray<ResourceStorageKind> fields)
        {
            RepositoryParameterGuard.RequireInitialized(fields.IsDefault, nameof(fields), "Fields must be initialized.");
            return ResourceRuntimeLayout.Bound(ResourceAllocationShape.Object(fields), layout, cancellation).Bounds!.Upper;
        }

        ResourceExpression ListBytes(int maximumCount)
        {
            var bytes = ObjectBytes(ResourceTaskFaultCarrierCatalog.ListFields);
            for (var capacity = 1; ; capacity *= 2)
            {
                cancellation.ThrowIfCancellationRequested();
                var array = ResourceRuntimeLayout.Bound(ResourceAllocationShape.Array(ResourceStorageKind.Reference,
                    ResourceExpression.Literal(capacity)), layout, cancellation).Bounds!.Upper;
                bytes = ResourceExpression.Add(bytes, array);
                if (capacity >= maximumCount && capacity >= 4)
                { return bytes; }
            }
        }
    }
}
