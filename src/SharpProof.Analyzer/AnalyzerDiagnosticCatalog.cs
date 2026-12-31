namespace SharpProof.Analyzer;

internal static class AnalyzerDiagnosticCatalog
{
    internal static (string Argument, string Reason) DescribeIntrinsicViolation(
        ContractBindingFailure failure, ContractIntrinsic intrinsic)
    {
        return (failure, intrinsic) switch
        {
            (ContractBindingFailure.NestedOld, _) => (
                "<nesting>",
                AnalyzerResources.Format(nameof(AnalyzerResources.Intrinsic_NestedOld), intrinsic.ToString())),
            (ContractBindingFailure.InvalidIntrinsicSignature, ContractIntrinsic.Old) => (
                "<signature>",
                AnalyzerResources.GetString(nameof(AnalyzerResources.Intrinsic_InvalidOldSignature))),
            (ContractBindingFailure.InvalidIntrinsicSignature, ContractIntrinsic.ValueAtReturn) => (
                "<signature>",
                AnalyzerResources.GetString(nameof(AnalyzerResources.Intrinsic_InvalidValueAtReturnSignature))),
            (ContractBindingFailure.InvalidIntrinsicSignature, _) => (
                "<signature>",
                AnalyzerResources.GetString(nameof(AnalyzerResources.Intrinsic_InvalidResultSignature))),
            _ => ("<placement>",
                AnalyzerResources.GetString(nameof(AnalyzerResources.Intrinsic_InvalidPlacement)))
        };
    }

    internal static Diagnostic CreateSelectedAnalysisIncomplete(
        Location location, string name, object reason)
    {
        return Diagnostic.Create(
            GeneratedDiagnosticDescriptors.SelectedAnalysisIncompleteRule,
            location,
            name,
            reason);
    }

    internal static string DescribePlacement(ContractClausePlacement placement)
    {
        return placement switch
        {
            ContractClausePlacement.Conditional =>
                AnalyzerResources.GetString(nameof(AnalyzerResources.Placement_Conditional)),
            ContractClausePlacement.Unreachable =>
                AnalyzerResources.GetString(nameof(AnalyzerResources.Placement_Unreachable)),
            ContractClausePlacement.Late =>
                AnalyzerResources.GetString(nameof(AnalyzerResources.Placement_Late)),
            _ => AnalyzerResources.GetString(nameof(AnalyzerResources.Placement_Direct))
        };
    }
}
