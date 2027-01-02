using System.Numerics;

namespace SharpProof.Compiler.Semantics;

internal sealed partial class ResourceBoundsAnalysis
{
    private readonly record struct LoopGuard(IBinaryOperation Condition, ILocalSymbol Counter, bool Increasing, Bound Comparison, BigInteger? Lower);

    private readonly record struct CounterLoop(ILocalSymbol Counter, Bound Envelope, ResourceLoopRank Rank, Bound Count, ImmutableArray<IOperation> Body);

    private Cost Loop(IOperation? guard, ImmutableArray<IOperation> operations, int depth)
    {
        if (guard is IBinaryOperation { OperatorMethod: null, OperatorKind: BinaryOperatorKind.ConditionalOr } phases)
        { return PhasedLoop(operations, phases, depth); }
        if (!TryReadLoopGuard(guard, out var parsedGuard, out var error) ||
            !TryBuildLoopPhase(parsedGuard, operations, out var loop, out error))
        { return Unknown(error!); }
        ForgetLocalProgress(loop.Counter);
        return ScalePhase(loop, depth, allowCredit: true);
    }

    private Cost PhasedLoop(ImmutableArray<IOperation> operations, IBinaryOperation condition, int depth)
    {
        condition = ArgumentNullGuard.NotNull(condition, nameof(condition));
        if (!TryReadLoopGuard(condition.LeftOperand, out var leftGuard, out _, requireProgress: false) ||
            !TryReadLoopGuard(condition.RightOperand, out var rightGuard, out _, requireProgress: false) ||
            SymbolEqualityComparer.Default.Equals(leftGuard.Counter, rightGuard.Counter))
        { return Unknown("UnsupportedPhaseGuard"); }
        if (operations.Length != 1 || operations[0] is not IConditionalOperation { WhenFalse: { } otherwise } select ||
            !SameLoopGuard(select.Condition, leftGuard.Condition))
        { return Unknown("UnsupportedPhaseSelection"); }
        if (!TryBuildLoopPhase(leftGuard, BodyOperations(select.WhenTrue), out var left, out var reason) ||
            !TryBuildLoopPhase(rightGuard, BodyOperations(otherwise), out var right, out reason))
        { return Unknown(reason!); }
        ForgetLocalProgress(left.Counter);
        ForgetLocalProgress(right.Counter);
        if (ScanWrittenLocals(left.Body, right.Counter) || ScanWrittenLocals(right.Body, left.Counter))
        { return Unknown("UnstableInputOrCounter"); }
        var leftCost = ScalePhase(left, depth);
        return _unknown is not null ? Cost.Zero : leftCost.Add(ScalePhase(right, depth));
    }

    private Cost ScalePhase(CounterLoop phase, int depth, bool allowCredit = false)
    {
        _counters.Add(phase.Counter, CounterEnvelope(phase.Envelope));
        try
        {
            if (allowCredit && CreditLoop(phase.Body, phase.Rank, phase.Count, depth) is { } accounted)
            { return accounted; }
            if (allowCredit)
            { ScanWrittenLocals(phase.Body); }
            var body = Sequence(phase.Body, depth + 1);
            return _unknown is not null ? Cost.Zero : body.Scale(phase.Count, phase.Rank, ResourceRepeatKind.Loop);
        }
        finally
        { _counters.Remove(phase.Counter); }
    }

    private bool ScanWrittenLocals(ImmutableArray<IOperation> body, ILocalSymbol? forbidden = null)
    {
        var hit = false;
        foreach (var operation in body.SelectMany(static part => part.DescendantsAndSelf()))
        {
            _cancellation.ThrowIfCancellationRequested();
            if ((operation switch
                {
                    IAssignmentOperation assignment => assignment.Target,
                    IIncrementOrDecrementOperation update => update.Target,
                    _ => null
                }) is ILocalReferenceOperation written)
            {
                ForgetLocalProgress(written.Local);
                hit |= forbidden is not null && SymbolEqualityComparer.Default.Equals(written.Local, forbidden);
            }
        }
        return hit;
    }

