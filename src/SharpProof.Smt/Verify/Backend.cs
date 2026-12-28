namespace SharpProof.Smt;

internal enum BackendCheckStatus
{
    Unsatisfiable,
    Satisfiable,
    Unknown
}

internal enum BackendFailureReason
{
    None,
    UnsupportedEncoding,
    ResourceLimit,
    Timeout,
    Unavailable,
    MalformedResult,
    InfrastructureFailure,
    Incomplete
}

internal sealed partial class BackendModel
{
    public BackendModel(IEnumerable<KeyValuePair<IrVarId, IrValue>> assignments)
    {
        Assignments = ArgumentNullGuard.NotNull(assignments, nameof(assignments)).ToImmutableDictionary(
            static assignment => assignment.Key,
            static assignment => assignment.Value);
    }
}

internal sealed partial class BackendCheckResult
{
    public static BackendCheckResult Unsatisfiable(IEnumerable<int> assumptionIndices)
    {
        assumptionIndices = ArgumentNullGuard.NotNull(assumptionIndices, nameof(assumptionIndices));

        return new BackendCheckResult(BackendCheckStatus.Unsatisfiable,
            [.. assumptionIndices], null, BackendFailureReason.None);
    }

    public static BackendCheckResult Satisfiable(BackendModel model)
    {
        return new(BackendCheckStatus.Satisfiable, [],
            ArgumentNullGuard.NotNull(model, nameof(model)),
            BackendFailureReason.None);
    }

    public static BackendCheckResult Unknown(BackendFailureReason reason)
    {
        if (reason == BackendFailureReason.None)
        {
            throw new ArgumentOutOfRangeException(nameof(reason));
        }

        return new BackendCheckResult(
            BackendCheckStatus.Unknown,
            [],
            null,
            reason);
    }
}

internal interface ISmtBackend
{
    Task<BackendCheckResult> CheckAsync(
        VerificationQuery query,
        CancellationToken cancellationToken);
}

internal sealed class VerificationQuery
{
    public VerificationQuery(
        IrFactory factory,
        IEnumerable<Assumption> assumptions,
        Goal goal,
        ImmutableArray<IrVarId> modelVariables = default)
    {
        factory = ArgumentNullGuard.NotNull(factory, nameof(factory));
        assumptions = ArgumentNullGuard.NotNull(assumptions, nameof(assumptions));
        goal = ArgumentNullGuard.NotNull(goal, nameof(goal));
        Factory = factory;
        Assumptions = [.. assumptions];
        if (Assumptions.Any(static assumption => assumption == null))
        {
            throw new ArgumentException("Assumptions cannot contain null.", nameof(assumptions));
        }

        Goal = goal;
        foreach (var assumption in Assumptions)
        {
            IrFactory.RequireBooleanTerm(factory, assumption.Predicate, nameof(assumptions));
        }

        IrFactory.RequireBooleanTerm(factory, goal.Predicate, nameof(goal));
        if (modelVariables.IsDefault)
        {
            modelVariables = [];
        }

        var collected = new HashSet<IrVarId>();
        for (var index = 0; index < modelVariables.Length; index++)
        {
            var variable = modelVariables[index];
            if (!collected.Add(variable))
            {
                throw new ArgumentException("Model variables cannot contain duplicates.", nameof(modelVariables));
            }
            factory.GetVariableInfo(variable);
        }

        var visited = new HashSet<IrId>();
        var pending = new Stack<IrTerm>();
        for (var index = 0; index < Assumptions.Length; index++)
        {
            IrTraversal.CollectVariablesInto(Assumptions[index].Predicate, collected, visited, pending);
        }
        IrTraversal.CollectVariablesInto(goal.Predicate, collected, visited, pending);

        var ordered = new IrVarId[collected.Count];
        var position = 0;
        foreach (var variable in collected)
        {
            ordered[position++] = variable.IsDefault ? throw new ArgumentOutOfRangeException(nameof(modelVariables)) : variable;
        }
        Array.Sort(ordered, static (left, right) => left.Value.CompareTo(right.Value));
        ModelVariables = [.. ordered];
    }

    public IrFactory Factory
    {
        get;
    }
    public ImmutableArray<Assumption> Assumptions
    {
        get;
    }
    public Goal Goal
    {
        get;
    }
    public ImmutableArray<IrVarId> ModelVariables
    {
        get;
    }
    internal bool RequireModel
    {
        get;
        init;
    } = true;
}
