using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;
using SharpProof.Ir;

namespace SharpProof.Frontend;

internal sealed partial class RoslynTotalExpressionLowerer
{
    private TotalBodyValue? AnonymousObject(IAnonymousObjectCreationOperation creation, IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        if (!AllowOpaqueCalls || creation.Type is not INamedTypeSymbol { IsAnonymousType: true, TypeKind: TypeKind.Class } type ||
            type.InstanceConstructors.Length != 1)
        { return null; }
        var values = ImmutableArray.CreateBuilder<TotalBodyValue>(creation.Initializers.Length);
        foreach (var initializer in creation.Initializers)
        {
            var lowered = LowerBodyValue(((ISimpleAssignmentOperation)initializer).Value, block, depth + 1);
            values.Add(lowered);
            block = lowered.Continuation;
        }
        var classification = First([.. values.Select(static value => value.Classification)]);
        return classification.IsExact ? StoreAnonymousObject(creation, type, [.. values.Select(static value => value.Value)], block) : Approximate(creation, block, classification.Abstention);
    }

    private TotalBodyValue StoreAnonymousObject(IAnonymousObjectCreationOperation creation, INamedTypeSymbol type, ImmutableArray<IrTerm> values, IrBlockId block)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        var created = AllocateValue(creation, block);
        var member = OpaqueCallMember(type.InstanceConstructors[0], values, _factory.BooleanType, out var display);
        _builder!.CallSnapshot(created.Continuation, _context.OpaqueCallSite(creation, IrOpaqueCallEffects.Writes, display), null, member, null, values);
        return created;
    }
}
