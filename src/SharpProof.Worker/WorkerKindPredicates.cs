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
}
