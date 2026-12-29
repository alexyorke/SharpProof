namespace SharpProof.Frontend;

internal sealed partial class RoslynTotalProgramLowerer
{
    private IrProgram InvalidateReferenceInputs(IrProgram program)
    {
        var hasRefParam = false;
        foreach (var binding in _context.Parameters)
        {
            if (binding.Parameter.RefKind != RefKind.None)
            {
                hasRefParam = true;
                break;
            }
        }
        var hasModeledStructReceiver = _context.Receiver != null && !_context.CopiesReceiver && !_context.Target.IsStatic &&
            _context.Target.MethodKind != MethodKind.Constructor &&
            CSharpOperationSemantics.IsModeledStruct(_context.Target.ContainingType);
        if (!hasRefParam && !hasModeledStructReceiver && !_context.HasAnyForgottenCells &&
            (_sharedCapturedCells == null || _sharedCapturedCells.Count == 0))
        { return program; }
        var writable = _context.Parameters.Where(binding => _context.IsWritableRootReference(binding.Parameter)).ToImmutableArray();
        ImmutableArray<IrVarId> receiver = hasModeledStructReceiver ? [_context.Receiver!.Current] : [];
        // A callback can replace fields on a delegate target even when the
        // source never assigns them. Keep the original entry snapshots intact.
        var captured = _context.Variables.Where(binding => _context.HasForgottenCell(binding.Symbol))
            .Select(binding => binding.Variable).Concat(_sharedCapturedCells ?? Enumerable.Empty<IrVarId>())
            .Concat(_context.CaptureInputs.Select(static binding => binding.Current)).ToImmutableArray();
        var references = _context.Parameters.Where(binding => binding.Parameter.RefKind is RefKind.Ref or RefKind.In &&
                !(_context.WritesBackReferences && binding.Parameter.RefKind == RefKind.Ref) ||
                _context.IsWritableRootReference(binding.Parameter))
            .Select(binding => binding.Current).Concat(receiver).Concat(captured).Distinct()
            .OrderBy(variable => variable.IsDefault ? throw new System.ArgumentOutOfRangeException(nameof(variable)) : (variable.Value)).ToImmutableArray();
        if (references.IsEmpty)
        { return program; }
        var next = program.Blocks.SelectMany(block => block.Instructions)
            .Select(instruction => instruction.Id.Value).DefaultIfEmpty(-1).Max() + 1;
        var blocks = ImmutableArray.CreateBuilder<IrBasicBlock>(program.Blocks.Length);
        foreach (var block in program.Blocks)
        {
            _cancellationToken.ThrowIfCancellationRequested();
            var instructions = ImmutableArray.CreateBuilder<IrInstruction>();
            foreach (var instruction in block.Instructions)
            {
                _cancellationToken.ThrowIfCancellationRequested();
                instructions.Add(instruction);
                if (instruction is IrAssignInstruction assign &&
                    writable.FirstOrDefault(binding => binding.Current == assign.Target) is { } stored &&
                    !(assign.Value is IrVariableTerm { Variable: var source } && (source == stored.Entry || source == stored.Current)))
                {
                    instructions.Add(new IrWriteInstruction(new(program.Scope, next++), instruction.Operation, IrWriteRegion.Parameter));
                    next = Forget(program, instructions, instruction.Operation, references.Where(reference => reference != stored.Current), next);
                    continue;
                }
                var mayWrite = instruction is IrWriteInstruction { Region: not IrWriteRegion.Local } ||
                    instruction is IrHavocInstruction { HavocKind: IrHavocKind.Memory or IrHavocKind.VariablesAndMemory } ||
                    instruction is IrHavocInstruction effect &&
                    IrOpaqueCallSite.IsOpaqueCall(_context.Factory, effect.Operation) &&
                    (IrOpaqueCallSite.Effects(_context.Factory, effect.Operation) & IrOpaqueCallEffects.Writes) != 0 ||
                    instruction is IrCallInstruction call &&
                    (IrOpaqueCallSite.Effects(_context.Factory, call.Operation) & IrOpaqueCallEffects.Writes) != 0;
                if (!mayWrite)
                { continue; }
                next = Forget(program, instructions, instruction.Operation,
                    instruction is IrWriteInstruction write && !IrWriteSites.IsObservable(_context.Factory, write)
                        ? references.Except(receiver).Except(captured) : references, next);
            }
            blocks.Add(new(block.Id, block.Name, instructions.ToImmutable()));
        }
        return new(program.Factory, program.Scope, program.Entry, blocks.ToImmutable());
    }

    private int Forget(IrProgram program, ImmutableArray<IrInstruction>.Builder instructions, OperationId operation,
        IEnumerable<IrVarId> references, int next)
    {
        foreach (var reference in references)
        {
            SpendRegion();
            var temporary = _context.Factory.CreateVariable("reference-alias:" + next.ToString(CultureInfo.InvariantCulture),
                _context.Factory.GetVariableInfo(reference).Type);
            instructions.Add(new IrHavocInstruction(new(program.Scope, next++), operation,
                IrHavocKind.Variables, [temporary], IrHavocOrigin.Approximation));
            SpendRegion();
            instructions.Add(new IrAssignInstruction(new(program.Scope, next++), operation,
                reference, _context.Factory.Variable(temporary)));
        }
        return next;
    }
}
