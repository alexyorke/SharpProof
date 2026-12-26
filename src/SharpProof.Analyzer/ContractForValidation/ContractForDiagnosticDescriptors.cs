namespace SharpProof.Analyzer;

internal static class ContractForDiagnosticDescriptors
{

    internal static readonly DiagnosticDescriptor InvalidTarget = new(
        id: "SPCF0001",
        title: AnalyzerResources.Localizable(nameof(AnalyzerResources.SPCF0001_Title)),
        messageFormat: AnalyzerResources.Localizable(nameof(AnalyzerResources.SPCF0001_MessageFormat)),
        category: "SharpProof.ContractFor.Usage",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: AnalyzerResources.Localizable(nameof(AnalyzerResources.SPCF_DefaultDescription)),
        helpLinkUri: "https://github.com/alexyorke/SharpProof/blob/master/docs/diagnostic-examples.md#spcf0001");

    internal static readonly DiagnosticDescriptor DuplicateCompanion = new(
        id: "SPCF0002",
        title: AnalyzerResources.Localizable(nameof(AnalyzerResources.SPCF0002_Title)),
        messageFormat: AnalyzerResources.Localizable(nameof(AnalyzerResources.SPCF0002_MessageFormat)),
        category: "SharpProof.ContractFor.Usage",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: AnalyzerResources.Localizable(nameof(AnalyzerResources.SPCF_DefaultDescription)),
        helpLinkUri: "https://github.com/alexyorke/SharpProof/blob/master/docs/diagnostic-examples.md#spcf0002");

    internal static readonly DiagnosticDescriptor InvalidCompanionType = new(
        id: "SPCF0003",
        title: AnalyzerResources.Localizable(nameof(AnalyzerResources.SPCF0003_Title)),
        messageFormat: AnalyzerResources.Localizable(nameof(AnalyzerResources.SPCF0003_MessageFormat)),
        category: "SharpProof.ContractFor.Usage",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: AnalyzerResources.Localizable(nameof(AnalyzerResources.SPCF_DefaultDescription)),
        helpLinkUri: "https://github.com/alexyorke/SharpProof/blob/master/docs/diagnostic-examples.md#spcf0003");

    internal static readonly DiagnosticDescriptor MissingMember = new(
        id: "SPCF0004",
        title: AnalyzerResources.Localizable(nameof(AnalyzerResources.SPCF0004_Title)),
        messageFormat: AnalyzerResources.Localizable(nameof(AnalyzerResources.SPCF0004_MessageFormat)),
        category: "SharpProof.ContractFor.Usage",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: AnalyzerResources.Localizable(nameof(AnalyzerResources.SPCF_DefaultDescription)),
        helpLinkUri: "https://github.com/alexyorke/SharpProof/blob/master/docs/diagnostic-examples.md#spcf0004");

    internal static readonly DiagnosticDescriptor SignatureMismatch = new(
        id: "SPCF0005",
        title: AnalyzerResources.Localizable(nameof(AnalyzerResources.SPCF0005_Title)),
        messageFormat: AnalyzerResources.Localizable(nameof(AnalyzerResources.SPCF0005_MessageFormat)),
        category: "SharpProof.ContractFor.Usage",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: AnalyzerResources.Localizable(nameof(AnalyzerResources.SPCF_DefaultDescription)),
        helpLinkUri: "https://github.com/alexyorke/SharpProof/blob/master/docs/diagnostic-examples.md#spcf0005");

    internal static readonly DiagnosticDescriptor AmbiguousMember = new(
        id: "SPCF0006",
        title: AnalyzerResources.Localizable(nameof(AnalyzerResources.SPCF0006_Title)),
        messageFormat: AnalyzerResources.Localizable(nameof(AnalyzerResources.SPCF0006_MessageFormat)),
        category: "SharpProof.ContractFor.Usage",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: AnalyzerResources.Localizable(nameof(AnalyzerResources.SPCF_DefaultDescription)),
        helpLinkUri: "https://github.com/alexyorke/SharpProof/blob/master/docs/diagnostic-examples.md#spcf0006");

    internal static readonly DiagnosticDescriptor BodyRequired = new(
        id: "SPCF0007",
        title: AnalyzerResources.Localizable(nameof(AnalyzerResources.SPCF0007_Title)),
        messageFormat: AnalyzerResources.Localizable(nameof(AnalyzerResources.SPCF0007_MessageFormat)),
        category: "SharpProof.ContractFor.Usage",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: AnalyzerResources.Localizable(nameof(AnalyzerResources.SPCF_DefaultDescription)),
        helpLinkUri: "https://github.com/alexyorke/SharpProof/blob/master/docs/diagnostic-examples.md#spcf0007");

    internal static readonly DiagnosticDescriptor InvalidClausePlacement = new(
        id: "SPCF0008",
        title: AnalyzerResources.Localizable(nameof(AnalyzerResources.SPCF0008_Title)),
        messageFormat: AnalyzerResources.Localizable(nameof(AnalyzerResources.SPCF0008_MessageFormat)),
        category: "SharpProof.ContractFor.Usage",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: AnalyzerResources.Localizable(nameof(AnalyzerResources.SPCF_DefaultDescription)),
        helpLinkUri: "https://github.com/alexyorke/SharpProof/blob/master/docs/diagnostic-examples.md#spcf0008");

    internal static readonly DiagnosticDescriptor SelfTarget = new(
        id: "SPCF0009",
        title: AnalyzerResources.Localizable(nameof(AnalyzerResources.SPCF0009_Title)),
        messageFormat: AnalyzerResources.Localizable(nameof(AnalyzerResources.SPCF0009_MessageFormat)),
        category: "SharpProof.ContractFor.Usage",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: AnalyzerResources.Localizable(nameof(AnalyzerResources.SPCF0009_Description)),
        helpLinkUri: "https://github.com/alexyorke/SharpProof/blob/master/docs/diagnostic-examples.md#spcf0009");

    internal static readonly DiagnosticDescriptor CyclicRelationship = new(
        id: "SPCF0010",
        title: AnalyzerResources.Localizable(nameof(AnalyzerResources.SPCF0010_Title)),
        messageFormat: AnalyzerResources.Localizable(nameof(AnalyzerResources.SPCF0010_MessageFormat)),
        category: "SharpProof.ContractFor.Usage",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: AnalyzerResources.Localizable(nameof(AnalyzerResources.SPCF0010_Description)),
        helpLinkUri: "https://github.com/alexyorke/SharpProof/blob/master/docs/diagnostic-examples.md#spcf0010");

    internal static readonly DiagnosticDescriptor UnsupportedCompanionAttribute = new(
        id: "SPCF0011",
        title: AnalyzerResources.Localizable(nameof(AnalyzerResources.SPCF0011_Title)),
        messageFormat: AnalyzerResources.Localizable(nameof(AnalyzerResources.SPCF0011_MessageFormat)),
        category: "SharpProof.ContractFor.Usage",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: AnalyzerResources.Localizable(nameof(AnalyzerResources.SPCF0011_Description)),
        helpLinkUri: "https://github.com/alexyorke/SharpProof/blob/master/docs/diagnostic-examples.md#spcf0011");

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
