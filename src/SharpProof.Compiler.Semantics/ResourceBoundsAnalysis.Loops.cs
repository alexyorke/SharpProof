using System.Numerics;

namespace SharpProof.Compiler.Semantics;

internal sealed partial class ResourceBoundsAnalysis
{
    private Cost While(IWhileLoopOperation loop, int depth)
    {
        loop = ArgumentNullGuard.NotNull(loop, nameof(loop));
        if (loop.ConditionIsTop && !loop.ConditionIsUntil &&
            loop.Condition is IBinaryOperation { OperatorMethod: null, OperatorKind: BinaryOperatorKind.ConditionalOr } phases)
        { return PhasedWhile(loop, phases, depth); }
        if (!loop.ConditionIsTop || loop.ConditionIsUntil ||
            loop.Condition is not IBinaryOperation { OperatorMethod: null } condition ||
            condition.OperatorKind is not (BinaryOperatorKind.LessThan or BinaryOperatorKind.GreaterThan) ||
            condition.LeftOperand is not ILocalReferenceOperation counter)
        { return Unknown("UnsupportedLoop"); }
        if (!_localProgress.TryGetValue(counter.Local, out var initial))
        { return Unknown("UnprovedLoopProgress"); }
        var increasing = condition.OperatorKind == BinaryOperatorKind.LessThan;
        var comparison = Size(condition.RightOperand);
        var lower = IntegerConstant(condition.RightOperand);
        if (comparison is null || !increasing && (lower is null || lower.Value < 0))
        { return Unknown("UnsupportedLoopBound"); }
        var operations = BodyOperations(loop.Body);
        var stepOperation = LastStepOperation(operations);
        if (stepOperation is null || !TryParseLoopStep(stepOperation, out var parsedStep) ||
            parsedStep.Kind is not (BinaryOperatorKind.Add or BinaryOperatorKind.Multiply or BinaryOperatorKind.Subtract or BinaryOperatorKind.Divide))
        { return Unknown("UnprovedLoopProgress"); }
        var (target, amount, kind, checkedStep) = parsedStep;
        if (target is not ILocalReferenceOperation local ||
            !SymbolEqualityComparer.Default.Equals(local.Local, counter.Local) ||
            counter.Local.RefKind != RefKind.None ||
            !IsCounterInteger(counter.Local.Type.SpecialType))
        { return Unknown("UnprovedLoopProgress"); }
        var maximum = CounterIntegerMaximum(counter.Local.Type.SpecialType);
        if (amount > maximum)
        { return Unknown("UnprovedLoopProgress"); }
        Bound count;
        Bound envelope;
        ResourceLoopKind rankKind;
        if (increasing && kind is BinaryOperatorKind.Add or BinaryOperatorKind.Multiply)
        {
            if (!_localInitialConstants.TryGetValue(counter.Local, out var start) || start < 0)
            { return Unknown("UnsupportedLoopStart"); }
            if (UncheckedStepMayOverflow(comparison, kind, amount, maximum, checkedStep))
            { return Unknown("LoopCounterMayOverflow"); }
            if (kind == BinaryOperatorKind.Multiply && (start != 1 || amount <= 1))
            { return Unknown("UnprovedLoopProgress"); }
            count = kind == BinaryOperatorKind.Add ? DivideCeiling(Difference(comparison, start), amount)
                : GeometricCount(comparison, amount, descending: false);
            envelope = comparison;
            rankKind = LoopRankKind(kind);
        }
        else if (!increasing && kind is BinaryOperatorKind.Subtract or BinaryOperatorKind.Divide)
        {
            if (kind == BinaryOperatorKind.Divide && (lower != 0 || amount <= 1))
            { return Unknown("UnprovedLoopProgress"); }
            count = kind == BinaryOperatorKind.Subtract ? DivideCeiling(Difference(initial, lower!.Value), amount)
                : GeometricCount(initial, amount, descending: true);
            envelope = initial;
            rankKind = LoopRankKind(kind);
        }
        else
        { return Unknown("UnprovedLoopProgress"); }
        ForgetWrittenLocals(loop.Body);
        _counters.Add(counter.Local, CounterEnvelope(envelope));
        var body = Sequence(operations.Take(operations.Length - 1), depth + 1);
        _counters.Remove(counter.Local);
        ForgetLocalProgress(counter.Local);
        var rank = new ResourceLoopRank(rankKind, initial.Expression, comparison.Expression, amount,
            CounterIntegerWidth(counter.Local.Type.SpecialType), checkedStep, initial.Lower, comparison.Lower);
        return body.Scale(count, rank, ResourceRepeatKind.Loop);
    }

