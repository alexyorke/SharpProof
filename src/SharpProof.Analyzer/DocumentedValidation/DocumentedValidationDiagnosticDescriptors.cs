namespace SharpProof.Analyzer;

internal static class DocumentedValidationDiagnosticDescriptors
{
    internal static readonly DiagnosticDescriptor MismatchRule = new(
        id: "SP0061",
        title: AnalyzerResources.Localizable(nameof(AnalyzerResources.SP0061_Title)),
        messageFormat: AnalyzerResources.Localizable(nameof(AnalyzerResources.SP0061_MessageFormat)),
        category: "Documentation",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: AnalyzerResources.Localizable(nameof(AnalyzerResources.SP0061_Description)),
        helpLinkUri: "https://github.com/alexyorke/SharpProof/blob/master/docs/diagnostic-examples.md#sp0061");

    internal static readonly DiagnosticDescriptor OpenApiRule = new(
        id: "SP0062",
        title: AnalyzerResources.Localizable(nameof(AnalyzerResources.SP0062_Title)),
        messageFormat: "{0}",
        category: "Documentation",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: AnalyzerResources.Localizable(nameof(AnalyzerResources.SP0062_Description)),
        helpLinkUri: "https://github.com/alexyorke/SharpProof/blob/master/docs/diagnostic-examples.md#sp0062");

    internal static readonly DiagnosticDescriptor UndocumentedRule = new(
        id: "SP0063",
        title: AnalyzerResources.Localizable(nameof(AnalyzerResources.SP0063_Title)),
        messageFormat: AnalyzerResources.Localizable(nameof(AnalyzerResources.SP0063_MessageFormat)),
        category: "Documentation",
        defaultSeverity: DiagnosticSeverity.Info,
        isEnabledByDefault: true,
        description: AnalyzerResources.Localizable(nameof(AnalyzerResources.SP0063_Description)),
        helpLinkUri: "https://github.com/alexyorke/SharpProof/blob/master/docs/diagnostic-examples.md#sp0063");

    internal static readonly DiagnosticDescriptor ReviewRule = new(
        id: "SP0064",
        title: AnalyzerResources.Localizable(nameof(AnalyzerResources.SP0064_Title)),
        messageFormat: "{0}",
        category: "Documentation",
        defaultSeverity: DiagnosticSeverity.Info,
        isEnabledByDefault: true,
        description: AnalyzerResources.Localizable(nameof(AnalyzerResources.SP0064_Description)),
        helpLinkUri: "https://github.com/alexyorke/SharpProof/blob/master/docs/diagnostic-examples.md#sp0064");

    internal static ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } =
        [MismatchRule, OpenApiRule, UndocumentedRule, ReviewRule];
}
