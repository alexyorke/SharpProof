using System.Collections.Immutable;
using System.Numerics;
using SharpProof.Ir;

namespace SharpProof.Specs;

internal enum ResourcePrimitiveHCallKind { DivideByZero, Overflow, NullReference, RangeCheck, NewArrayWorker, NewArrayValueFastPortable, NewArrayReferenceFastPortable }

internal sealed record ResourcePrimitiveHCallFrameCheck(int? DirectFramesUpper, string? UnknownReason)
{
    internal string? RequiredRuntimeModel => DirectFramesUpper is null ? null : ResourceTaskFaultCarrierCatalog.PrimitiveHCallFrameModel;
}

internal sealed record ResourceNativeDimensionMessageCheck(ResourceExpression? CumulativeUpper, string? UnknownReason)
{
    internal string? RequiredRuntimeModel => CumulativeUpper is null ? null : ResourceTaskFaultCarrierCatalog.NativeDimensionMessageModel;
}

internal sealed record ResourceNativeOomMessageCheck(ResourceExpression? CumulativeUpper, string? UnknownReason)
{
    internal string? RequiredRuntimeModel => CumulativeUpper is null ? null : ResourceTaskFaultCarrierCatalog.NativeOomMessageModel;
}

internal sealed record ResourceBestOomInstanceCheck(ResourceExpression? CumulativeUpper, string? UnknownReason)
{
    internal string? RequiredRuntimeModel => CumulativeUpper is null ? null : ResourceTaskFaultCarrierCatalog.BestOomInstanceModel;
}
internal sealed record ResourceRawTraceBufferCheck(ResourceExpression? CumulativeUpper, string? UnknownReason)
{
    internal string? RequiredRuntimeModel => CumulativeUpper is null ? null : ResourceTaskFaultCarrierCatalog.RawTraceBufferModel;
}

internal sealed record ResourceResolverTraceBufferCheck(ResourceExpression? CumulativeUpper, string? UnknownReason)
{
    internal string? RequiredRuntimeModel => CumulativeUpper is null ? null : ResourceTaskFaultCarrierCatalog.ResolverTraceBufferModel;
}

internal sealed record ResourceTraceBufferCheck(ResourceExpression? CumulativeUpper, string? UnknownReason)
{
    internal string? RequiredRuntimeModel => CumulativeUpper is null ? null : ResourceTaskFaultCarrierCatalog.TraceBufferModel;
}

internal static class ResourceTaskFaultCarrierCatalog
{
    internal const string Model = "task-join-fixed-fault-carriers-v3";
    internal const string RawTraceBufferModel = "closed-raw-exception-trace-buffers-v1";
    internal const string ResolverTraceBufferModel = "closed-exception-resolver-buffers-v1";
    internal const string TraceBufferModel = "closed-exception-trace-buffer-composition-v1";
    internal const string PrimitiveHCallFrameModel = "coreclr8-direct-primitive-hcall-trace-frames-v2";
    internal const string HCallIdentitySource = "https://github.com/dotnet/runtime/blob/b9a49e4a6d3a444a3685e318c74a7892d01873f7/src/coreclr/vm/fcall.h";
    internal const string HCallMappingSource = "https://github.com/dotnet/runtime/blob/b9a49e4a6d3a444a3685e318c74a7892d01873f7/src/coreclr/vm/ecall.cpp";
    internal const string HCallFrameSource = "https://github.com/dotnet/runtime/blob/b9a49e4a6d3a444a3685e318c74a7892d01873f7/src/coreclr/vm/frames.cpp";
    internal const string PrimitiveHelperSource = "https://github.com/dotnet/runtime/blob/b9a49e4a6d3a444a3685e318c74a7892d01873f7/src/coreclr/vm/jithelpers.cpp";

