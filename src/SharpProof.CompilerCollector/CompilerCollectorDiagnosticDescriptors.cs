namespace SharpProof.CompilerCollector;

internal static class CompilerCollectorDiagnosticDescriptors
{
    internal static readonly DiagnosticDescriptor CompilerManifestFailureRule = new(
        id: "SP0049",
        title: CompilerCollectorResources.Localizable(nameof(CompilerCollectorResources.SP0049_Title)),
        messageFormat: CompilerCollectorResources.Localizable(nameof(CompilerCollectorResources.SP0049_MessageFormat)),
        category: "Infrastructure",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: CompilerCollectorResources.Localizable(nameof(CompilerCollectorResources.SP0049_Description)),
        helpLinkUri: "https://github.com/alexyorke/SharpProof/blob/master/docs/diagnostic-examples.md#sp0049",
        customTags: []);
}
