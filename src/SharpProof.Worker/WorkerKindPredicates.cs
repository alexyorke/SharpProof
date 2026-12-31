namespace SharpProof.Worker;

internal static class WorkerKindPredicates
{
    // Any-width Boolean/Integer IR kinds. Deliberately no bit-width gate: this is the
    // general Worker admission set, unlike the SMT-consumption width set in SharpProof.Smt.
    internal static bool IsBooleanOrInteger(IrTypeKind kind)
    { return kind is IrTypeKind.Boolean or IrTypeKind.Integer; }

    // Runtime source: the MSBuild $(TargetFramework) moniker, captured verbatim into the
    // compiler artifact (CompilerCompilationCapture). Admits "net8.0" and "net8.0-<platform>".
    internal static bool IsNet8TargetFramework(string? targetFramework)
    { return targetFramework == "net8.0" || (targetFramework?.StartsWith("net8.0-", StringComparison.Ordinal) ?? false); }

    // Runtime source: Roslyn MetadataReferenceProperties.Kind.ToString() captured into the
    // artifact reference snapshot (CompilerCompilationCapture.CaptureReference).
    internal static bool IsAssemblyReferenceKind(string? kind)
    { return kind == "Assembly"; }

    // The byte metric is the only WorkerResourceMetric whose upper bound is priced through
    // the reviewed runtime layout (WorkerResourceModels.AllocationLayout,
    // "coreclr-8.0.32-x64-source-storage-v1"); every layout-binding gate keys on it alone.
    internal static bool IsAllocatedBytesMetric(WorkerResourceMetric metric)
    { return metric == WorkerResourceMetric.AllocatedBytes; }

    // A claim outcome is decided once it is Proven or Refuted (protocol:
    // WorkerClaimOutcome); Unspecified/Unknown claims carry no bound to project.
    internal static bool IsDecidedOutcome(WorkerClaimOutcome outcome)
    { return outcome is WorkerClaimOutcome.Proven or WorkerClaimOutcome.Refuted; }

    // A reference snapshot binds only through exactly one module snapshot carrying a
    // canonical SHA-256 hex digest (WorkerProtocolJson.IsSha256); the same short-circuit
    // order as the inline formulations it replaces.
    internal static bool HasSingleHashedModule(ImmutableArray<CompilerReferenceModuleSnapshot> modules)
    { return modules is { Length: 1 } && modules[0] is { } module && WorkerProtocolJson.IsSha256(module.Sha256); }
}
