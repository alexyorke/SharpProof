using System.Numerics;

namespace SharpProof.Compiler.Semantics;

internal sealed partial class ResourceBoundsAnalysis
{
    private Cost? CreditLoop(IOperation body, ResourceLoopRank rank, Bound count, int depth)
    {
        body = ArgumentNullGuard.NotNull(body, nameof(body));
        rank = ArgumentNullGuard.NotNull(rank, nameof(rank));
        count = ArgumentNullGuard.NotNull(count, nameof(count));
        if (body is not IBlockOperation { Operations.Length: >= 2 } block ||
            block.Operations[0] is not IExpressionStatementOperation deposit)
        { return null; }
        ILocalSymbol? credit = null;
        BigInteger amount = 0;
        bool checkedDeposit = false;
        if (TryParseLoopStep(deposit.Operation, out var parsedDeposit) &&
            parsedDeposit.Kind == BinaryOperatorKind.Add && parsedDeposit.Target is ILocalReferenceOperation local)
        {
            credit = local.Local;
            amount = parsedDeposit.Amount;
            checkedDeposit = parsedDeposit.CheckedStep;
        }
        if (credit is null || credit.RefKind != RefKind.None || !IsCounterInteger(credit.Type.SpecialType) ||
            _counters.ContainsKey(credit) || !_localInitialConstants.TryGetValue(credit, out var initial) || initial < 0)
        { return null; }
        IOperation last = block.Operations[block.Operations.Length - 1];
        IOperation? condition = null;
        if (last is IConditionalOperation { WhenFalse: null } optional)
        {
            condition = optional.Condition;
            last = optional.WhenTrue;
            if (last is IBlockOperation { Operations.Length: 1 } arm)
            { last = arm.Operations[0]; }
        }
        if (last is not IWhileLoopOperation { ConditionIsTop: true, ConditionIsUntil: false } drain ||
            drain.Condition is null || !SymbolEqualityComparer.Default.Equals(PositiveCounter(drain.Condition), credit))
        { return null; }
        var operations = BodyOperations(drain.Body);
        var spendOperation = LastStepOperation(operations);
        if (spendOperation is null)
        { return null; }
        var unit = TryParseLoopStep(spendOperation, out var parsedSpend) &&
            parsedSpend.Kind == BinaryOperatorKind.Subtract && parsedSpend.Amount == BigInteger.One &&
            parsedSpend.Target is ILocalReferenceOperation spendLocal &&
            SymbolEqualityComparer.Default.Equals(spendLocal.Local, credit);
        if (!unit)
        { return null; }
        var width = CounterIntegerWidth(credit.Type.SpecialType);
        var maximum = CounterIntegerMaximum(credit.Type.SpecialType);
        var budget = Bound.Add(Bound.Number(initial), Bound.Multiply(count, Bound.Number(amount)));
        if (initial > maximum || amount > maximum || !checkedDeposit && (budget.Maximum is not { } bound || bound > maximum))
        { return Unknown("ResourceCreditMayOverflow"); }
        ForgetWrittenLocals(body);
        _counters.Add(credit, CounterEnvelope(budget));
        try
        {
            var prefix = Sequence(block.Operations.Skip(1).Take(block.Operations.Length - 2), depth + 1);
            if (condition != null)
            { prefix = prefix.Add(Visit(condition, depth + 1)); }
            var spending = Sequence(operations.Take(operations.Length - 1), depth + 1);
            return new Cost(Bound.Add(Bound.Multiply(count, Bound.Add(Bound.One, prefix.LoopIterations)),
                    Bound.Multiply(budget, Bound.Add(Bound.One, spending.LoopIterations))),
                Bound.Add(Bound.Multiply(count, prefix.Arrays), Bound.Multiply(budget, spending.Arrays)),
                Bound.Add(Bound.Multiply(count, prefix.Elements), Bound.Multiply(budget, spending.Elements)),
                ResourceProgram.CreditLoop(rank, new ResourceCreditShape(initial, amount, width, checkedDeposit), prefix.Program, spending.Program));
        }
        finally
        { _counters.Remove(credit); }
    }
}
