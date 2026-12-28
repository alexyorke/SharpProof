namespace SharpProof.CompilerCollector;

// VB verification needs both Roslyn languages for the shared lowering code.
// SharpProof.targets checks this prerequisite before invoking the compiler.
#pragma warning disable RS1038
[DiagnosticAnalyzer(LanguageNames.CSharp, LanguageNames.VisualBasic)]
#pragma warning restore RS1038
public sealed class FinalCompilationCollectorAnalyzer : DiagnosticAnalyzer
{
    private static readonly ImmutableArray<DiagnosticDescriptor> s_supportedDiagnostics =
        [CompilerCollectorDiagnosticDescriptors.CompilerManifestFailureRule];

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics =>
        s_supportedDiagnostics;

    public override void Initialize(AnalysisContext context)
    {
        context = ArgumentNullGuard.NotNull(context, nameof(context));

        context.EnableConcurrentExecution();
        context.ConfigureGeneratedCodeAnalysis(
            GeneratedCodeAnalysisFlags.Analyze |
            GeneratedCodeAnalysisFlags.ReportDiagnostics);
        context.RegisterCompilationAction(static compilationContext =>
        {
            compilationContext = RepositoryParameterGuard.ValidateInitialized(compilationContext, compilationContext.Compilation is null, nameof(compilationContext), "Value must be initialized.");

            var configuration =
                CompilerConfiguration.FromOptions(compilationContext.Options);
            if (configuration.Profile == SharpProofProfile.Off)
            {
                return;
            }

            FinalCompilationCollector.Collect(
                compilationContext,
                configuration);
        });
    }
}