    internal static ResourcePrimitiveHCallFrameCheck BoundDirectPrimitiveHCallFrames(ResourcePrimitiveHCallKind helper,
        ResourceRuntimeLayoutContext layout, CancellationToken cancellation)
    {
        layout = ArgumentNullGuard.NotNull(layout, nameof(layout));
        cancellation.ThrowIfCancellationRequested();
        if (helper is not (ResourcePrimitiveHCallKind.DivideByZero or ResourcePrimitiveHCallKind.Overflow or
            ResourcePrimitiveHCallKind.NullReference or ResourcePrimitiveHCallKind.RangeCheck or ResourcePrimitiveHCallKind.NewArrayWorker or
            ResourcePrimitiveHCallKind.NewArrayValueFastPortable or ResourcePrimitiveHCallKind.NewArrayReferenceFastPortable))
        { return new(null, "UnsupportedPrimitiveHCallEntry"); }
        var compatible = ResourceRuntimeLayout.Bound(ResourceAllocationShape.Array(ResourceStorageKind.Byte,
            ResourceExpression.Zero), layout, cancellation);
        if (!compatible.Verified)
        { return new(null, compatible.UnknownReason); }
        return new(0, null);
    }
    internal const string NativeDimensionMessageModel = "coreclr8-linux-array-dimension-fault-strings-v1";
    internal const string NativeDimensionMessageSource = "https://github.com/dotnet/runtime/blob/b9a49e4a6d3a444a3685e318c74a7892d01873f7/src/coreclr/vm/clrex.cpp";

    internal static ResourceNativeDimensionMessageCheck BoundNativeDimensionFaultStrings(ResourceExpression materializations,
        string operatingSystem, ResourceRuntimeLayoutContext layout, CancellationToken cancellation)
    {
        materializations = ArgumentNullGuard.NotNull(materializations, nameof(materializations));
        operatingSystem = ArgumentNullGuard.NotNull(operatingSystem, nameof(operatingSystem));
        layout = ArgumentNullGuard.NotNull(layout, nameof(layout));
        cancellation.ThrowIfCancellationRequested();
        var constructor = BoundNativeOomConstructorMessages(materializations, operatingSystem, layout, cancellation);
        if (constructor.CumulativeUpper is not { } initial)
        { return new(null, constructor.UnknownReason); }
        var replacement = ResourceRuntimeLayout.Bound(ResourceAllocationShape.String(ResourceExpression.Literal(42)), layout, cancellation);
        try
        { return new(ResourceExpression.Add(initial, ResourceExpression.Multiply(replacement.Bounds!.Upper, materializations)), null); }
        catch (ResourceExpressionLimitException)
        { return new(null, "NativeDimensionMessageBudgetExceeded"); }
    }

    internal const string NativeOomMessageModel = "coreclr8-linux-native-oom-message-storage-v1";
    internal const string NativeOomMessageSource = "https://github.com/dotnet/runtime/blob/b9a49e4a6d3a444a3685e318c74a7892d01873f7/src/coreclr/vm/comutilnative.cpp";

    internal static ResourceNativeOomMessageCheck BoundNativeOomConstructorMessages(ResourceExpression constructorAttempts,
        string operatingSystem, ResourceRuntimeLayoutContext layout, CancellationToken cancellation)
    {
        constructorAttempts = ArgumentNullGuard.NotNull(constructorAttempts, nameof(constructorAttempts));
        operatingSystem = ArgumentNullGuard.NotNull(operatingSystem, nameof(operatingSystem));
        layout = ArgumentNullGuard.NotNull(layout, nameof(layout));
        cancellation.ThrowIfCancellationRequested();
        if (operatingSystem != "Linux")
        { return new(null, "UnsupportedNativeOomMessagePlatform"); }
        var message = ResourceRuntimeLayout.Bound(ResourceAllocationShape.String(ResourceExpression.Literal(61)), layout, cancellation);
        if (message.Bounds is not { } bytes)
        { return new(null, message.UnknownReason); }
        try
        { return new(ResourceExpression.Multiply(bytes.Upper, constructorAttempts), null); }
        catch (ResourceExpressionLimitException)
        { return new(null, "NativeOomMessageBudgetExceeded"); }
    }

    internal const string BestOomInstanceModel = "coreclr8-best-oom-instance-storage-v1";
    internal const string BestOomInstanceSource = "https://github.com/dotnet/runtime/blob/b9a49e4a6d3a444a3685e318c74a7892d01873f7/src/coreclr/vm/clrex.cpp";

