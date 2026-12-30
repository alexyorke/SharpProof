namespace SharpProof.Frontend;

internal sealed partial class RoslynTotalExpressionLowerer
{
    private TotalBodyValue? LowerDynamicInvocation(IDynamicInvocationOperation invocation, IrBlockId block, int depth)
    {
        if (invocation.Type?.TypeKind != TypeKind.Dynamic ||
            invocation.Syntax is not Microsoft.CodeAnalysis.CSharp.Syntax.InvocationExpressionSyntax syntax ||
            syntax.ArgumentList.Arguments.Count != invocation.Arguments.Length ||
            syntax.ArgumentList.Arguments.Any(static argument => argument.RefKindKeyword.RawKind != 0))
        { return null; }

        IOperation? receiver;
        if (invocation.Operation is IDynamicMemberReferenceOperation member)
        {
            receiver = member.Instance;
            if (receiver?.Type?.TypeKind != TypeKind.Dynamic)
            {
                if ((receiver?.Type ?? member.ContainingType) is not INamedTypeSymbol { TypeKind: TypeKind.Class, IsComImport: false } owner ||
                    !CanDispatchStaticallyNamedGroup(owner, member.MemberName, receiver == null))
                { return null; }
            }
        }
        else if (invocation.Operation.Type?.TypeKind == TypeKind.Dynamic)
        { receiver = invocation.Operation; }
        else
        { return null; }

        return DynamicBinding(invocation, receiver, invocation.Arguments, null, block, depth, "dynamic-dispatch");
    }

    private TotalBodyValue? LowerDynamicConstruction(IDynamicObjectCreationOperation creation, IrBlockId block, int depth)
    {
        if (creation is not { Type: INamedTypeSymbol { TypeKind: TypeKind.Class, IsComImport: false, IsAbstract: false } owner } ||
            creation.Syntax is not Microsoft.CodeAnalysis.CSharp.Syntax.BaseObjectCreationExpressionSyntax { ArgumentList: { } arguments } ||
            creation.Initializer != null && InRootConstructionInitializer?.Invoke() != true ||
            arguments.Arguments.Count != creation.Arguments.Length ||
            arguments.Arguments.Any(static argument => argument.RefKindKeyword.RawKind != 0) ||
            owner.InstanceConstructors.IsEmpty || owner.InstanceConstructors.Any(constructor => !CanBindDynamically(constructor)))
        { return null; }
        var constructed = DynamicBinding(creation, null, creation.Arguments, null, block, depth, "dynamic-construction");
        // The CFG emits initializer operations separately after capturing the
        // result. Direct member initializers retain them on the creation.
        return creation.Initializer is { } initializer && constructed is { Classification.IsExact: true } value
            ? LowerObjectInitializer(initializer, value.Value, value.Continuation, depth)
            : constructed;
    }

    private TotalBodyValue? DynamicAccess(IOperation operation, IrBlockId block, int depth)
    {
        var store = operation as ISimpleAssignmentOperation;
        if (store?.IsRef == true)
        { return null; }
        return (store?.Target ?? operation) switch
        {
            IDynamicMemberReferenceOperation { Instance: { Type.TypeKind: TypeKind.Dynamic } receiver, TypeArguments.IsEmpty: true } =>
                DynamicBinding(operation, receiver, [], store?.Value, block, depth, store == null ? "dynamic-get" : "dynamic-set"),
            IDynamicIndexerAccessOperation { Operation: { Type.TypeKind: TypeKind.Dynamic } receiver } indexer =>
                DynamicBinding(operation, receiver, indexer.Arguments, store?.Value, block, depth, store == null ? "dynamic-index-get" : "dynamic-index-set"),
            _ => null
        };
    }

    private TotalBodyValue? DynamicBinding(IOperation operation, IOperation? receiver, ImmutableArray<IOperation> arguments,
        IOperation? assigned, IrBlockId block, int depth, string boundary)
    {
        if (_context.Compilation is not { } compilation)
        { return null; }
        // Each subsequent argument and the right hand side can overwrite earlier inputs.
        var inputs = ImmutableArray.CreateBuilder<IrTerm>(arguments.Length + (receiver == null ? 0 : 1) + (assigned == null ? 0 : 1));
        if (receiver != null)
        {
            var instance = LowerBodyValue(receiver, block, depth + 1);
            if (!instance.Classification.IsExact)
            { return Approximate(operation, instance.Continuation, instance.Classification.Abstention); }
            block = instance.Continuation;
            inputs.Add(Pin(receiver, instance.Value, block));
        }
        for (var index = 0; index < arguments.Length + (assigned == null ? 0 : 1); index++)
        {
            var argument = index < arguments.Length ? arguments[index] : assigned!;
            var value = LowerBodyValue(argument, block, depth + 1);
            if (!value.Classification.IsExact)
            { return Approximate(operation, value.Continuation, value.Classification.Abstention); }
            block = value.Continuation;
            inputs.Add(Pin(argument, value.Value, block));
        }
        var resultType = operation is IDynamicObjectCreationOperation ? operation.Type : compilation.ObjectType;
        return EmitUnknownRuntimeCall(operation, inputs.MoveToImmutable(), resultType, block, boundary);
    }

    private bool CanBindDynamically(IMethodSymbol method) =>
        !IsSharpProofApi(method.ContainingNamespace) &&
        (method.DeclaringSyntaxReferences.IsEmpty
            ? MetadataCallee?.Invoke(method) == null
            : HasNoPreconditions?.Invoke(method, _context) == true);

    private bool CanDispatchStaticallyNamedGroup(INamedTypeSymbol owner, string name, bool isStatic)
    {
        var found = false;
        for (var type = owner; type != null; type = type.BaseType)
        {
            foreach (var candidate in type.GetMembers(name))
            {
                if (candidate.IsStatic != isStatic)
                { continue; }
                if (candidate is not IMethodSymbol { MethodKind: MethodKind.Ordinary } method ||
                    method.ReturnsByRef || method.ReturnsByRefReadonly || !CanBindDynamically(method))
                { return false; }
                found = true;
            }
        }
        return found;
    }
}
