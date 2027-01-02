using System.Numerics;

namespace SharpProof.Worker;

internal static class NativeResourceNormalDomain
{
    internal const string ModelId = WorkerResourceModels.NormalDomain;

    internal static string? Check(ResourceProgram program, CompilerTotalCallablePreparation owner, CancellationToken cancellation)
    {
        program = ArgumentNullGuard.NotNull(program, nameof(program));
        owner = ArgumentNullGuard.NotNull(owner, nameof(owner));
        cancellation.ThrowIfCancellationRequested();
        var remaining = ResourceExpression.MaximumNodes;
        if (owner.IsBodyAbstraction || !owner.CallPreconditions.IsEmpty)
        { return "ResourceNormalDomainCallableUnsupported"; }
        foreach (var clause in owner.Clauses)
        {
            cancellation.ThrowIfCancellationRequested();
            if (--remaining < 0)
            { return "ResourceNormalDomainBudgetExceeded"; }
            if (clause.Kind == CompilerContractKind.Requires &&
                (clause.Value is not IrBooleanTerm { Value: true } || clause.Safe is not IrBooleanTerm { Value: true }))
            { return "ResourceNormalDomainPreconditionsUnsupported"; }
        }
        var ir = owner.Program;
        var parameters = new HashSet<IrVarId>();
        var nonnegative = new HashSet<IrVarId>();
        foreach (var parameter in owner.Parameters)
        {
            parameters.Add(parameter.Entry);
            if (ir.Factory.GetTypeInfo(ir.Factory.GetVariableInfo(parameter.Entry).Type).Kind == IrTypeKind.Integer)
            { nonnegative.Add(parameter.Entry); }
        }
        var regions = new Stack<ResourceProgram>();
        regions.Push(program);
        while (regions.Count != 0)
        {
            cancellation.ThrowIfCancellationRequested();
            if (--remaining < 0)
            { return "ResourceNormalDomainBudgetExceeded"; }
            var region = regions.Pop();
            if (region.Kind is not (ResourceProgramKind.Zero or ResourceProgramKind.AllocateArray or ResourceProgramKind.Sequence or ResourceProgramKind.Choice or ResourceProgramKind.Repeat or ResourceProgramKind.Activation or ResourceProgramKind.CreditLoop or ResourceProgramKind.BooleanDistribution) ||
                region.Kind == ResourceProgramKind.Repeat && region.RepeatKind == ResourceRepeatKind.TailRecurrence)
            { return "ResourceNormalDomainRegionUnsupported"; }
            foreach (var child in region.Children)
            { regions.Push(child); }
        }
        var definitions = new Dictionary<IrVarId, IrTerm>();
        var locations = new Dictionary<IrVarId, (IrBlockId Block, int Index)>();
        var repeated = new HashSet<IrVarId>();
        foreach (var block in ir.Blocks)
        {
            for (var index = 0; index < block.Instructions.Length; index++)
            {
                var instruction = block.Instructions[index];
                cancellation.ThrowIfCancellationRequested();
                if (--remaining < 0)
                { return "ResourceNormalDomainBudgetExceeded"; }
                switch (instruction)
                {
                    case IrAssignInstruction assignment:
                        nonnegative.Remove(assignment.Target);
                        if (parameters.Contains(assignment.Target) || !definitions.TryAdd(assignment.Target, assignment.Value))
                        { repeated.Add(assignment.Target); }
                        else
                        { locations[assignment.Target] = (block.Id, index); }
                        break;
                    case IrAllocationInstruction { Target: { } target }:
                        nonnegative.Remove(target);
                        repeated.Add(target);
                        break;
                    case IrHavocInstruction havoc:
                        foreach (var variable in havoc.Variables)
                        {
                            nonnegative.Remove(variable);
                            repeated.Add(variable);
                        }
                        break;
                }
            }
        }
        foreach (var variable in repeated)
        {
            definitions.Remove(variable);
            locations.Remove(variable);
        }
        var dominance = new Dictionary<(IrBlockId, IrBlockId), bool>();
        var pending = new Stack<IrBlockId>();
        var visited = new HashSet<IrBlockId>();
        pending.Push(ir.Entry);
        var returned = false;
        while (pending.Count != 0)
        {
            cancellation.ThrowIfCancellationRequested();
            var id = pending.Pop();
            if (!visited.Add(id))
            { continue; }
            var block = ir.GetBlock(id);
            if (remaining < 0)
            { return "ResourceNormalDomainBudgetExceeded"; }
            if (AllocationSuccessContinuation(ir, block, ref remaining, cancellation) is { } continuation)
            {
                pending.Push(continuation);
                continue;
            }
            for (var index = 0; index < block.Instructions.Length; index++)
            {
                var instruction = block.Instructions[index];
                cancellation.ThrowIfCancellationRequested();
                if (--remaining < 0)
                { return "ResourceNormalDomainBudgetExceeded"; }
                var context = new DefinitionContext(ir, locations, dominance, (id, index));
                switch (instruction)
                {
                    case IrAssignInstruction assign:
                        if (!Safe(assign.Value, ir.Factory, definitions, ref remaining, cancellation, context))
                        { return "ResourceNormalDomainTermUnsupported"; }
                        break;
                    case IrWriteInstruction { Region: IrWriteRegion.Local, IsStore: false }:
                        break;
                    case IrAssumeInstruction { Condition: IrBooleanTerm { Value: true } }:
                    case IrAssertInstruction { Condition: IrBooleanTerm { Value: true } }:
                        break;
                    case IrAllocationInstruction { Length: { } extent, InitialValues.IsEmpty: true } allocation
                        when Nonnegative(extent, ir.Factory, definitions, nonnegative, ref remaining, cancellation, 0, context) &&
                            ir.Factory.GetTypeInfo(allocation.AllocatedType) is { Kind: IrTypeKind.Sequence, ElementType: { } element } &&
                            BvEncoder.IsBooleanOrInteger(ir.Factory.GetTypeInfo(element)):
                        break;
                    case IrBranchInstruction branch:
                        if (!Safe(branch.Condition, ir.Factory, definitions, ref remaining, cancellation, context))
                        { return "ResourceNormalDomainTermUnsupported"; }
                        if (EvaluateBoolean(branch.Condition, ir.Factory, definitions, nonnegative, ref remaining, cancellation, 0, context) is { } constant)
                        { pending.Push(constant ? branch.WhenTrue : branch.WhenFalse); }
                        else
                        {
                            pending.Push(branch.WhenTrue);
                            pending.Push(branch.WhenFalse);
                        }
                        break;
                    case IrGotoInstruction jump:
                        pending.Push(jump.Target);
                        break;
                    case IrReturnInstruction exit:
                        if (exit.Value != null && !Safe(exit.Value, ir.Factory, definitions, ref remaining, cancellation, context))
                        { return "ResourceNormalDomainTermUnsupported"; }
                        returned = true;
                        break;
                    default:
                        return "ResourceNormalDomainInstructionUnsupported:" + instruction.Kind;
                }
            }
        }
        return remaining < 0 ? "ResourceNormalDomainBudgetExceeded" : returned ? null : "ResourceNormalDomainReturnUnproved";
    }

