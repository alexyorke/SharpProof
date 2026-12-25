namespace SharpProof.Frontend;

internal sealed partial class TotalLoweringContext
{
    private HashSet<ISymbol>? _forgottenReferences;

    // Decided before the body is lowered, since a loop can read a variable
    // ahead of the text that exposes it. An owner that never reads its captured
    // references once they are exposed needs no forgetting.
    internal void PrepareCapturedReferences(ControlFlowGraph graph, TotalSourceCallSession? calls, CancellationToken cancellationToken)
    {
        graph = RepositoryParameterGuard.NotNull(graph, nameof(graph));
        if (_forgottenReferences != null || CaptureOwner != null || Compilation == null ||
            !FactsOf(graph).Original.Any(static operation => operation is IAnonymousFunctionOperation))
        { return; }
        var storage = OwnerCapturedStorage(null, calls);
        if (storage.IsDefault || ReferenceStorageUnreadAfterExposure(storage, null) ||
            !AnonymousFunctionCreation.CapturedReferencesCanBeForgotten(Target, storage, Compilation, SpecializeSourceType, cancellationToken))
        { return; }
        _forgottenReferences = new HashSet<ISymbol>(storage.Where(static symbol => !CSharpOperationSemantics.IsScalar(
            symbol is ILocalSymbol local ? local.Type : ((IParameterSymbol)symbol).Type)), SymbolEqualityComparer.Default);
    }

    internal bool ForgetsCapturedReferences => _forgottenReferences != null;

    // A captured variable a write may replace.
    internal bool HasForgottenCell(ISymbol symbol)
    {
        symbol = RepositoryParameterGuard.NotNull(symbol, nameof(symbol));
        return HasCapturedScalarStorage(symbol) || _forgottenReferences?.Contains(symbol) == true;
    }
}