    private bool TryReadLoopGuard(IOperation? guard, out LoopGuard parsed, out string? error, bool requireProgress = true)
    {
        if (guard is not IBinaryOperation { OperatorMethod: null } condition ||
            condition.OperatorKind is not (BinaryOperatorKind.LessThan or BinaryOperatorKind.GreaterThan) ||
            condition.LeftOperand is not ILocalReferenceOperation counter ||
            counter.Local.RefKind != RefKind.None || !IsCounterInteger(counter.Local.Type.SpecialType))
        { parsed = default; error = "UnsupportedLoop"; return false; }
        if (requireProgress && !_localProgress.ContainsKey(counter.Local))
        { parsed = default; error = "UnprovedLoopProgress"; return false; }
        var increasing = condition.OperatorKind == BinaryOperatorKind.LessThan;
        var comparison = Size(condition.RightOperand);
        var lower = IntegerConstant(condition.RightOperand);
        if (comparison is null || !increasing && (lower is null || lower.Value < 0))
        { parsed = default; error = "UnsupportedLoopBound"; return false; }
        parsed = new(condition, counter.Local, increasing, comparison, lower);
        error = null;
        return true;
    }

    private bool TryBuildLoopPhase(LoopGuard guard, ImmutableArray<IOperation> operations, out CounterLoop phase, out string? error)
    {
        phase = default;
        var stepOperation = LastStepOperation(operations);
        if (!_localProgress.TryGetValue(guard.Counter, out var initial) ||
            stepOperation is null || !TryParseLoopStep(stepOperation, out var step) ||
            step.Target is not ILocalReferenceOperation local || !SymbolEqualityComparer.Default.Equals(local.Local, guard.Counter))
        { error = "UnprovedLoopProgress"; return false; }
        var start = _localInitialConstants.TryGetValue(guard.Counter, out var constant) ? constant : (BigInteger?)null;
        if (!TryBuildLoopRank(guard.Increasing, initial, guard.Comparison, start, guard.Lower,
                guard.Counter.Type.SpecialType, step.Kind, step.Amount, step.CheckedStep, out var rank, out var count, out var envelope, out error))
        { return false; }
        phase = new(guard.Counter, envelope, rank, count, operations.RemoveAt(operations.Length - 1));
        return true;
    }

    private bool TryBuildLoopRank(bool increasing, Bound initial, Bound comparison, BigInteger? start, BigInteger? lower,
        SpecialType type, BinaryOperatorKind kind, BigInteger amount, bool checkedStep,
        out ResourceLoopRank rank, out Bound count, out Bound envelope, out string? error)
    {
        rank = null!;
        count = envelope = null!;
        var maximum = CounterIntegerMaximum(type);
        if (amount <= 0 || amount > maximum)
        { error = "UnprovedLoopProgress"; return false; }
        if (increasing && kind is BinaryOperatorKind.Add or BinaryOperatorKind.Multiply)
        {
            if (start is null || start.Value < 0)
            { error = "UnsupportedLoopStart"; return false; }
            if (!checkedStep && (comparison.Maximum is not { } limit ||
                (kind == BinaryOperatorKind.Add ? limit - 1 + amount > maximum : (limit - 1) * amount > maximum)))
            { error = "LoopCounterMayOverflow"; return false; }
            if (kind == BinaryOperatorKind.Multiply && (start != 1 || amount <= 1))
            { error = "UnprovedLoopProgress"; return false; }
            count = kind == BinaryOperatorKind.Add ? DivideCeiling(Difference(comparison, start.Value), amount)
                : GeometricCount(comparison, amount, descending: false);
            envelope = comparison;
        }
        else if (!increasing && kind is BinaryOperatorKind.Subtract or BinaryOperatorKind.Divide)
        {
            if (kind == BinaryOperatorKind.Divide && (lower != 0 || amount <= 1))
            { error = "UnprovedLoopProgress"; return false; }
            count = kind == BinaryOperatorKind.Subtract ? DivideCeiling(Difference(initial, lower!.Value), amount)
                : GeometricCount(initial, amount, descending: true);
            envelope = initial;
        }
        else
        { error = "UnprovedLoopProgress"; return false; }
        rank = new(LoopRankKind(kind), initial.Expression, comparison.Expression, amount, CounterIntegerWidth(type), checkedStep, initial.Lower, comparison.Lower);
        error = null;
        return true;
    }

    private static bool SameLoopGuard(IOperation candidate, IBinaryOperation expected)
    {
        return candidate is IBinaryOperation { OperatorMethod: null, LeftOperand: ILocalReferenceOperation actualCounter } actual &&
            actual.OperatorKind == expected.OperatorKind &&
            SymbolEqualityComparer.Default.Equals(actualCounter.Local, ((ILocalReferenceOperation)expected.LeftOperand).Local) &&
            SameBoundOperand(actual.RightOperand, expected.RightOperand);
    }