    private static IrBlockId? AllocationSuccessContinuation(IrProgram ir, IrBasicBlock block, ref int remaining, CancellationToken cancellation)
    {
        ir = ArgumentNullGuard.NotNull(ir, nameof(ir));
        block = ArgumentNullGuard.NotNull(block, nameof(block));
        cancellation.ThrowIfCancellationRequested();
        if (--remaining < 0)
        { return null; }
        if (block.Instructions.Length != 2 || block.Instructions[0] is not IrHavocInstruction
            { HavocKind: IrHavocKind.Variables, Origin: IrHavocOrigin.Approximation, Variables.Length: 1 } havoc ||
            block.Instructions[1] is not IrBranchInstruction { Condition: IrVariableTerm choice } branch ||
            choice.Variable != havoc.Variables[0] || choice.Type != ir.Factory.BooleanType ||
            IrOperationSites.Describe(ir.Factory, havoc.Operation) != IrOpaqueCallSite.Describe(IrOpaqueCallEffects.Throws, IrOpaqueCallSite.BeyondMaximumArrayLength))
        { return null; }
        var failure = ir.GetBlock(branch.WhenTrue);
        if (failure.Instructions.Length != 1 || failure.Instructions[0] is not IrThrowInstruction
            { ExceptionKind: IrExceptionKind.Unknown } thrown || thrown.Operation != branch.Operation)
        { return null; }
        foreach (var instruction in ir.GetBlock(branch.WhenFalse).Instructions)
        {
            cancellation.ThrowIfCancellationRequested();
            if (--remaining < 0)
            { return null; }
            if (instruction is IrAllocationInstruction { Length: not null } allocation &&
                SameSourceSite(ir.Factory, allocation.Operation, branch.Operation) && ir.Factory.GetTypeInfo(allocation.AllocatedType) is
                { Kind: IrTypeKind.Sequence, ElementType: { } element } && BvEncoder.IsBooleanOrInteger(ir.Factory.GetTypeInfo(element)))
            { return branch.WhenFalse; }
        }
        return null;
    }

