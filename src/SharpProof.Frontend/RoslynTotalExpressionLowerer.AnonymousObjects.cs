using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;
using SharpProof.Ir;

namespace SharpProof.Frontend;

internal sealed partial class RoslynTotalExpressionLowerer
{
    private TotalBodyValue? AnonymousObject(IAnonymousObjectCreationOperation creation, IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        if (!AllowOpaqueCalls || creation.Type is not INamedTypeSymbol { IsAnonymousType: true } type)
        { return null; }
        var values = ImmutableArray.CreateBuilder<TotalBodyValue>(creation.Initializers.Length);
        foreach (var initializer in creation.Initializers)
        {
            var lowered = LowerBodyValue(((ISimpleAssignmentOperation)initializer).Value, block, depth + 1);
            values.Add(lowered);
            block = lowered.Continuation;
        }
        var classification = First([.. values.Select(static value => value.Classification)]);
        if (!classification.IsExact)
        { return Approximate(creation, block, classification.Abstention); }
        var storedValues = values.Select(static value => value.Value).ToImmutableArray();
        var created = AllocateValue(creation, block);
        var member = OpaqueCallMember(type.InstanceConstructors[0], storedValues, _factory.BooleanType, out var display);
        _builder!.CallSnapshot(created.Continuation, _context.OpaqueCallSite(creation, IrOpaqueCallEffects.Writes, display), null, member, null, storedValues);
        return created;
    }
}
