namespace SharpProof.Frontend;

internal sealed partial class TotalLoweringContext
{
    private HashSet<ISymbol>? _forgottenReferences;

    internal void PrepareCapturedReferences(ControlFlowGraph graph, TotalSourceCallSession? calls, CancellationToken cancellationToken)
    {
        graph = RepositoryParameterGuard.NotNull(graph, nameof(graph));
        if (_forgottenReferences != null || CaptureOwner != null || Compilation == null ||
            !FactsOf(graph).Original.Any(static operation => operation is IAnonymousFunctionOperation))
        { return; }
        var storage = OwnerCapturedStorage(null, calls);
        if (storage.IsDefault || ReferenceStorageUnreadAfterExposure(storage, null))
        { return; }
        _forgottenReferences = AnonymousFunctionCreation.ForgettableCapturedReferences(
            Target, storage, Compilation, SpecializeSourceType, cancellationToken);
    }

    internal bool ForgetsCapturedReferences => _forgottenReferences != null;

    internal bool HasForgottenCell(ISymbol symbol)
    {
        symbol = RepositoryParameterGuard.NotNull(symbol, nameof(symbol));
        return HasCapturedScalarStorage(symbol) || _forgottenReferences?.Contains(symbol) == true;
    }
}