    private static bool SameSourceSite(IrFactory factory, OperationId left, OperationId right)
    {
        factory = ArgumentNullGuard.NotNull(factory, nameof(factory));
        RepositoryParameterGuard.ThrowIfInvalid(left.IsDefault, nameof(left));
        RepositoryParameterGuard.ThrowIfInvalid(right.IsDefault, nameof(right));
        if (left == right)
        { return true; }
        var first = factory.GetOperationInfo(left);
        var second = factory.GetOperationInfo(right);
        return first.SourceSpan is { } span && second.SourceSpan is { } other &&
            span.Document == other.Document && span.Start == other.Start && span.Length == other.Length &&
            span.Line == other.Line && span.Column == other.Column &&
            first.Description is { } description && second.Description == description;
    }

    private static bool Safe(IrTerm term, IrFactory factory, Dictionary<IrVarId, IrTerm> definitions, ref int remaining, CancellationToken cancellation,
        DefinitionContext? context = null)
    {
        term = ArgumentNullGuard.NotNull(term, nameof(term));
        factory = ArgumentNullGuard.NotNull(factory, nameof(factory));
        definitions = ArgumentNullGuard.NotNull(definitions, nameof(definitions));
        cancellation.ThrowIfCancellationRequested();
        if (--remaining < 0)
        { return false; }
        switch (term)
        {
            case IrBooleanTerm:
            case IrIntegerTerm:
            case IrNullTerm:
            case IrVariableTerm:
                return true;
            case IrUnaryTerm unary:
                return unary.Operator is IrUnaryOperator.Not or IrUnaryOperator.Negate && Safe(unary.Operand, factory, definitions, ref remaining, cancellation, context);
            case IrCastTerm cast:
                return BvEncoder.IsBooleanOrInteger(factory.GetTypeInfo(cast.Type)) &&
                    factory.GetTypeInfo(cast.Type).Kind == factory.GetTypeInfo(cast.Operand.Type).Kind && Safe(cast.Operand, factory, definitions, ref remaining, cancellation, context);
            case IrConditionalTerm conditional:
                return Safe(conditional.Condition, factory, definitions, ref remaining, cancellation, context) && Safe(conditional.WhenTrue, factory, definitions, ref remaining, cancellation, context) &&
                    Safe(conditional.WhenFalse, factory, definitions, ref remaining, cancellation, context);
            case IrBinaryTerm binary:
                var admitted = binary.Operator is IrBinaryOperator.Add or IrBinaryOperator.Subtract or IrBinaryOperator.Multiply or
                    IrBinaryOperator.AndAlso or IrBinaryOperator.OrElse or IrBinaryOperator.Equal or IrBinaryOperator.NotEqual or
                    IrBinaryOperator.LessThan or IrBinaryOperator.LessThanOrEqual or IrBinaryOperator.GreaterThan or IrBinaryOperator.GreaterThanOrEqual or
                    IrBinaryOperator.BitwiseAnd or IrBinaryOperator.BitwiseOr or IrBinaryOperator.BitwiseXor or IrBinaryOperator.ShiftLeft or IrBinaryOperator.ShiftRight;
                if (binary.Operator is IrBinaryOperator.Divide or IrBinaryOperator.Remainder)
                { admitted = Number(binary.Right, factory, definitions, ref remaining, cancellation, 0, context) is { } divisor && divisor > 0; }
                return admitted && Safe(binary.Left, factory, definitions, ref remaining, cancellation, context) && Safe(binary.Right, factory, definitions, ref remaining, cancellation, context);
            default:
                return false;
        }
    }

