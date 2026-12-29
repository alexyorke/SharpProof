namespace SharpProof.Frontend;

internal sealed partial class TotalLoweringContext
{
    private HashSet<ISymbol>? _forgottenReferences;
    private bool _hasCapturedString;

    private bool IsStringStorage(ISymbol symbol)
    {
        var type = symbol switch { ILocalSymbol local => local.Type, IParameterSymbol parameter => parameter.Type, _ => null };
        return SpecializeSourceType(type)?.SpecialType == SpecialType.System_String;
    }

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
        // A delegate target can expose both its string cell and the contents of
        // the object referenced by older copies. Invalidate every current string
        // in this frame, even when only its postcondition reads it again.
        return HasCapturedScalarStorage(symbol) || _forgottenReferences?.Contains(symbol) == true ||
            _hasCapturedString && IsStringStorage(symbol);
    }
}
