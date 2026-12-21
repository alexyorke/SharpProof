using SharpProof.Ir;

namespace SharpProof.Frontend;

// `[]` whose target is an array, or IEnumerable<T>, IReadOnlyCollection<T> or IReadOnlyList<T>, which the
// compiler fills with an array: the compiler returns `Array.Empty<T>()`, one cached zero-length array per
// element type, and runs no code. It is modeled as that call is, as the cached empty array with the call's
// boundary recorded at the expression, because initializing the cache may allocate. An interface holds the
// array as any widened array is held. ICollection<T> and IList<T> hold a fresh list and are not lowered.
internal sealed partial class RoslynTotalExpressionLowerer
{
    private TotalBodyValue? EmptyCollection(ICollectionExpressionOperation collection, IrBlockId block)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        if (!AdmitExtension(CalleeExtension.EmptyCollection) || CSharpOperationSemantics.EmptyCollectionElement(collection) is not { } element)
        { return null; }
        var widened = collection.Type is not IArrayTypeSymbol;
        if (widened && (!(AllowObjectWidening || AllowOpaqueCalls) || !AdmitExtension(CalleeExtension.ArrayWidening)))
        { return null; }
        if (PrepareEmptyArray?.Invoke(element) is not { } prepared || prepared.Model.Apply([]) is not { Classification.IsExact: true, Throws.IsEmpty: true } empty)
        { return null; }
        RecordScalarEffects(collection, prepared.Method, prepared.Model, [], block);
        if (!widened)
        { return new(empty.Value, block, FrontendSubsetClassification.Exact); }
        // A sequence widens to object in the portable IR, and the next reference cast keeps that identity.
        var reference = _factory.Cast(_factory.ObjectType, empty.Value);
        var type = _context.Type(collection.Type);
        return _factory.CanCast(type, reference) ? new(_factory.Cast(type, reference), block, FrontendSubsetClassification.Exact) : Approximate(collection, block, FrontendAbstention.UnsupportedType);
    }
}