    private static BigInteger? Number(IrTerm term, IrFactory factory, Dictionary<IrVarId, IrTerm> definitions,
        ref int remaining, CancellationToken cancellation, int depth = 0, DefinitionContext? context = null)
    {
        term = ArgumentNullGuard.NotNull(term, nameof(term));
        factory = ArgumentNullGuard.NotNull(factory, nameof(factory));
        definitions = ArgumentNullGuard.NotNull(definitions, nameof(definitions));
        cancellation.ThrowIfCancellationRequested();
        if (--remaining < 0 || depth >= 32)
        { return null; }
        if (term is IrIntegerTerm literal)
        { return literal.Integer.NumericValue; }
        if (term is IrVariableTerm variable && TryGetActiveDefinition(variable.Variable, context, definitions, ref remaining, cancellation, out var value, out var site))
        { return Number(value, factory, definitions, ref remaining, cancellation, depth + 1, context?.At(site)); }
        if (term is IrCastTerm cast && factory.GetTypeInfo(cast.Type) is { Kind: IrTypeKind.Integer } target && SmtNativeUtilities.IsSupportedBitVectorWidth(target.Width) &&
            Number(cast.Operand, factory, definitions, ref remaining, cancellation, depth + 1, context) is { } number)
        {
            var minimum = target.Signed ? -(BigInteger.One << (target.Width - 1)) : BigInteger.Zero;
            var maximum = (BigInteger.One << (target.Width - (target.Signed ? 1 : 0))) - 1;
            if (number >= minimum && number <= maximum)
            { return number; }
        }
        return null;
    }

    private static bool Nonnegative(IrTerm term, IrFactory factory, Dictionary<IrVarId, IrTerm> definitions, HashSet<IrVarId> nonnegative,
        ref int remaining, CancellationToken cancellation, int depth = 0, DefinitionContext? context = null)
    {
        term = ArgumentNullGuard.NotNull(term, nameof(term));
        factory = ArgumentNullGuard.NotNull(factory, nameof(factory));
        definitions = ArgumentNullGuard.NotNull(definitions, nameof(definitions));
        nonnegative = ArgumentNullGuard.NotNull(nonnegative, nameof(nonnegative));
        cancellation.ThrowIfCancellationRequested();
        if (--remaining < 0 || depth >= 32)
        { return false; }
        if (Number(term, factory, definitions, ref remaining, cancellation, 0, context) is { } value)
        { return value >= 0; }
        return term is IrVariableTerm variable && (nonnegative.Contains(variable.Variable) ||
            TryGetActiveDefinition(variable.Variable, context, definitions, ref remaining, cancellation, out var definition, out var site) &&
            Nonnegative(definition, factory, definitions, nonnegative, ref remaining, cancellation, depth + 1, context?.At(site)));
    }

    private static bool? Boolean(IrTerm term, IrFactory factory, Dictionary<IrVarId, IrTerm> definitions, HashSet<IrVarId> nonnegative,
        ref int remaining, CancellationToken cancellation, int depth = 0)
    {
        return EvaluateBoolean(term, factory, definitions, nonnegative, ref remaining, cancellation, depth, null);
    }

    private static bool? EvaluateBoolean(IrTerm term, IrFactory factory, Dictionary<IrVarId, IrTerm> definitions, HashSet<IrVarId> nonnegative,
        ref int remaining, CancellationToken cancellation, int depth, DefinitionContext? context)
    {
        term = ArgumentNullGuard.NotNull(term, nameof(term));
        factory = ArgumentNullGuard.NotNull(factory, nameof(factory));
        definitions = ArgumentNullGuard.NotNull(definitions, nameof(definitions));
        nonnegative = ArgumentNullGuard.NotNull(nonnegative, nameof(nonnegative));
        cancellation.ThrowIfCancellationRequested();
        if (--remaining < 0 || depth >= 32)
        { return null; }
        if (term is IrBooleanTerm literal)
        { return literal.Value; }
        if (term is IrVariableTerm variable && TryGetActiveDefinition(variable.Variable, context, definitions, ref remaining, cancellation, out var value, out var site))
        { return EvaluateBoolean(value, factory, definitions, nonnegative, ref remaining, cancellation, depth + 1, context?.At(site)); }
        if (term is IrUnaryTerm { Operator: IrUnaryOperator.Not } negate)
        { return !EvaluateBoolean(negate.Operand, factory, definitions, nonnegative, ref remaining, cancellation, depth + 1, context); }
        if (term is not IrBinaryTerm binary)
        { return null; }
        if (binary.Operator is IrBinaryOperator.AndAlso or IrBinaryOperator.OrElse)
        {
            var left = EvaluateBoolean(binary.Left, factory, definitions, nonnegative, ref remaining, cancellation, depth + 1, context);
            var right = EvaluateBoolean(binary.Right, factory, definitions, nonnegative, ref remaining, cancellation, depth + 1, context);
            return binary.Operator == IrBinaryOperator.AndAlso
                ? left == false || right == false ? false : left == true && right == true ? true : null
                : left == true || right == true ? true : left == false && right == false ? false : null;
        }
        if (Number(binary.Right, factory, definitions, ref remaining, cancellation, 0, context) is { } limit && limit <= 0 &&
            Nonnegative(binary.Left, factory, definitions, nonnegative, ref remaining, cancellation, 0, context))
        {
            if (binary.Operator == IrBinaryOperator.LessThan)
            { return false; }
            if (binary.Operator == IrBinaryOperator.GreaterThanOrEqual)
            { return true; }
        }
        if (Number(binary.Left, factory, definitions, ref remaining, cancellation, 0, context) is not { } first ||
            Number(binary.Right, factory, definitions, ref remaining, cancellation, 0, context) is not { } second)
        { return null; }
        return binary.Operator switch
        {
            IrBinaryOperator.Equal => first == second,
            IrBinaryOperator.NotEqual => first != second,
            IrBinaryOperator.LessThan => first < second,
            IrBinaryOperator.LessThanOrEqual => first <= second,
            IrBinaryOperator.GreaterThan => first > second,
            IrBinaryOperator.GreaterThanOrEqual => first >= second,
            _ => null
        };
    }

