using SharpProof.Dataflow;

namespace SharpProof.Analyzer;

// Keep a strict upper relation to the length of an array separately from
// the scalar interval. The interval widens on back edges, while an explicit
// guard can re-establish the relation at every entry to the loop body.
internal static class RoutineArrayAnalysis
{
    private sealed class State
    {
        internal Dictionary<ISymbol, IntervalValue> Ranges { get; } = new(SymbolEqualityComparer.Default);
        internal Dictionary<ISymbol, HashSet<ISymbol>> BelowLength { get; } = new(SymbolEqualityComparer.Default);
        // Only track fresh reference arrays. A missing slot still contains
        // the allocation's default null until an alias or an unknown write.
        private readonly Dictionary<ISymbol, Dictionary<int, NullnessValue>> _slots = new(SymbolEqualityComparer.Default);

        internal State Copy()
        {
            var copy = new State();
            foreach (var pair in Ranges)
            { copy.Ranges.Add(pair.Key, pair.Value); }
            foreach (var pair in BelowLength)
            { copy.BelowLength.Add(pair.Key, new(pair.Value, SymbolEqualityComparer.Default)); }
            foreach (var pair in _slots)
            { copy._slots.Add(pair.Key, new(pair.Value)); }
            return copy;
        }

        internal bool Merge(State incoming, bool widen)
        {
            incoming = ArgumentNullGuard.NotNull(incoming, nameof(incoming));
            var changed = false;
            foreach (var symbol in Ranges.Keys.ToArray())
            {
                if (!incoming.Ranges.TryGetValue(symbol, out var range))
                { changed |= Ranges.Remove(symbol); continue; }
                var prior = Ranges[symbol];
                var joined = IntervalDomain.Instance.Join(prior, range);
                var next = widen ? IntervalDomain.Instance.Widen(prior, joined) : joined;
                if (!prior.Equals(next))
                { Ranges[symbol] = next; changed = true; }
            }
            foreach (var pair in BelowLength)
            {
                var count = pair.Value.Count;
                if (incoming.BelowLength.TryGetValue(pair.Key, out var arrays))
                { pair.Value.IntersectWith(arrays); }
                else
                { pair.Value.Clear(); }
                changed |= count != pair.Value.Count;
            }
            foreach (var array in _slots.Keys.ToArray())
            {
                if (!incoming._slots.TryGetValue(array, out var other))
                { changed |= _slots.Remove(array); continue; }
                var slots = _slots[array];
                foreach (var index in slots.Keys.Concat(other.Keys).Distinct().ToArray())
                {
                    var prior = Slot(slots, index);
                    var joined = NullnessDomain.Instance.Join(prior, Slot(other, index));
                    if (prior != joined)
                    { slots[index] = joined; changed = true; }
                }
            }
            return changed;
        }

        internal void Forget(ISymbol symbol)
        {
            symbol = ArgumentNullGuard.NotNull(symbol, nameof(symbol));
            Ranges.Remove(symbol);
            _slots.Remove(symbol);
            BelowLength.Remove(symbol);
            foreach (var arrays in BelowLength.Values)
            { arrays.Remove(symbol); }
        }

        internal void Allocate(ISymbol array, IArrayCreationOperation creation)
        {
            array = ArgumentNullGuard.NotNull(array, nameof(array));
            creation = ArgumentNullGuard.NotNull(creation, nameof(creation));
            if (creation.Type is not IArrayTypeSymbol { Rank: 1, ElementType.IsReferenceType: true } ||
                creation.Initializer is { ElementValues.Length: > 64 })
            { return; }
            var slots = new Dictionary<int, NullnessValue>();
            if (creation.Initializer is { } initializer)
            {
                for (var i = 0; i < initializer.ElementValues.Length; i++)
                { slots.Add(i, Nullness(initializer.ElementValues[i])); }
            }
            _slots.Add(array, slots);
        }

        private static NullnessValue Nullness(IOperation value)
        {
            value = ArgumentNullGuard.NotNull(value, nameof(value));
            if (value.ConstantValue is { HasValue: true, Value: null } || value is IDefaultValueOperation)
            { return NullnessValue.Null; }
            return value.ConstantValue is { HasValue: true, Value: not null } ||
                value is IObjectCreationOperation or IArrayCreationOperation or IInstanceReferenceOperation
                ? NullnessValue.NonNull : NullnessValue.MaybeNull;
        }

