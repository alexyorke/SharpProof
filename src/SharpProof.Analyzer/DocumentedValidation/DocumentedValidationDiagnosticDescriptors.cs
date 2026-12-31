namespace SharpProof.Analyzer;

internal static class DocumentedValidationDiagnosticDescriptors
{
    internal static readonly DiagnosticDescriptor MismatchRule = GeneratedDiagnosticDescriptors.Create(
        "SP0061", "Documentation", DiagnosticSeverity.Warning);

    internal static readonly DiagnosticDescriptor OpenApiRule = GeneratedDiagnosticDescriptors.Create(
        "SP0062", "Documentation", DiagnosticSeverity.Warning, messageFormat: "{0}");

    internal static readonly DiagnosticDescriptor UndocumentedRule = GeneratedDiagnosticDescriptors.Create(
        "SP0063", "Documentation", DiagnosticSeverity.Info);

    internal static readonly DiagnosticDescriptor ReviewRule = GeneratedDiagnosticDescriptors.Create(
        "SP0064", "Documentation", DiagnosticSeverity.Info, messageFormat: "{0}");

    internal static ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } =
        [MismatchRule, OpenApiRule, UndocumentedRule, ReviewRule];
}
