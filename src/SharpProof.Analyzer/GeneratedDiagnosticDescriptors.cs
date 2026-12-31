namespace SharpProof.Analyzer;

internal static class GeneratedDiagnosticDescriptors
{
    internal static DiagnosticDescriptor Create(
        string id,
        string category,
        DiagnosticSeverity severity,
        bool isEnabledByDefault = true,
        string? descriptionResource = null,
        string? messageFormat = null,
        IEnumerable<string>? customTags = null)
    {
        LocalizableString title = AnalyzerResources.Localizable(id + "_Title");
        LocalizableString format = messageFormat is null
            ? AnalyzerResources.Localizable(id + "_MessageFormat")
            : messageFormat;
        LocalizableString description = AnalyzerResources.Localizable(
            descriptionResource ?? (id + "_Description"));
        return new DiagnosticDescriptor(
            id: id,
            title: title,
            messageFormat: format,
            category: category,
            defaultSeverity: severity,
            isEnabledByDefault: isEnabledByDefault,
            description: description,
            helpLinkUri: "https://github.com/alexyorke/SharpProof/blob/master/docs/diagnostic-examples.md#" +
                id.ToLowerInvariant(),
            customTags: customTags?.ToArray() ?? []);
    }

    internal static readonly DiagnosticDescriptor ResourceBoundsRule = Create(
        "SP0060", "Resources", DiagnosticSeverity.Info, isEnabledByDefault: false);

    internal static readonly DiagnosticDescriptor PurityNotVerifiedRule = Create(
        "SP0002", "Purity", DiagnosticSeverity.Info, customTags: []);

    internal static readonly DiagnosticDescriptor AllocationInZeroAllocationMethodRule = Create(
        "SP0013", "Allocation", DiagnosticSeverity.Info, customTags: []);

    internal static readonly DiagnosticDescriptor CapabilityViolationRule = Create(
        "SP0015", "Capabilities", DiagnosticSeverity.Info, customTags: []);

    internal static readonly DiagnosticDescriptor CapabilityUnknownRule = Create(
        "SP0016", "Capabilities", DiagnosticSeverity.Info, customTags: []);

    internal static readonly DiagnosticDescriptor InvalidContractArgumentRule = Create(
        "SP0024", "Usage", DiagnosticSeverity.Error, customTags: []);

    internal static readonly DiagnosticDescriptor InvalidAnalyzerConfigurationRule = Create(
        "SP0025", "Configuration", DiagnosticSeverity.Error, customTags: ["CompilationEnd"]);

    internal static readonly DiagnosticDescriptor RequiresNotProvenRule = Create(
        "SP0027", "Contracts", DiagnosticSeverity.Warning, customTags: []);

    internal static readonly DiagnosticDescriptor ExceptionContractViolationRule = Create(
        "SP0030", "ExceptionFlow", DiagnosticSeverity.Info, customTags: []);

    internal static readonly DiagnosticDescriptor ZeroAllocationsNotVerifiedRule = Create(
        "SP0045", "Allocation", DiagnosticSeverity.Info, customTags: []);

    internal static readonly DiagnosticDescriptor ExceptionContractNotVerifiedRule = Create(
        "SP0046", "ExceptionFlow", DiagnosticSeverity.Info, customTags: []);

    internal static readonly DiagnosticDescriptor SelectedAnalysisIncompleteRule = Create(
        "SP0047", "Verification", DiagnosticSeverity.Info, customTags: []);

    internal static readonly DiagnosticDescriptor CompilerManifestFailureRule = Create(
        "SP0049", "Infrastructure", DiagnosticSeverity.Error, customTags: []);

    internal static readonly DiagnosticDescriptor ContractApiUnverifiableRule = Create(
        "SP0050", "Infrastructure", DiagnosticSeverity.Error, customTags: ["CompilationEnd"]);

    internal static readonly DiagnosticDescriptor EffectContractNotProvenRule = Create(
        "SP0052", "Contracts", DiagnosticSeverity.Warning, customTags: []);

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
