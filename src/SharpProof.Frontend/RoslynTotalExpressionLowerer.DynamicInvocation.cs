namespace SharpProof.Frontend;

internal sealed partial class RoslynTotalExpressionLowerer
{
    private TotalBodyValue? LowerDynamicInvocation(IDynamicInvocationOperation invocation, IrBlockId block, int depth)
    {
        if (_context.Compilation is not { } compilation || invocation.Type?.TypeKind != TypeKind.Dynamic ||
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

        // An argument may overwrite an earlier operand before the binder runs.
        var inputs = ImmutableArray.CreateBuilder<IrTerm>(invocation.Arguments.Length + (receiver == null ? 0 : 1));
        if (receiver != null)
        {
            var instance = LowerBodyValue(receiver, block, depth + 1);
            if (!instance.Classification.IsExact)
            { return Approximate(invocation, instance.Continuation, instance.Classification.Abstention); }
            block = instance.Continuation;
            inputs.Add(Pin(receiver, instance.Value, block));
        }
        foreach (var argument in invocation.Arguments)
        {
            var value = LowerBodyValue(argument, block, depth + 1);
            if (!value.Classification.IsExact)
            { return Approximate(invocation, value.Continuation, value.Classification.Abstention); }
            block = value.Continuation;
            inputs.Add(Pin(argument, value.Value, block));
        }
        return EmitUnknownRuntimeCall(invocation, inputs.MoveToImmutable(), compilation.ObjectType, block, "dynamic-dispatch");
    }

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
                    method.ReturnsByRef || method.ReturnsByRefReadonly || IsSharpProofApi(method.ContainingNamespace) ||
                    (method.DeclaringSyntaxReferences.IsEmpty
                        ? MetadataCallee?.Invoke(method) != null
                        : HasNoPreconditions?.Invoke(method, _context) != true))
                { return false; }
                found = true;
            }
        }
        return found;
    }
}