        internal void Escape(ISymbol array)
        {
            array = ArgumentNullGuard.NotNull(array, nameof(array));
            _slots.Remove(array);
        }

        internal void Write(IArrayElementReferenceOperation element, IOperation value)
        {
            element = ArgumentNullGuard.NotNull(element, nameof(element));
            value = ArgumentNullGuard.NotNull(value, nameof(value));
            if (Symbol(element.ArrayReference) is not { } array || !_slots.TryGetValue(array, out var slots))
            { return; }
            if (element.Indices[0].ConstantValue.Value is not int index || slots.Count >= 64)
            { _slots.Remove(array); return; }
            slots[index] = Nullness(value);
        }

        internal NullnessValue Read(IArrayElementReferenceOperation element)
        {
            element = ArgumentNullGuard.NotNull(element, nameof(element));
            if (Symbol(element.ArrayReference) is not { } array || !_slots.TryGetValue(array, out var slots) ||
                element.Indices[0].ConstantValue.Value is not int index)
            { return NullnessValue.MaybeNull; }
            return Slot(slots, index);
        }

        private static NullnessValue Slot(Dictionary<int, NullnessValue> slots, int index)
        {
            slots = ArgumentNullGuard.NotNull(slots, nameof(slots));
            return slots.TryGetValue(index, out var value) ? value : NullnessValue.Null;
        }

        internal IntervalValue Range(IOperation value)
        {
            value = ArgumentNullGuard.NotNull(value, nameof(value));
            if (value.ConstantValue is { HasValue: true, Value: int constant })
            { return IntervalValue.Constant(constant); }
            if (Symbol(value) is { } symbol && Ranges.TryGetValue(symbol, out var range))
            { return range; }
            if (value is IPropertyReferenceOperation { Property.Name: "Length", Instance: { Type: IArrayTypeSymbol } instance })
            { return Length(instance); }
            if (value is IBinaryOperation { OperatorMethod: null, IsLifted: false, Type.SpecialType: SpecialType.System_Int32 } binary &&
                binary.OperatorKind is BinaryOperatorKind.Add or BinaryOperatorKind.Subtract or BinaryOperatorKind.IntegerDivide or BinaryOperatorKind.Divide &&
                binary.LeftOperand.Type?.SpecialType == SpecialType.System_Int32 &&
                binary.RightOperand.Type?.SpecialType == SpecialType.System_Int32)
            {
                return IntegerRange(binary.OperatorKind, Range(binary.LeftOperand), Range(binary.RightOperand));
            }
            if (value.Language == LanguageNames.VisualBasic &&
                value is IConversionOperation { OperatorMethod: null, Type.SpecialType: SpecialType.System_Int32 } conversion &&
                conversion.Operand is IBinaryOperation { OperatorMethod: null, IsLifted: false, OperatorKind: BinaryOperatorKind.Divide } division &&
                division.Type?.SpecialType == SpecialType.System_Double &&
                division.LeftOperand is IConversionOperation { OperatorMethod: null, Operand.Type.SpecialType: SpecialType.System_Int32 } numerator &&
                division.RightOperand.ConstantValue is { HasValue: true, Value: double denominator } &&
                denominator != 0 && !double.IsNaN(denominator) &&
                Range(numerator.Operand) is { LowerBound: { } min, UpperBound: { } max })
            {
                // VB / converts Int32 to Double before division. CInt then
                // rounds midpoint ties to even. Both steps are monotone for
                // a fixed positive divisor and reverse order for a negative one.
                var first = Math.Round(min / denominator, MidpointRounding.ToEven);
                var last = Math.Round(max / denominator, MidpointRounding.ToEven);
                if (Math.Min(first, last) >= int.MinValue && Math.Max(first, last) <= int.MaxValue)
                { return IntervalValue.Range((long)Math.Min(first, last), (long)Math.Max(first, last)); }
            }
            return IntervalValue.Range(int.MinValue, int.MaxValue);
        }