    private Cost PhasedWhile(IWhileLoopOperation loop, IBinaryOperation condition, int depth)
    {
        loop = ArgumentNullGuard.NotNull(loop, nameof(loop));
        condition = ArgumentNullGuard.NotNull(condition, nameof(condition));
        var left = PositiveCounter(condition.LeftOperand);
        var right = PositiveCounter(condition.RightOperand);
        if (left is null || right is null || SymbolEqualityComparer.Default.Equals(left, right))
        { return Unknown("UnsupportedPhaseGuard"); }
        if (!_localProgress.TryGetValue(left, out var leftInitial) || !_localProgress.TryGetValue(right, out var rightInitial))
        { return Unknown("UnprovedLoopProgress"); }
        var operations = BodyOperations(loop.Body);
        if (operations.Length != 1 || operations[0] is not IConditionalOperation { WhenFalse: { } otherwise } select ||
            !SymbolEqualityComparer.Default.Equals(PositiveCounter(select.Condition), left))
        { return Unknown("UnsupportedPhaseSelection"); }
        var leftPhase = ReadCounterPhase(select.WhenTrue, left, leftInitial);
        var rightPhase = ReadCounterPhase(otherwise, right, rightInitial);
        if (leftPhase is null || rightPhase is null)
        { return Unknown("UnprovedLoopProgress"); }
        ForgetWrittenLocals(loop.Body);
        _counters.Add(left, CounterEnvelope(leftInitial));
        _counters.Add(right, CounterEnvelope(rightInitial));
        try
        {
            var leftCost = Sequence(leftPhase.Value.Prefix, depth + 1);
            if (_unknown is not null)
            { return Cost.Zero; }
            var rightCost = Sequence(rightPhase.Value.Prefix, depth + 1);
            if (_unknown is not null)
            { return Cost.Zero; }
            return leftCost.Scale(leftPhase.Value.Count, leftPhase.Value.Rank, ResourceRepeatKind.Loop)
                .Add(rightCost.Scale(rightPhase.Value.Count, rightPhase.Value.Rank, ResourceRepeatKind.Loop));
        }
        finally
        {
            _counters.Remove(left);
            _counters.Remove(right);
            ForgetLocalProgress(left);
            ForgetLocalProgress(right);
        }
    }

    private void ForgetWrittenLocals(IOperation body)
    {
        body = ArgumentNullGuard.NotNull(body, nameof(body));
        foreach (var operation in body.DescendantsAndSelf())
        {
            _cancellation.ThrowIfCancellationRequested();
            var target = operation switch
            {
                IAssignmentOperation assignment => assignment.Target,
                IIncrementOrDecrementOperation update => update.Target,
                _ => null
            };
            if (target is ILocalReferenceOperation written)
            {
                ForgetLocalProgress(written.Local);
            }
        }
    }

    private static ILocalSymbol? PositiveCounter(IOperation operation)
    {
        operation = ArgumentNullGuard.NotNull(operation, nameof(operation));
        return operation is IBinaryOperation
        {
            OperatorMethod: null, OperatorKind: BinaryOperatorKind.GreaterThan,
            LeftOperand: ILocalReferenceOperation counter
        } comparison && IntegerConstant(comparison.RightOperand) == 0 &&
            counter.Local.RefKind == RefKind.None &&
            IsCounterInteger(counter.Local.Type.SpecialType)
            ? counter.Local : null;
    }