    private sealed class DefinitionContext(IrProgram program, Dictionary<IrVarId, (IrBlockId Block, int Index)> locations,
        Dictionary<(IrBlockId, IrBlockId), bool> dominance, (IrBlockId Block, int Index) useSite)
    {
        internal IrProgram Program { get; } = program;
        internal Dictionary<IrVarId, (IrBlockId Block, int Index)> Locations { get; } = locations;
        internal Dictionary<(IrBlockId, IrBlockId), bool> Dominance { get; } = dominance;
        internal (IrBlockId Block, int Index) UseSite { get; } = useSite;

        internal DefinitionContext? At((IrBlockId Block, int Index)? site)
        { return site is { } next ? new(Program, Locations, Dominance, next) : null; }
    }

    private static bool TryGetActiveDefinition(IrVarId variable, DefinitionContext? context,
        Dictionary<IrVarId, IrTerm> definitions, ref int remaining, CancellationToken cancellation,
        out IrTerm value, out (IrBlockId Block, int Index)? definitionSite)
    {
        if (!definitions.TryGetValue(variable, out value!))
        {
            definitionSite = null;
            return false;
        }
        if (context is null)
        {
            definitionSite = null;
            return true;
        }
        if (!context.Locations.TryGetValue(variable, out var definedAt))
        {
            definitionSite = null;
            return false;
        }
        var use = context.UseSite;
        var available = definedAt.Block == use.Block
            ? definedAt.Index < use.Index
            : Dominates(context.Program, definedAt.Block, use.Block, context.Dominance, ref remaining, cancellation);
        if (!available)
        {
            definitionSite = null;
            return false;
        }
        definitionSite = definedAt;
        return true;
    }

    private static bool Dominates(IrProgram ir, IrBlockId dominator, IrBlockId target,
        Dictionary<(IrBlockId, IrBlockId), bool> cache, ref int remaining, CancellationToken cancellation)
    {
        if (dominator == target || dominator == ir.Entry)
        { return true; }
        if (cache.TryGetValue((dominator, target), out var cached))
        { return cached; }
        var pending = new Stack<IrBlockId>();
        var visited = new HashSet<IrBlockId>();
        pending.Push(ir.Entry);
        var dominates = true;
        while (pending.Count != 0)
        {
            cancellation.ThrowIfCancellationRequested();
            if (--remaining < 0)
            { return false; }
            var block = pending.Pop();
            if (block == dominator || !visited.Add(block))
            { continue; }
            if (block == target)
            { dominates = false; break; }
            if (IrInstructionFacts.TryGetSuccessors(ir.GetBlock(block).Terminator) is not { } successors)
            { dominates = false; break; }
            if (successors.First is { } first)
            { pending.Push(first); }
            if (successors.Second is { } second)
            { pending.Push(second); }
        }
        cache[(dominator, target)] = dominates;
        return dominates;
    }
}
