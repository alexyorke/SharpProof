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
        {
            if (!widened && collection.Type is IArrayTypeSymbol { IsSZArray: true } array &&
                CSharpOperationSemantics.IsVectorValue(array) &&
                _context.Compilation is { } compilation &&
                !compilation.GetSpecialType(SpecialType.System_Array).GetMembers("Empty")
                    .OfType<IMethodSymbol>().Any(static method => method.IsStatic && method.DeclaredAccessibility == Accessibility.Public &&
                        method.Arity == 1 && method.Parameters.IsEmpty))
            {
                var allocatedType = _context.Type(collection.Type);
                var allocatedTarget = _context.Temporary(allocatedType);
                _builder!.Allocate(block, _context.Site(collection), allocatedType, allocatedTarget, _factory.Integer(0));
                return new(_factory.Variable(allocatedTarget), block, FrontendSubsetClassification.Exact);
            }
            return null;
        }
        RecordScalarEffects(collection, prepared.Method, prepared.Model, [], block);
        if (!widened)
        { return new(empty.Value, block, FrontendSubsetClassification.Exact); }
        var reference = _factory.Cast(_factory.ObjectType, empty.Value);
        var type = _context.Type(collection.Type);
        return _factory.CanCast(type, reference) ? new(_factory.Cast(type, reference), block, FrontendSubsetClassification.Exact) : Approximate(collection, block, FrontendAbstention.UnsupportedType);
    }
}
