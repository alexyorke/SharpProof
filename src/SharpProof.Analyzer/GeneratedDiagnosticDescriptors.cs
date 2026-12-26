namespace SharpProof.Analyzer;

internal static class GeneratedDiagnosticDescriptors
{
    internal static readonly DiagnosticDescriptor ResourceBoundsRule = new(
        "SP0060",
        AnalyzerResources.Localizable(nameof(AnalyzerResources.SP0060_Title)),
        AnalyzerResources.Localizable(nameof(AnalyzerResources.SP0060_MessageFormat)),
        "Resources",
        DiagnosticSeverity.Info,
        isEnabledByDefault: false,
        description: AnalyzerResources.Localizable(nameof(AnalyzerResources.SP0060_Description)),
        helpLinkUri: "https://github.com/alexyorke/SharpProof/blob/master/docs/diagnostic-examples.md#sp0060");

    internal static readonly DiagnosticDescriptor PurityNotVerifiedRule = new(
        id: "SP0002",
        title: AnalyzerResources.Localizable(nameof(AnalyzerResources.SP0002_Title)),
        messageFormat: AnalyzerResources.Localizable(nameof(AnalyzerResources.SP0002_MessageFormat)),
        category: "Purity",
        defaultSeverity: DiagnosticSeverity.Info,
        isEnabledByDefault: true,
        description: AnalyzerResources.Localizable(nameof(AnalyzerResources.SP0002_Description)),
        helpLinkUri: "https://github.com/alexyorke/SharpProof/blob/master/docs/diagnostic-examples.md#sp0002",
        customTags: []);

    internal static readonly DiagnosticDescriptor AllocationInZeroAllocationMethodRule = new(
        id: "SP0013",
        title: AnalyzerResources.Localizable(nameof(AnalyzerResources.SP0013_Title)),
        messageFormat: AnalyzerResources.Localizable(nameof(AnalyzerResources.SP0013_MessageFormat)),
        category: "Allocation",
        defaultSeverity: DiagnosticSeverity.Info,
        isEnabledByDefault: true,
        description: AnalyzerResources.Localizable(nameof(AnalyzerResources.SP0013_Description)),
        helpLinkUri: "https://github.com/alexyorke/SharpProof/blob/master/docs/diagnostic-examples.md#sp0013",
        customTags: []);

    internal static readonly DiagnosticDescriptor CapabilityViolationRule = new(
        id: "SP0015",
        title: AnalyzerResources.Localizable(nameof(AnalyzerResources.SP0015_Title)),
        messageFormat: AnalyzerResources.Localizable(nameof(AnalyzerResources.SP0015_MessageFormat)),
        category: "Capabilities",
        defaultSeverity: DiagnosticSeverity.Info,
        isEnabledByDefault: true,
        description: AnalyzerResources.Localizable(nameof(AnalyzerResources.SP0015_Description)),
        helpLinkUri: "https://github.com/alexyorke/SharpProof/blob/master/docs/diagnostic-examples.md#sp0015",
        customTags: []);

    internal static readonly DiagnosticDescriptor CapabilityUnknownRule = new(
        id: "SP0016",
        title: AnalyzerResources.Localizable(nameof(AnalyzerResources.SP0016_Title)),
        messageFormat: AnalyzerResources.Localizable(nameof(AnalyzerResources.SP0016_MessageFormat)),
        category: "Capabilities",
        defaultSeverity: DiagnosticSeverity.Info,
        isEnabledByDefault: true,
        description: AnalyzerResources.Localizable(nameof(AnalyzerResources.SP0016_Description)),
        helpLinkUri: "https://github.com/alexyorke/SharpProof/blob/master/docs/diagnostic-examples.md#sp0016",
        customTags: []);

    internal static readonly DiagnosticDescriptor InvalidContractArgumentRule = new(
        id: "SP0024",
        title: AnalyzerResources.Localizable(nameof(AnalyzerResources.SP0024_Title)),
        messageFormat: AnalyzerResources.Localizable(nameof(AnalyzerResources.SP0024_MessageFormat)),
        category: "Usage",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: AnalyzerResources.Localizable(nameof(AnalyzerResources.SP0024_Description)),
        helpLinkUri: "https://github.com/alexyorke/SharpProof/blob/master/docs/diagnostic-examples.md#sp0024",
        customTags: []);

    internal static readonly DiagnosticDescriptor InvalidAnalyzerConfigurationRule = new(
        id: "SP0025",
        title: AnalyzerResources.Localizable(nameof(AnalyzerResources.SP0025_Title)),
        messageFormat: AnalyzerResources.Localizable(nameof(AnalyzerResources.SP0025_MessageFormat)),
        category: "Configuration",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: AnalyzerResources.Localizable(nameof(AnalyzerResources.SP0025_Description)),
        helpLinkUri: "https://github.com/alexyorke/SharpProof/blob/master/docs/diagnostic-examples.md#sp0025",
        customTags: ["CompilationEnd"]);

    internal static readonly DiagnosticDescriptor RequiresNotProvenRule = new(
        id: "SP0027",
        title: AnalyzerResources.Localizable(nameof(AnalyzerResources.SP0027_Title)),
        messageFormat: AnalyzerResources.Localizable(nameof(AnalyzerResources.SP0027_MessageFormat)),
        category: "Contracts",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: AnalyzerResources.Localizable(nameof(AnalyzerResources.SP0027_Description)),
        helpLinkUri: "https://github.com/alexyorke/SharpProof/blob/master/docs/diagnostic-examples.md#sp0027",
        customTags: []);

