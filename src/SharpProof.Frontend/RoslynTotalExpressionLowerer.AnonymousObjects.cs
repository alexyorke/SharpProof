using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;
using SharpProof.Ir;

namespace SharpProof.Frontend;

// `new { A = a, B = b }`. The initializers run in the order written, then a fresh
// object of the compiler's anonymous class exists. Its constructor only stores the
// values, so it is an unknown call that may write, and it is given every value, so
// a reference the object holds is reachable from it as from any object an unknown
// call was given. Reading a member of the object is the read of a property of a
// class the model does not know.
internal sealed partial class RoslynTotalExpressionLowerer
{
    private TotalBodyValue? AnonymousObject(IAnonymousObjectCreationOperation creation, IrBlockId block, int depth)
    {
        RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
        if (!AllowOpaqueCalls || !AdmitExtension(CalleeExtension.AnonymousObject) || creation.Type is not INamedTypeSymbol { IsAnonymousType: true, TypeKind: TypeKind.Class } type ||
            type.InstanceConstructors.Length != 1)
        { return null; }
        // The control-flow graph captures each value that is not a constant, a local or a parameter, so the
        // creation reads them back; all of them are lowered before the classification is read, as for any
        // operation with operands.
        var values = ImmutableArray.CreateBuilder<TotalBodyValue>(creation.Initializers.Length);
        foreach (var initializer in creation.Initializers)
        {
            // The compiler gives every member of an anonymous object a simple assignment.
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