    private (ImmutableArray<IOperation> Prefix, ResourceLoopRank Rank, Bound Count)? ReadCounterPhase(
        IOperation body, ILocalSymbol counter, Bound initial)
    {
        body = ArgumentNullGuard.NotNull(body, nameof(body));
        counter = ArgumentNullGuard.NotNull(counter, nameof(counter));
        initial = ArgumentNullGuard.NotNull(initial, nameof(initial));
        var operations = BodyOperations(body);
        var stepOperation = LastStepOperation(operations);
        if (stepOperation is null || !TryParseLoopStep(stepOperation, out var parsedStep) ||
            parsedStep.Kind is not (BinaryOperatorKind.Subtract or BinaryOperatorKind.Divide))
        { return null; }
        var (target, amount, kind, checkedStep) = parsedStep;
        var divide = kind == BinaryOperatorKind.Divide;
        var width = CounterIntegerWidth(counter.Type.SpecialType);
        if (target is not ILocalReferenceOperation local || !SymbolEqualityComparer.Default.Equals(local.Local, counter) ||
            amount > CounterIntegerMaximum(counter.Type.SpecialType) || divide && amount <= 1)
        { return null; }
        var rank = new ResourceLoopRank(LoopRankKind(kind),
            initial.Expression, ResourceExpression.Zero, amount, width, checkedStep, initial.Lower, ResourceExpression.Zero);
        var count = divide ? GeometricCount(initial, amount, descending: true) : DivideCeiling(initial, amount);
        return (operations.Take(operations.Length - 1).ToImmutableArray(), rank, count);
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

    private static bool UncheckedStepMayOverflow(Bound comparison, BinaryOperatorKind kind, BigInteger amount, BigInteger maximum, bool checkedStep)
    {
        comparison = ArgumentNullGuard.NotNull(comparison, nameof(comparison));
        return !checkedStep && (comparison.Maximum is not { } limit ||
            (kind == BinaryOperatorKind.Add ? limit - 1 + amount > maximum : (limit - 1) * amount > maximum));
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

    private Cost For(IForLoopOperation loop, int depth)
    {
        loop = ArgumentNullGuard.NotNull(loop, nameof(loop));
        if (loop.Before.Length != 1 || loop.Before[0] is not IVariableDeclarationGroupOperation group ||
            group.Declarations.Length != 1 || group.Declarations[0].Declarators.Length != 1 ||
            group.Declarations[0].Declarators[0] is not { Initializer: { } initializer } declaration ||
            !IsCounterInteger(declaration.Symbol.Type.SpecialType) ||
            declaration.Symbol.RefKind != RefKind.None ||
            loop.Condition is not IBinaryOperation { OperatorMethod: null } condition ||
            condition.LeftOperand is not ILocalReferenceOperation counter ||
            !SymbolEqualityComparer.Default.Equals(counter.Local, declaration.Symbol) ||
            loop.AtLoopBottom.Length != 1 ||
            loop.AtLoopBottom[0] is not IExpressionStatementOperation step)
        { return Unknown("UnsupportedLoop"); }

        var increasing = condition.OperatorKind == BinaryOperatorKind.LessThan;
        var decreasing = condition.OperatorKind == BinaryOperatorKind.GreaterThan;
        if (!increasing && !decreasing)
        { return Unknown("UnsupportedLoop"); }
        var comparison = Size(condition.RightOperand);
        if (comparison is null)
        { return Unknown("UnsupportedLoopBound"); }
        var start = IntegerConstant(initializer.Value);
        var initial = start is { } constant ? Bound.NonNegativeNumber(constant) : Size(initializer.Value);
        if (initial is null || increasing && (start is null || start < 0) ||
            decreasing && (IntegerConstant(condition.RightOperand) is not { } lowerBound || lowerBound < 0))
        { return Unknown("UnsupportedLoopStart"); }

        if (!TryParseLoopStep(step.Operation, out var parsedStep))
        { return Unknown("UnsupportedLoop"); }
        var (target, amount, kind, checkedStep) = parsedStep;
        if (target is not ILocalReferenceOperation local ||
            !SymbolEqualityComparer.Default.Equals(local.Local, counter.Local))
        { return Unknown("UnsupportedLoop"); }

        Bound count;
        Bound envelope;
        if (increasing && kind is BinaryOperatorKind.Add or BinaryOperatorKind.Multiply)
        {
            var maximum = CounterIntegerMaximum(declaration.Symbol.Type.SpecialType);
            if (UncheckedStepMayOverflow(comparison, kind, amount, maximum, checkedStep))
            { return Unknown("LoopCounterMayOverflow"); }
            if (kind == BinaryOperatorKind.Multiply && (start != 1 || amount <= 1))
            { return Unknown("UnprovedLoopProgress"); }
            count = kind == BinaryOperatorKind.Add ? DivideCeiling(Difference(comparison, start!.Value), amount)
                : GeometricCount(comparison, amount, descending: false);
            envelope = comparison;
        }
        else if (decreasing && kind is BinaryOperatorKind.Subtract or BinaryOperatorKind.Divide)
        {
            var lower = IntegerConstant(condition.RightOperand)!.Value;
            if (kind == BinaryOperatorKind.Subtract && !checkedStep &&
                amount > CounterIntegerMaximum(declaration.Symbol.Type.SpecialType))
            { return Unknown("LoopCounterMayOverflow"); }
            if (kind == BinaryOperatorKind.Divide && (lower != 0 || amount <= 1))
            { return Unknown("UnprovedLoopProgress"); }
            count = kind == BinaryOperatorKind.Subtract ? DivideCeiling(Difference(initial, lower), amount)
                : GeometricCount(initial, amount, descending: true);
            envelope = initial;
        }
        else
        { return Unknown("UnprovedLoopProgress"); }
        var rankKind = LoopRankKind(kind);
        var rank = new ResourceLoopRank(rankKind, initial.Expression, comparison.Expression, amount,
            CounterIntegerWidth(declaration.Symbol.Type.SpecialType), checkedStep, initial.Lower, comparison.Lower);
        _counters.Add(declaration.Symbol, CounterEnvelope(envelope));
        try
        {
            var accounted = CreditLoop(loop.Body, rank, count, depth);
            if (accounted is not null)
            { return accounted; }
            ForgetWrittenLocals(loop.Body);
            return Visit(loop.Body, depth + 1).Scale(count, rank, ResourceRepeatKind.Loop);
        }
        finally
        { _counters.Remove(declaration.Symbol); }
    }
}