    internal static readonly DiagnosticDescriptor ExceptionContractViolationRule = new(
        id: "SP0030",
        title: AnalyzerResources.Localizable(nameof(AnalyzerResources.SP0030_Title)),
        messageFormat: AnalyzerResources.Localizable(nameof(AnalyzerResources.SP0030_MessageFormat)),
        category: "ExceptionFlow",
        defaultSeverity: DiagnosticSeverity.Info,
        isEnabledByDefault: true,
        description: AnalyzerResources.Localizable(nameof(AnalyzerResources.SP0030_Description)),
        helpLinkUri: "https://github.com/alexyorke/SharpProof/blob/master/docs/diagnostic-examples.md#sp0030",
        customTags: []);

    internal static readonly DiagnosticDescriptor ZeroAllocationsNotVerifiedRule = new(
        id: "SP0045",
        title: AnalyzerResources.Localizable(nameof(AnalyzerResources.SP0045_Title)),
        messageFormat: AnalyzerResources.Localizable(nameof(AnalyzerResources.SP0045_MessageFormat)),
        category: "Allocation",
        defaultSeverity: DiagnosticSeverity.Info,
        isEnabledByDefault: true,
        description: AnalyzerResources.Localizable(nameof(AnalyzerResources.SP0045_Description)),
        helpLinkUri: "https://github.com/alexyorke/SharpProof/blob/master/docs/diagnostic-examples.md#sp0045",
        customTags: []);

    internal static readonly DiagnosticDescriptor ExceptionContractNotVerifiedRule = new(
        id: "SP0046",
        title: AnalyzerResources.Localizable(nameof(AnalyzerResources.SP0046_Title)),
        messageFormat: AnalyzerResources.Localizable(nameof(AnalyzerResources.SP0046_MessageFormat)),
        category: "ExceptionFlow",
        defaultSeverity: DiagnosticSeverity.Info,
        isEnabledByDefault: true,
        description: AnalyzerResources.Localizable(nameof(AnalyzerResources.SP0046_Description)),
        helpLinkUri: "https://github.com/alexyorke/SharpProof/blob/master/docs/diagnostic-examples.md#sp0046",
        customTags: []);

    internal static readonly DiagnosticDescriptor SelectedAnalysisIncompleteRule = new(
        id: "SP0047",
        title: AnalyzerResources.Localizable(nameof(AnalyzerResources.SP0047_Title)),
        messageFormat: AnalyzerResources.Localizable(nameof(AnalyzerResources.SP0047_MessageFormat)),
        category: "Verification",
        defaultSeverity: DiagnosticSeverity.Info,
        isEnabledByDefault: true,
        description: AnalyzerResources.Localizable(nameof(AnalyzerResources.SP0047_Description)),
        helpLinkUri: "https://github.com/alexyorke/SharpProof/blob/master/docs/diagnostic-examples.md#sp0047",
        customTags: []);

    internal static readonly DiagnosticDescriptor CompilerManifestFailureRule = new(
        id: "SP0049",
        title: AnalyzerResources.Localizable(nameof(AnalyzerResources.SP0049_Title)),
        messageFormat: AnalyzerResources.Localizable(nameof(AnalyzerResources.SP0049_MessageFormat)),
        category: "Infrastructure",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: AnalyzerResources.Localizable(nameof(AnalyzerResources.SP0049_Description)),
        helpLinkUri: "https://github.com/alexyorke/SharpProof/blob/master/docs/diagnostic-examples.md#sp0049",
        customTags: []);

    internal static readonly DiagnosticDescriptor ContractApiUnverifiableRule = new(
        id: "SP0050",
        title: AnalyzerResources.Localizable(nameof(AnalyzerResources.SP0050_Title)),
        messageFormat: AnalyzerResources.Localizable(nameof(AnalyzerResources.SP0050_MessageFormat)),
        category: "Infrastructure",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: AnalyzerResources.Localizable(nameof(AnalyzerResources.SP0050_Description)),
        helpLinkUri: "https://github.com/alexyorke/SharpProof/blob/master/docs/diagnostic-examples.md#sp0050",
        customTags: ["CompilationEnd"]);

    internal static readonly DiagnosticDescriptor EffectContractNotProvenRule = new(
        id: "SP0052",
        title: AnalyzerResources.Localizable(nameof(AnalyzerResources.SP0052_Title)),
        messageFormat: AnalyzerResources.Localizable(nameof(AnalyzerResources.SP0052_MessageFormat)),
        category: "Contracts",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: AnalyzerResources.Localizable(nameof(AnalyzerResources.SP0052_Description)),
        helpLinkUri: "https://github.com/alexyorke/SharpProof/blob/master/docs/diagnostic-examples.md#sp0052",
        customTags: []);

    internal static readonly ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics = [
        PurityNotVerifiedRule,
        AllocationInZeroAllocationMethodRule,
        CapabilityViolationRule,
        CapabilityUnknownRule,
        InvalidContractArgumentRule,
        InvalidAnalyzerConfigurationRule,
        RequiresNotProvenRule,
        ExceptionContractViolationRule,
        ZeroAllocationsNotVerifiedRule,
        ExceptionContractNotVerifiedRule,
        SelectedAnalysisIncompleteRule,
        CompilerManifestFailureRule,
        ContractApiUnverifiableRule,
        EffectContractNotProvenRule,
        ResourceBoundsRule
    ];
}