    internal static ResourceBestOomInstanceCheck BoundBestOomInstances(ResourceExpression conversions,
        ResourceRuntimeLayoutContext layout, CancellationToken cancellation)
    {
        conversions = ArgumentNullGuard.NotNull(conversions, nameof(conversions));
        layout = ArgumentNullGuard.NotNull(layout, nameof(layout));
        cancellation.ThrowIfCancellationRequested();
        var instance = ResourceRuntimeLayout.Bound(ResourceAllocationShape.Object(ResourceTaskFaultNotificationCatalog.ExceptionFields),
            layout, cancellation);
        if (instance.Bounds is not { } bytes)
        { return new(null, instance.UnknownReason); }
        try
        { return new(ResourceExpression.Multiply(bytes.Upper, conversions), null); }
        catch (ResourceExpressionLimitException)
        { return new(null, "BestOomInstanceBudgetExceeded"); }
    }
    internal const string FreshSourceTrackerModel = "closed-source-fault-tracker-seed-v1";
    internal const int FreshTrackerResolverCapacityUpper = 30;
    internal const string TrackerEntrySource = "https://github.com/dotnet/runtime/blob/b9a49e4a6d3a444a3685e318c74a7892d01873f7/src/coreclr/vm/exceptionhandling.h";
    internal const string TrackerDispatchSource = "https://github.com/dotnet/runtime/blob/b9a49e4a6d3a444a3685e318c74a7892d01873f7/src/coreclr/vm/exceptionhandling.cpp";
    internal const string RawTraceSource = "https://github.com/dotnet/runtime/blob/b9a49e4a6d3a444a3685e318c74a7892d01873f7/src/coreclr/vm/object.cpp";
    internal const string SaveTraceSource = "https://github.com/dotnet/runtime/blob/b9a49e4a6d3a444a3685e318c74a7892d01873f7/src/coreclr/vm/excep.cpp";

    internal static ResourceTraceBufferCheck BoundTraceBuffers(ResourceExpression appendedFrames,
        ResourceExpression rawCopies, ResourceExpression resolverCopies, ResourceExpression initialResolverCapacity,
        ResourceRuntimeLayoutContext layout, CancellationToken cancellation)
    {
        appendedFrames = ArgumentNullGuard.NotNull(appendedFrames, nameof(appendedFrames));
        rawCopies = ArgumentNullGuard.NotNull(rawCopies, nameof(rawCopies));
        resolverCopies = ArgumentNullGuard.NotNull(resolverCopies, nameof(resolverCopies));
        initialResolverCapacity = ArgumentNullGuard.NotNull(initialResolverCapacity, nameof(initialResolverCapacity));
        layout = ArgumentNullGuard.NotNull(layout, nameof(layout));
        cancellation.ThrowIfCancellationRequested();
        var compatible = ResourceRuntimeLayout.Bound(ResourceAllocationShape.Array(ResourceStorageKind.Reference,
            ResourceExpression.Zero), layout, cancellation);
        if (!compatible.Verified)
        { return new(null, compatible.UnknownReason); }
        try
        {
            var raw = ResourceExpression.Multiply(
                ResourceExpression.Add(ResourceExpression.Multiply(ResourceExpression.Literal(2), appendedFrames), rawCopies),
                ResourceExpression.Add(ResourceExpression.Literal(56), ResourceExpression.Multiply(ResourceExpression.Literal(64), appendedFrames)));
            var resolver = ResourceExpression.Multiply(ResourceExpression.Add(appendedFrames, resolverCopies),
                ResourceExpression.Add(ResourceExpression.Literal(24), ResourceExpression.Multiply(ResourceExpression.Literal(8),
                    ResourceExpression.Max(initialResolverCapacity, ResourceExpression.Multiply(ResourceExpression.Literal(4), appendedFrames)))));
            return new(ResourceExpression.Add(raw, resolver), null);
        }
        catch (ResourceExpressionLimitException)
        { return new(null, "TraceBufferCompositionBudgetExceeded"); }
    }