        private static IntervalValue IntegerRange(BinaryOperatorKind kind, IntervalValue left, IntervalValue right)
        {
            var full = IntervalValue.Range(int.MinValue, int.MaxValue);
            if (left is not { LowerBound: { } low, UpperBound: { } high } ||
                right is not { LowerBound: { } min, UpperBound: { } max })
            { return full; }
            long first;
            long last;
            if (kind == BinaryOperatorKind.Add)
            { first = low + min; last = high + max; }
            else if (kind == BinaryOperatorKind.Subtract)
            { first = low - max; last = high - min; }
            else
            {
                if (min != max || min == 0)
                { return full; }
                first = low / min;
                last = high / min;
            }
            var lower = Math.Min(first, last);
            var upper = Math.Max(first, last);
            return lower < int.MinValue || upper > int.MaxValue ? full : IntervalValue.Range(lower, upper);
        }

        internal IntervalValue Length(IOperation array)
        {
            array = ArgumentNullGuard.NotNull(array, nameof(array));
            if (array is IArrayCreationOperation { DimensionSizes.Length: 1 } creation &&
                creation.DimensionSizes[0].ConstantValue is { HasValue: true, Value: int length } && length >= 0)
            { return IntervalValue.Constant(length); }
            if (Symbol(array) is { } symbol && Ranges.TryGetValue(symbol, out var known))
            { return known; }
            return IntervalValue.Range(0, int.MaxValue);
        }

        internal void Guard(IOperation condition, bool taken)
        {
            condition = ArgumentNullGuard.NotNull(condition, nameof(condition));
            condition = NullObligationDiagnostics.UnwrapGuard(condition, ref taken);
            if (condition is not IBinaryOperation { OperatorMethod: null, IsLifted: false } comparison ||
                comparison.LeftOperand.Type?.SpecialType != SpecialType.System_Int32 ||
                comparison.RightOperand.Type?.SpecialType != SpecialType.System_Int32)
            { return; }
            var left = comparison.LeftOperand;
            var right = comparison.RightOperand;
            var kind = comparison.OperatorKind;
            if (!taken)
            {
                kind = kind switch
                {
                    BinaryOperatorKind.LessThan => BinaryOperatorKind.GreaterThanOrEqual,
                    BinaryOperatorKind.LessThanOrEqual => BinaryOperatorKind.GreaterThan,
                    BinaryOperatorKind.GreaterThan => BinaryOperatorKind.LessThanOrEqual,
                    BinaryOperatorKind.GreaterThanOrEqual => BinaryOperatorKind.LessThan,
                    _ => BinaryOperatorKind.None
                };
            }
            if (kind is BinaryOperatorKind.GreaterThan or BinaryOperatorKind.GreaterThanOrEqual)
            {
                (left, right) = (right, left);
                kind = kind == BinaryOperatorKind.GreaterThan ? BinaryOperatorKind.LessThan : BinaryOperatorKind.LessThanOrEqual;
            }
            if (kind is not (BinaryOperatorKind.LessThan or BinaryOperatorKind.LessThanOrEqual))
            { return; }
            var offset = kind == BinaryOperatorKind.LessThan ? 1 : 0;
            var lower = Range(left);
            var upper = Range(right);
            if (Symbol(left) is { } index && upper.UpperBound is { } max)
            {
                Ranges[index] = IntervalDomain.Instance.AssumeAtMost(lower, max - offset);
                if (offset == 1 && right is IPropertyReferenceOperation { Property.Name: "Length", Instance.Type: IArrayTypeSymbol } length &&
                    Symbol(length.Instance) is { } array)
                {
                    if (!BelowLength.TryGetValue(index, out var arrays))
                    { BelowLength.Add(index, arrays = new(SymbolEqualityComparer.Default)); }
                    arrays.Add(array);
                }
            }
            if (Symbol(right) is { } bounded && lower.LowerBound is { } min)
            { Ranges[bounded] = IntervalDomain.Instance.AssumeAtLeast(upper, min + offset); }
        }

