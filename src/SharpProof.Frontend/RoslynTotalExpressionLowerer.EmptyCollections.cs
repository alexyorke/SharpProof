using SharpProof.Ir;

namespace SharpProof.Frontend;

internal sealed partial class RoslynTotalExpressionLowerer
{
    private TotalBodyValue? EmptyCollection(ICollectionExpressionOperation collection, IrBlockId block)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        if (CSharpOperationSemantics.EmptyCollectionElement(collection) is not { } element)
        { return null; }
        var widened = collection.Type is not IArrayTypeSymbol;
        if (widened && (!(AllowObjectWidening || AllowOpaqueCalls) || !AdmitsArrayWidening ||
            RootBody?.Invoke() == false || InConstructionInitializer?.Invoke() == true))
        { return null; }
        if (PrepareEmptyArray?.Invoke(_context.RuntimeType(element)) is not { } prepared || prepared.Model.Apply([]) is not { Classification.IsExact: true, Throws.IsEmpty: true } empty)
        { return null; }
        RecordScalarEffects(collection, prepared.Method, prepared.Model, [], block);
        if (!widened)
        { return new(empty.Value, block, FrontendSubsetClassification.Exact); }
        var reference = _factory.Cast(_factory.ObjectType, empty.Value);
        var type = _context.Type(collection.Type);
        return _factory.CanCast(type, reference) ? new(_factory.Cast(type, reference), block, FrontendSubsetClassification.Exact) : Approximate(collection, block, FrontendAbstention.UnsupportedType);
    }
}
