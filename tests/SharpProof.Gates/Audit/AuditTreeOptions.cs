using System.Collections.Concurrent;
using Microsoft.CodeAnalysis;

namespace SharpProof.Gates.Audit;

// The per-file options of a project's analyzer config files, as the compiler
// applies them: diagnostic severities and the `generated_code` marker.
internal sealed class AuditTreeOptions : SyntaxTreeOptionsProvider
{
    private readonly AnalyzerConfigSet _configs;
    private readonly ConcurrentDictionary<string, AnalyzerConfigOptionsResult> _options = new(StringComparer.Ordinal);

    internal AuditTreeOptions(AnalyzerConfigSet configs)
    {
        ArgumentNullException.ThrowIfNull(configs);
        _configs = configs;
    }

    public override GeneratedKind IsGenerated(SyntaxTree tree, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(tree);
        cancellationToken.ThrowIfCancellationRequested();
        return Options(tree).AnalyzerOptions.TryGetValue("generated_code", out var value) && bool.TryParse(value, out var generated)
            ? generated ? GeneratedKind.MarkedGenerated : GeneratedKind.NotGenerated
            : GeneratedKind.Unknown;
    }

    public override bool TryGetDiagnosticValue(
        SyntaxTree tree, string diagnosticId, CancellationToken cancellationToken, out ReportDiagnostic severity)
    {
        ArgumentNullException.ThrowIfNull(tree);
        ArgumentNullException.ThrowIfNull(diagnosticId);
        cancellationToken.ThrowIfCancellationRequested();
        return Options(tree).TreeOptions.TryGetValue(diagnosticId, out severity);
    }

    public override bool TryGetGlobalDiagnosticValue(
        string diagnosticId, CancellationToken cancellationToken, out ReportDiagnostic severity)
    {
        ArgumentNullException.ThrowIfNull(diagnosticId);
        cancellationToken.ThrowIfCancellationRequested();
        return _configs.GlobalConfigOptions.TreeOptions.TryGetValue(diagnosticId, out severity);
    }

    private AnalyzerConfigOptionsResult Options(SyntaxTree tree)
    {
        ArgumentNullException.ThrowIfNull(tree);
        return _options.GetOrAdd(tree.FilePath, _configs.GetOptionsForSourcePath);
    }
}