    private static bool SameBoundOperand(IOperation left, IOperation right)
    {
        if (IntegerConstant(left) is { } a && IntegerConstant(right) is { } b)
        { return a == b; }
        return (left, right) switch
        {
            (IParameterReferenceOperation x, IParameterReferenceOperation y) => SymbolEqualityComparer.Default.Equals(x.Parameter, y.Parameter),
            (ILocalReferenceOperation x, ILocalReferenceOperation y) => SymbolEqualityComparer.Default.Equals(x.Local, y.Local),
            (IPropertyReferenceOperation { Instance: { } xi } x, IPropertyReferenceOperation { Instance: { } yi } y) =>
                IsSequenceLength(x) && IsSequenceLength(y) && SameBoundOperand(xi, yi),
            (IConversionOperation { Conversion: { IsNumeric: true, IsUserDefined: false }, Type.SpecialType: SpecialType.System_Int64, Operand.Type.SpecialType: SpecialType.System_Int32 } x,
             IConversionOperation { Conversion: { IsNumeric: true, IsUserDefined: false }, Type.SpecialType: SpecialType.System_Int64, Operand.Type.SpecialType: SpecialType.System_Int32 } y) =>
                SameBoundOperand(x.Operand, y.Operand),
            _ => false
        };
    }
    private static BigInteger? IntegerConstant(IOperation? operation)
    {
        return operation?.ConstantValue is { HasValue: true } value ? value.Value switch
        {
            int number => number,
            long number => number,
            _ => null
        } : null;
    }

    private static ImmutableArray<IOperation> BodyOperations(IOperation body)
    {
        return body is IBlockOperation block ? block.Operations : ImmutableArray.Create(body);
    }

    private static IOperation? LastStepOperation(ImmutableArray<IOperation> operations)
    {
        return !operations.IsEmpty && operations[operations.Length - 1] is IExpressionStatementOperation step
            ? step.Operation : null;
    }

    private readonly record struct LoopStep(IOperation Target, BigInteger Amount, BinaryOperatorKind Kind, bool CheckedStep);

    private static bool TryParseLoopStep(IOperation operation, out LoopStep step)
    {
        if (operation is IIncrementOrDecrementOperation { OperatorMethod: null } increment)
        {
            step = new(increment.Target, 1,
                increment.Kind == OperationKind.Increment ? BinaryOperatorKind.Add : BinaryOperatorKind.Subtract,
                increment.IsChecked);
            return true;
        }
        if (operation is ICompoundAssignmentOperation { OperatorMethod: null } compound &&
            !compound.InConversion.IsUserDefined && !compound.OutConversion.IsUserDefined &&
            IntegerConstant(compound.Value) is { } constant && constant > 0)
        {
            step = new(compound.Target, constant, compound.OperatorKind, compound.IsChecked);
            return true;
        }
        step = default;
        return false;
    }

    private static ResourceLoopKind LoopRankKind(BinaryOperatorKind kind)
    {
        return kind switch
        {
            BinaryOperatorKind.Add => ResourceLoopKind.IncreasingAdd,
            BinaryOperatorKind.Multiply => ResourceLoopKind.IncreasingMultiply,
            BinaryOperatorKind.Subtract => ResourceLoopKind.DecreasingSubtract,
            _ => ResourceLoopKind.DecreasingDivide
        };
    }

    private static Bound CounterEnvelope(Bound bound)
    {
        bound = ArgumentNullGuard.NotNull(bound, nameof(bound));
        return new(bound.Expression, ResourceExpression.Zero);
    }

    private static Bound Difference(Bound upper, BigInteger lower)
    {
        upper = ArgumentNullGuard.NotNull(upper, nameof(upper));
        return new(ResourceExpression.Difference(upper.Expression, lower), ResourceExpression.Difference(upper.Lower, lower));
    }

    private static Bound DivideCeiling(Bound numerator, BigInteger denominator)
    {
        numerator = ArgumentNullGuard.NotNull(numerator, nameof(numerator));
        return new(ResourceExpression.DivideCeiling(numerator.Expression, denominator), ResourceExpression.DivideCeiling(numerator.Lower, denominator));
    }

    private Bound GeometricCount(Bound size, BigInteger factor, bool descending)
    {
        size = ArgumentNullGuard.NotNull(size, nameof(size));
        return new(ResourceExpression.Geometric(size.Expression, factor, descending, _cancellation), ResourceExpression.Geometric(size.Lower, factor, descending, _cancellation));
    }

}
