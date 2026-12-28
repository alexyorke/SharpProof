namespace SharpProof.Frontend;

internal sealed partial class TotalSourceCallSession
{
    private readonly Dictionary<CalleeKey, CalleeTranslation> _translations = [];
    private readonly List<IMethodSymbol> _asked = [];
    private int _recording;
    private int _deepest;
    private int _unrepeatable;

    internal CalleeTranslation? Recall(CalleeKey key)
    {
        return _translations.TryGetValue(key, out var kept) && _active.Count + kept.Depth <= 256 &&
            !kept.Asked.Any(IsActive) ? kept : null;
    }

    internal bool TryCharge(CalleeTranslation kept)
    {
        if (!_budget.TryCharge(kept.Cost))
        { return false; }
        if (_recording > 0)
        {
            _asked.AddRange(kept.Asked);
            _deepest = Math.Max(_deepest, _active.Count + kept.Depth);
        }
        return true;
    }

    internal TranslationRecording Record()
    {
        _recording++;
        var recording = new TranslationRecording(_budget.Record(), _budget.Refusals, _unrepeatable, _asked.Count, _deepest);
        _deepest = _active.Count;
        return recording;
    }

    internal void Finish(TranslationRecording recording, CalleeKey? key,
        RoslynTotalProgramLowerer lowerer, FrontendProgramLoweringResult result, TotalLoweringContext frame,
        ImmutableArray<IrVarId> bindings, IrFactoryMark start)
    {
        lowerer = RepositoryParameterGuard.NotNull(lowerer, nameof(lowerer));
        result = RepositoryParameterGuard.NotNull(result, nameof(result));
        frame = RepositoryParameterGuard.NotNull(frame, nameof(frame));
        RepositoryParameterGuard.RequireInitialized(bindings.IsDefault, nameof(bindings), "Array must be initialized.");
        var cost = _budget.Measure(recording.Budget);
        var depth = _deepest - _active.Count;
        _deepest = Math.Max(recording.Deepest, _deepest);
        _recording--;
        var end = frame.Factory.Mark();
        if (key != null && !result.ConstructionLimitExceeded && _budget.Refusals == recording.Refusals &&
            _unrepeatable == recording.Unrepeatable && end.Unshared == start.Unshared && end.Evaluations == start.Evaluations && lowerer.CanBeCopied(result, frame) &&
            bindings.SequenceEqual(frame.BindingVariables()))
        {
            _translations[key] = new(lowerer, result, bindings, frame.FirstVariable, start, end, cost,
                [.. _asked.Skip(recording.Asked)], depth);
        }
        if (_recording == 0)
        { _asked.Clear(); }
    }
}

internal readonly record struct TranslationRecording(LoweringWorkBudget.Recording Budget, int Refusals, int Unrepeatable, int Asked, int Deepest);

internal sealed record CalleeTranslation(RoslynTotalProgramLowerer Lowerer, FrontendProgramLoweringResult Result,
    ImmutableArray<IrVarId> Bindings, int FrameVariable, IrFactoryMark Start, IrFactoryMark End, LoweringWorkBudget.Cost Cost,
    ImmutableArray<IMethodSymbol> Asked, int Depth);
