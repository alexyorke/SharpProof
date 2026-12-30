namespace SharpProof.Frontend;

internal sealed partial class TotalLoweringContext
{
    private HashSet<ISymbol>? _forgottenReferences;
    private HashSet<ISymbol>? _escapedAddresses;
    private bool _hasCapturedString;

    internal void MarkEscapedAddress(ISymbol symbol)
    {
        symbol = RepositoryParameterGuard.NotNull(symbol, nameof(symbol));
        (_escapedAddresses ??= new HashSet<ISymbol>(SymbolEqualityComparer.Default)).Add(symbol);
    }

    internal bool HasEscapedAddresses => _escapedAddresses is { Count: > 0 };

    private bool IsStringStorage(ISymbol symbol)
    {
        var type = symbol switch { ILocalSymbol local => local.Type, IParameterSymbol parameter => parameter.Type, _ => null };
        return SpecializeSourceType(type)?.SpecialType == SpecialType.System_String;
    }

    internal void PrepareCapturedReferences(ControlFlowGraph graph, TotalSourceCallSession? calls, CancellationToken cancellationToken)
    {
        graph = RepositoryParameterGuard.NotNull(graph, nameof(graph));
        if (_forgottenReferences != null || CaptureOwner != null || Compilation == null)
        { return; }
        var original = FactsOf(graph).Original;
        if (!original.Any(static operation => operation is IAnonymousFunctionOperation or
                IMethodReferenceOperation { Method: { MethodKind: MethodKind.LocalFunction, IsStatic: false } }))
        { return; }
        var storage = OwnerCapturedStorage(null, calls);
        // A delegate held only in a local may never run. Its struct writes
        // still need cell tracking if the owner reads the struct after creation.
        if (storage.IsDefault || ReferenceStorageUnreadAfterExposure(storage, null) &&
            !storage.Any(static symbol => AnonymousFunctionCreation.IsForgettableStruct(
                symbol is ILocalSymbol local ? local.Type : ((IParameterSymbol)symbol).Type)))
        { return; }
        _forgottenReferences = AnonymousFunctionCreation.ForgettableCapturedReferences(
            Target, storage, Compilation, SpecializeSourceType, original, cancellationToken);
    }

    internal bool ForgetsCapturedReferences => _forgottenReferences != null;

    internal bool HasForgottenCell(ISymbol symbol)
    {
        symbol = RepositoryParameterGuard.NotNull(symbol, nameof(symbol));
        // A delegate target can expose both its string cell and the contents of
        // the object referenced by older copies. Invalidate every current string
        // in this frame, even when only its postcondition reads it again.
        return HasCapturedScalarStorage(symbol) || _forgottenReferences?.Contains(symbol) == true ||
            _escapedAddresses?.Contains(symbol) == true ||
            _hasCapturedString && IsStringStorage(symbol);
    }
}