        internal string Classify(IArrayElementReferenceOperation element)
        {
            element = ArgumentNullGuard.NotNull(element, nameof(element));
            var index = Range(element.Indices[0]);
            var length = Length(element.ArrayReference);
            if (index.IsBottom || length.IsBottom)
            { return "Unknown"; }
            if (index.UpperBound < 0 || index.LowerBound >= length.UpperBound)
            { return "Refuted"; }
            if (index.LowerBound >= 0 && (index.UpperBound < length.LowerBound ||
                Symbol(element.Indices[0]) is { } variable && Symbol(element.ArrayReference) is { } array &&
                BelowLength.TryGetValue(variable, out var arrays) && arrays.Contains(array)))
            { return "Proven"; }
            return "Unknown";
        }
    }

    internal static void Analyze(OperationBlockAnalysisContext context)
    {
        RepositoryParameterGuard.RequireInitialized(context.Equals(default(OperationBlockAnalysisContext)), nameof(context), "Value must be initialized.");
        foreach (var root in context.OperationBlocks)
        {
            if (!root.DescendantsAndSelf().OfType<IArrayElementReferenceOperation>().Any(Supported) ||
                AnalyzerGeneratedCodePolicy.IsGenerated(context.OwningSymbol, root.Syntax.SyntaxTree, context.Compilation, context.CancellationToken))
            { continue; }
            var graph = context.GetControlFlowGraph(root);
            var states = new State?[graph.Blocks.Length];
            var queue = new Queue<BasicBlock>();
            states[0] = new State();
            queue.Enqueue(graph.Blocks[0]);
            while (queue.Count != 0)
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                var block = queue.Dequeue();
                var state = states[block.Ordinal]!.Copy();
                Transfer(block, state, context, report: false);
                Propagate(block.FallThroughSuccessor);
                Propagate(block.ConditionalSuccessor);

                void Propagate(ControlFlowBranch? edge)
                {
                    if (edge?.Destination is not { IsReachable: true } target)
                    { return; }
                    var next = state.Copy();
                    if (block.ConditionKind != ControlFlowConditionKind.None && block.BranchValue is { } guard)
                    { next.Guard(guard, edge.IsConditionalSuccessor == (block.ConditionKind == ControlFlowConditionKind.WhenTrue)); }
                    if (states[target.Ordinal] is not { } entry)
                    { states[target.Ordinal] = next; }
                    else if (!entry.Merge(next, target.Ordinal <= block.Ordinal))
                    { return; }
                    queue.Enqueue(target);
                }
            }
            foreach (var block in graph.Blocks)
            {
                if (states[block.Ordinal] is { } state)
                { Transfer(block, state.Copy(), context, report: true); }
            }
        }
    }

    private static bool Supported(IArrayElementReferenceOperation element)
    {
        element = ArgumentNullGuard.NotNull(element, nameof(element));
        return element.Indices.Length == 1 && element.Indices[0].Type?.SpecialType == SpecialType.System_Int32 &&
            element.ArrayReference.Type is IArrayTypeSymbol { Rank: 1 } && Symbol(element.ArrayReference) != null;
    }

    private static void Transfer(BasicBlock block, State state, OperationBlockAnalysisContext context, bool report)
    {
        block = ArgumentNullGuard.NotNull(block, nameof(block));
        state = ArgumentNullGuard.NotNull(state, nameof(state));
        RepositoryParameterGuard.RequireInitialized(context.Equals(default(OperationBlockAnalysisContext)), nameof(context), "Value must be initialized.");
        foreach (var operation in block.Operations)
        { Visit(operation, state, context, report); }
        if (block.BranchValue is { } branch)
        { Visit(branch, state, context, report); }
    }

    private static void Visit(IOperation operation, State state, OperationBlockAnalysisContext context, bool report)
    {
        operation = ArgumentNullGuard.NotNull(operation, nameof(operation));
        state = ArgumentNullGuard.NotNull(state, nameof(state));
        RepositoryParameterGuard.RequireInitialized(context.Equals(default(OperationBlockAnalysisContext)), nameof(context), "Value must be initialized.");
        context.CancellationToken.ThrowIfCancellationRequested();
        foreach (var child in operation.ChildOperations)
        { Visit(child, state, context, report); }
        if (operation.Type is IArrayTypeSymbol && Symbol(operation) is { } array &&
            operation.Parent is not (IArrayElementReferenceOperation or IPropertyReferenceOperation) &&
            !(operation.Parent is ISimpleAssignmentOperation assignmentTarget && ReferenceEquals(assignmentTarget.Target, operation)))
        { state.Escape(array); }
        if (operation is ISimpleAssignmentOperation assignment && Symbol(assignment.Target) is { } target)
        {
            var range = assignment.Target.Type is IArrayTypeSymbol ? state.Length(assignment.Value) : state.Range(assignment.Value);
            state.Forget(target);
            if (assignment.Value is IArrayCreationOperation creation)
            { state.Allocate(target, creation); }
            if (assignment.Target.Type is IArrayTypeSymbol || assignment.Target.Type?.SpecialType == SpecialType.System_Int32)
            { state.Ranges[target] = range; }
        }
        else if (operation is ISimpleAssignmentOperation { Target: IArrayElementReferenceOperation slot } write && Supported(slot))
        { state.Write(slot, write.Value); }
        else if (operation is IIncrementOrDecrementOperation increment && Symbol(increment.Target) is { } counter)
        {
            var range = state.Range(increment.Target);
            state.Forget(counter);
            if (increment.Kind == OperationKind.Increment && range.UpperBound < int.MaxValue && range.LowerBound >= int.MinValue)
            { state.Ranges[counter] = IntervalValue.Range(range.LowerBound + 1, range.UpperBound + 1); }
        }
        else if (operation is ICompoundAssignmentOperation compound && Symbol(compound.Target) is { } modified)
        { state.Forget(modified); }
        else if (operation is IArgumentOperation { Parameter.RefKind: RefKind.Ref or RefKind.Out } argument &&
            Symbol(argument.Value) is { } passed)
        { state.Forget(passed); }
        else if (operation is IArrayElementReferenceOperation { Parent: IArgumentOperation { Parameter.RefKind: RefKind.Ref or RefKind.Out } }
            reference && Symbol(reference.ArrayReference) is { } escaped)
        { state.Escape(escaped); }
        else if (report && operation is IArrayElementReferenceOperation element && Supported(element))
        {
            var status = state.Classify(element);
            if (status == "Proven")
            {
                if (element.Type is { IsReferenceType: true, NullableAnnotation: NullableAnnotation.NotAnnotated } &&
                    element.Parent is not IArgumentOperation { Parameter.RefKind: RefKind.Out } &&
                    !(element.Parent is ISimpleAssignmentOperation set && ReferenceEquals(set.Target, element)) &&
                    state.Read(element) is var value && value != NullnessValue.NonNull)
                {
                    var knownNull = value == NullnessValue.Null;
                    var evidence = ImmutableDictionary<string, string?>.Empty.Add("Reason", knownNull ? "NullValue" : "NonNullUnproved")
                        .Add("Status", knownNull ? "Refuted" : "Unknown");
                    context.ReportDiagnostic(Diagnostic.Create(NullObligationDiagnostics.Rule, element.Syntax.GetLocation(), evidence,
                        knownNull ? "The value is null" : "Cannot prove that the value is non-null"));
                }
                return;
            }
            var reason = status == "Refuted" ? "ArrayIndexOutOfRange" : "ArrayBoundsUnproved";
            var range = state.Range(element.Indices[0]);
            var properties = ImmutableDictionary<string, string?>.Empty.Add("Status", status).Add("Reason", reason)
                .Add("Lower", range.LowerBound?.ToString(CultureInfo.InvariantCulture))
                .Add("Upper", range.UpperBound?.ToString(CultureInfo.InvariantCulture));
            context.ReportDiagnostic(Diagnostic.Create(NullObligationDiagnostics.BoundsRule, element.Syntax.GetLocation(), properties, reason));
        }
    }

    private static ISymbol? Symbol(IOperation? value)
    {
        return value switch
        {
            ILocalReferenceOperation { Local.RefKind: RefKind.None } local => local.Local,
            IParameterReferenceOperation { Parameter.RefKind: RefKind.None } parameter => parameter.Parameter,
            _ => null
        };
    }
}