    internal static ResourceRawTraceBufferCheck BoundRawTraceBuffers(int appendedFrames, int rawCopies,
        ResourceRuntimeLayoutContext layout, CancellationToken cancellation)
    {
        layout = ArgumentNullGuard.NotNull(layout, nameof(layout));
        cancellation.ThrowIfCancellationRequested();
        if (appendedFrames < 0 || rawCopies < 0)
        { return new(null, "InvalidRawTracePrefixBudget"); }
        var compatible = ResourceRuntimeLayout.Bound(ResourceAllocationShape.Array(ResourceStorageKind.Byte,
            ResourceExpression.Zero), layout, cancellation);
        if (!compatible.Verified)
        { return new(null, compatible.UnknownReason); }
        var frames = new BigInteger(appendedFrames);
        var maximumArrayBytes = 56 + 64 * frames;
        var maximumArrays = 2 * frames + rawCopies;
        return new(ResourceExpression.Literal(maximumArrays * maximumArrayBytes), null);
    }
    internal static ResourceResolverTraceBufferCheck BoundResolverTraceBuffers(int appendedFrames, int resolverCopies,
        int initialResolverCapacity, ResourceRuntimeLayoutContext layout, CancellationToken cancellation)
    {
        layout = ArgumentNullGuard.NotNull(layout, nameof(layout));
        cancellation.ThrowIfCancellationRequested();
        if (appendedFrames < 0 || resolverCopies < 0 || initialResolverCapacity < 0)
        { return new(null, "InvalidResolverTracePrefixBudget"); }
        var compatible = ResourceRuntimeLayout.Bound(ResourceAllocationShape.Array(ResourceStorageKind.Reference,
            ResourceExpression.Zero), layout, cancellation);
        if (!compatible.Verified)
        { return new(null, compatible.UnknownReason); }
        var frames = new BigInteger(appendedFrames);
        var maximumElements = BigInteger.Max(initialResolverCapacity, 4 * frames);
        var maximumArrayBytes = 24 + 8 * maximumElements;
        return new(ResourceExpression.Literal((frames + resolverCopies) * maximumArrayBytes), null);
    }

    internal const int MaximumChildFaultRecords = 2;
    internal const int MaximumJoinedDispatches = 16 * MaximumChildFaultRecords;
    internal const string TaskSource = ResourceTaskCatalog.EvidenceSource;
    internal const string HolderSource = "https://github.com/dotnet/runtime/blob/b9a49e4a6d3a444a3685e318c74a7892d01873f7/src/libraries/System.Private.CoreLib/src/System/Threading/Tasks/TaskExceptionHolder.cs";
    internal const string DispatchSource = "https://github.com/dotnet/runtime/blob/b9a49e4a6d3a444a3685e318c74a7892d01873f7/src/libraries/System.Private.CoreLib/src/System/Runtime/ExceptionServices/ExceptionDispatchInfo.cs";
    internal const string StateSource = "https://github.com/dotnet/runtime/blob/b9a49e4a6d3a444a3685e318c74a7892d01873f7/src/coreclr/System.Private.CoreLib/src/System/Exception.CoreCLR.cs";
    internal const string ListSource = "https://github.com/dotnet/runtime/blob/b9a49e4a6d3a444a3685e318c74a7892d01873f7/src/libraries/System.Private.CoreLib/src/System/Collections/Generic/List.cs";

    internal static ImmutableArray<ResourceStorageKind> ContingentFields { get; } =
        [ResourceStorageKind.Reference, ResourceStorageKind.Reference, ResourceStorageKind.Reference,
         ResourceStorageKind.Reference, ResourceStorageKind.Reference, ResourceStorageKind.Word32,
         ResourceStorageKind.Word32, ResourceStorageKind.Reference, ResourceStorageKind.Reference];
    internal static ImmutableArray<ResourceStorageKind> HolderFields { get; } =
        [ResourceStorageKind.Reference, ResourceStorageKind.Reference, ResourceStorageKind.Reference, ResourceStorageKind.Byte];
    internal static ImmutableArray<ResourceStorageKind> DispatchFields { get; } =
        [ResourceStorageKind.Reference, ResourceStorageKind.Reference, ResourceStorageKind.Reference,
         ResourceStorageKind.Reference, ResourceStorageKind.NativeInteger, ResourceStorageKind.Reference];
    internal static ImmutableArray<ResourceStorageKind> ListFields { get; } =
        [ResourceStorageKind.Reference, ResourceStorageKind.Word32, ResourceStorageKind.Word32];
}
