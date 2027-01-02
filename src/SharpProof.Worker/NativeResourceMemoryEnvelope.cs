namespace SharpProof.Worker;

internal static class NativeResourceMemoryEnvelope
{
    internal const string ModelId = "primitive-array-cumulative-envelope-v2";

    internal static bool Admits(CompilerTotalCallablePreparation owner, CancellationToken cancellation)
    {
        owner = ArgumentNullGuard.NotNull(owner, nameof(owner));
        cancellation.ThrowIfCancellationRequested();
        var program = owner.Program;
        var factory = program.Factory;
        if (owner.IsBodyAbstraction || !owner.EffectsCompleteAtEntry ||
            program.Blocks.Length > ResourceMemoryTrace.MaximumEvents / 4)
        { return false; }
        var remaining = ResourceExpression.MaximumNodes;
        var inSets = new Dictionary<IrBlockId, HashSet<IrVarId>> { [program.Entry] = [] };
        var worklist = new Stack<IrBlockId>();
        var queued = new HashSet<IrBlockId> { program.Entry };
        worklist.Push(program.Entry);
        while (worklist.Count != 0)
        {
            cancellation.ThrowIfCancellationRequested();
            var block = program.GetBlock(worklist.Pop());
            queued.Remove(block.Id);
            var references = new HashSet<IrVarId>(inSets[block.Id]);
            foreach (var instruction in block.Instructions)
            {
                cancellation.ThrowIfCancellationRequested();
                if (--remaining < 0)
                { return false; }
                switch (instruction)
                {
                    case IrAllocationInstruction allocation:
                        if (allocation.Length == null || !allocation.InitialValues.IsEmpty ||
                            !PrimitiveArray(factory, allocation.AllocatedType))
                        { return false; }
                        break;
                    case IrAssignInstruction assignment:
                        var targetType = factory.GetVariableInfo(assignment.Target).Type;
                        if (!(Scalar(factory, targetType) || Reference(factory, targetType)) ||
                            Reference(factory, targetType) != Reference(factory, assignment.Value.Type))
                        { return false; }
                        break;
                    case IrWriteInstruction { Region: IrWriteRegion.Local, IsStore: false }:
                    case IrBranchInstruction:
                    case IrGotoInstruction:
                    case IrReturnInstruction:
                    case IrThrowInstruction:
                    case IrExceptionalExitInstruction:
                    case IrAssumeInstruction:
                    case IrAssertInstruction:
                        break;
                    case IrHavocInstruction { HavocKind: IrHavocKind.Variables } havoc:
                        foreach (var variable in havoc.Variables)
                        {
                            cancellation.ThrowIfCancellationRequested();
                            if (!Scalar(factory, factory.GetVariableInfo(variable).Type))
                            { return false; }
                        }
                        break;
                    default:
                        return false;
                }
                foreach (var term in IrInstructionFacts.ReadTerms(instruction))
                {
                    if (!Closed(term, factory, references, ref remaining, cancellation))
                    { return false; }
                }
                if (instruction is IrAllocationInstruction { Target: { } allocated })
                { references.Add(allocated); }
                else if (instruction is IrAssignInstruction assigned && Reference(factory, assigned.Value.Type))
                { references.Add(assigned.Target); }
            }
            var successors = IrInstructionFacts.TryGetSuccessors(block.Terminator)!.Value;
            Propagate(successors.First, references, inSets, worklist, queued);
            Propagate(successors.Second, references, inSets, worklist, queued);
        }
        return true;
    }

    private static void Propagate(IrBlockId? target, HashSet<IrVarId> references,
        Dictionary<IrBlockId, HashSet<IrVarId>> inSets, Stack<IrBlockId> worklist, HashSet<IrBlockId> queued)
    {
        if (target is not { } id)
        { return; }
        if (!inSets.TryGetValue(id, out var existing))
        {
            inSets.Add(id, [.. references]);
            worklist.Push(id);
            queued.Add(id);
        }
        else if (existing.Count != 0)
        {
            var count = existing.Count;
            existing.IntersectWith(references);
            if (existing.Count != count && queued.Add(id))
            { worklist.Push(id); }
        }
    }

    private static bool Closed(IrTerm root, IrFactory factory, HashSet<IrVarId> references,
        ref int remaining, CancellationToken cancellation)
    {
        root = ArgumentNullGuard.NotNull(root, nameof(root));
        factory = ArgumentNullGuard.NotNull(factory, nameof(factory));
        references = ArgumentNullGuard.NotNull(references, nameof(references));
        var pending = ImmutableStack<IrTerm>.Empty.Push(root);
        while (!pending.IsEmpty)
        {
            cancellation.ThrowIfCancellationRequested();
            if (--remaining < 0)
            { return false; }
            pending = pending.Pop(out var term);
            switch (term)
            {
                case IrVariableTerm variable when Scalar(factory, variable.Type) || Reference(factory, variable.Type) && references.Contains(variable.Variable):
                case IrIntegerTerm:
                case IrBooleanTerm:
                case IrNullTerm:
                    break;
                case IrUnaryTerm when Scalar(factory, term.Type):
                case IrBinaryTerm when Scalar(factory, term.Type):
                case IrConditionalTerm:
                case IrLengthTerm:
                    break;
                case IrSequenceAccessTerm access when Scalar(factory, access.Type) && PrimitiveArray(factory, access.Sequence.Type):
                    break;
                case IrCastTerm cast when !Reference(factory, cast.Type) || Reference(factory, cast.Operand.Type):
                    break;
                default:
                    return false;
            }
            pending = IrTraversal.PushChildren(term, pending);
        }
        return true;
    }

    private static bool PrimitiveArray(IrFactory factory, IrTypeId type)
    {
        factory = ArgumentNullGuard.NotNull(factory, nameof(factory));
        return factory.GetTypeInfo(type) is { Kind: IrTypeKind.Sequence, ElementType: { } element } &&
            factory.GetTypeInfo(element) is { } elementInfo &&
            (elementInfo.Kind == IrTypeKind.Boolean ||
             elementInfo.Kind == IrTypeKind.Integer && SmtNativeUtilities.IsSupportedBitVectorWidth(elementInfo.Width));
    }

    private static bool Scalar(IrFactory factory, IrTypeId type)
    { factory = ArgumentNullGuard.NotNull(factory, nameof(factory)); return BvEncoder.IsBooleanOrInteger(factory.GetTypeInfo(type)); }

    private static bool Reference(IrFactory factory, IrTypeId type)
    { factory = ArgumentNullGuard.NotNull(factory, nameof(factory)); return BvEncoder.IsReference(factory.GetTypeInfo(type)); }
}
