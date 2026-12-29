namespace SharpProof.Smt;

internal readonly record struct MethodEquivalenceParameter(IrVarId Entry, IrVarId Current, IrVarId Old)
{
    public IrVarId Entry { get; init; } = Entry.IsDefault ? throw new ArgumentOutOfRangeException(nameof(Entry)) : Entry;
    public IrVarId Current { get; init; } = Current.IsDefault ? throw new ArgumentOutOfRangeException(nameof(Current)) : Current;
    public IrVarId Old { get; init; } = Old.IsDefault ? throw new ArgumentOutOfRangeException(nameof(Old)) : Old;
}

internal readonly record struct MethodEquivalenceClause(IrTerm Value, IrTerm Safe)
{
    public IrTerm Value { get; init; } = ArgumentNullGuard.NotNull(Value, nameof(Value));
    public IrTerm Safe { get; init; } = ArgumentNullGuard.NotNull(Safe, nameof(Safe));
}

internal sealed record MethodEquivalenceInput(
    IrProgram Program,
    ImmutableArray<MethodEquivalenceParameter> Parameters,
    IrVarId? Result,
    ImmutableArray<MethodEquivalenceClause> Requires,
    bool HasReceiver,
    bool IsBodyAbstraction)
{
    public IrProgram Program { get; init; } = ArgumentNullGuard.NotNull(Program, nameof(Program));
    public ImmutableArray<MethodEquivalenceParameter> Parameters { get; init; } =
        Parameters.IsDefault ? throw new ArgumentException("Parameters must be initialized.", nameof(Parameters)) : Parameters;
    public ImmutableArray<MethodEquivalenceClause> Requires { get; init; } =
        Requires.IsDefault ? throw new ArgumentException("Requires must be initialized.", nameof(Requires)) : Requires;
    internal IrFactory Factory => Program.Factory;
}

internal enum MethodEquivalenceVerdict
{
    Equivalent = 0,
    NotEquivalent = 1,
    Unknown = 2
}

internal enum MethodExecutionOutcomeKind
{
    Normal = 0,
    Exception = 1,
    PreconditionSatisfied = 2,
    PreconditionViolated = 3
}

internal sealed record MethodExecutionOutcome(
    MethodExecutionOutcomeKind Kind,
    IrValue? ReturnValue = null,
    IrExceptionKind? ExceptionKind = null);

internal sealed record MethodEquivalenceResult(
    MethodEquivalenceVerdict Verdict,
    AbstentionReason? UnknownReason,
    ImmutableDictionary<int, IrValue> Inputs,
    MethodExecutionOutcome? LeftOutcome,
    MethodExecutionOutcome? RightOutcome,
    bool IsPreconditionMismatch,
    long ConsumedRlimit)
{
    public ImmutableDictionary<int, IrValue> Inputs { get; init; } =
        Inputs ?? ImmutableDictionary<int, IrValue>.Empty;

    internal static MethodEquivalenceResult Equivalent(long consumedRlimit)
    {
        return new(
            MethodEquivalenceVerdict.Equivalent,
            null,
            ImmutableDictionary<int, IrValue>.Empty,
            null,
            null,
            false,
            consumedRlimit);
    }

    internal static MethodEquivalenceResult NotEquivalent(
        ImmutableDictionary<int, IrValue> inputs,
        MethodExecutionOutcome leftOutcome,
        MethodExecutionOutcome rightOutcome,
        bool isPreconditionMismatch,
        long consumedRlimit)
    {
        return new(
            MethodEquivalenceVerdict.NotEquivalent,
            null,
            ArgumentNullGuard.NotNull(inputs, nameof(inputs)),
            ArgumentNullGuard.NotNull(leftOutcome, nameof(leftOutcome)),
            ArgumentNullGuard.NotNull(rightOutcome, nameof(rightOutcome)),
            isPreconditionMismatch,
            consumedRlimit);
    }

    internal static MethodEquivalenceResult Unknown(AbstentionReason reason, long consumedRlimit = 0)
    {
        return new(
            MethodEquivalenceVerdict.Unknown,
            reason,
            ImmutableDictionary<int, IrValue>.Empty,
            null,
            null,
            false,
            consumedRlimit);
    }
}
