using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;

namespace SharpProof.Analyzer;

// The VB entry point is supported on dual-compiler hosts only. The package
// checks the host before compilation. Keep VB APIs behind VisualBasicBinding.
#pragma warning disable RS1038
[DiagnosticAnalyzer(LanguageNames.CSharp, LanguageNames.VisualBasic)]
#pragma warning restore RS1038
public sealed class SharpProofAnalyzer : DiagnosticAnalyzer
{
    private readonly SharpProofAnalyzerEngine _engine;

    public SharpProofAnalyzer()
        : this(DefaultAnalyzerSessionFactory.Instance)
    {
    }

    internal SharpProofAnalyzer(IAnalyzerSessionFactory sessionFactory)
    {
        sessionFactory = RepositoryParameterGuard.NotNull(sessionFactory, nameof(sessionFactory));
        _engine = new SharpProofAnalyzerEngine(sessionFactory);
    }

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics =>
        SharpProofAnalyzerEngine.SupportedDiagnostics;

    public override void Initialize(AnalysisContext context)
    {
        context = ArgumentNullGuard.NotNull(context, nameof(context));
        context.EnableConcurrentExecution();
        context.ConfigureGeneratedCodeAnalysis(
            GeneratedCodeAnalysisFlags.Analyze |
            GeneratedCodeAnalysisFlags.ReportDiagnostics);
        _engine.RegisterActions(context);
    }
}
