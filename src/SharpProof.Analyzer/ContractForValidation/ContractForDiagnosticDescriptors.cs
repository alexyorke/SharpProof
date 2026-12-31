namespace SharpProof.Analyzer;

internal static class ContractForDiagnosticDescriptors
{
    private static DiagnosticDescriptor Create(string id, string? descriptionResource = null)
    {
        return GeneratedDiagnosticDescriptors.Create(
            id,
            "SharpProof.ContractFor.Usage",
            DiagnosticSeverity.Error,
            descriptionResource: descriptionResource);
    }

    internal static readonly DiagnosticDescriptor InvalidTarget = Create(
        "SPCF0001", AnalyzerResources.SPCF_DefaultDescription);

    internal static readonly DiagnosticDescriptor DuplicateCompanion = Create(
        "SPCF0002", AnalyzerResources.SPCF_DefaultDescription);

    internal static readonly DiagnosticDescriptor InvalidCompanionType = Create(
        "SPCF0003", AnalyzerResources.SPCF_DefaultDescription);

    internal static readonly DiagnosticDescriptor MissingMember = Create(
        "SPCF0004", AnalyzerResources.SPCF_DefaultDescription);

    internal static readonly DiagnosticDescriptor SignatureMismatch = Create(
        "SPCF0005", AnalyzerResources.SPCF_DefaultDescription);

    internal static readonly DiagnosticDescriptor AmbiguousMember = Create(
        "SPCF0006", AnalyzerResources.SPCF_DefaultDescription);

    internal static readonly DiagnosticDescriptor BodyRequired = Create(
        "SPCF0007", AnalyzerResources.SPCF_DefaultDescription);

    internal static readonly DiagnosticDescriptor InvalidClausePlacement = Create(
        "SPCF0008", AnalyzerResources.SPCF_DefaultDescription);

    internal static readonly DiagnosticDescriptor SelfTarget = Create("SPCF0009");

    internal static readonly DiagnosticDescriptor CyclicRelationship = Create("SPCF0010");

    internal static readonly DiagnosticDescriptor UnsupportedCompanionAttribute = Create("SPCF0011");

    internal static readonly ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics = [
        InvalidTarget,
        DuplicateCompanion,
        InvalidCompanionType,
        MissingMember,
        SignatureMismatch,
        AmbiguousMember,
        BodyRequired,
        InvalidClausePlacement,
        SelfTarget,
        CyclicRelationship,
        UnsupportedCompanionAttribute
    ];
}
