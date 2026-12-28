namespace SharpProof.Frontend;

// One callee often runs at many call sites of a body. Its translation is kept
// for the session and copied for a later call that would translate it the same.
internal sealed partial class TotalSourceCallSession
{
    private readonly Dictionary<CalleeKey, CalleeTranslation> _translations = [];
    // The methods a recorded translation asked about and found not running.
    private readonly List<IMethodSymbol> _asked = [];
    private int _recording;
    private int _deepest;
    // Counts what a recorded translation did that a later one would not do the
    // same way: fill a cache, or be refused because of who is running.
    private int _unrepeatable;

    // The kept translation a call would repeat, given who is running now.
    internal CalleeTranslation? Recall(CalleeKey key)
    {
        return _translations.TryGetValue(key, out var kept) && _active.Count + kept.Depth <= 256 &&
            !kept.Asked.Any(IsActive) ? kept : null;
    }

    // Charges what lowering it again would take. False when that could run out
    // of work on the way, so it has to be lowered again.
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

    // Keeps a translation that another call with its key would repeat.
    internal void Finish(TranslationRecording recording /* SPINT001: all values valid - any recording can be finished */, CalleeKey? key,
        RoslynTotalProgramLowerer lowerer, FrontendProgramLoweringResult result, TotalLoweringContext frame,
        ImmutableArray<IrVarId> bindings, IrFactoryMark start /* SPINT001: all values valid - a mark of the frame's factory */)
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
        // A copy would share a string evaluation made here.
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

// Made only by Record and Finish, from values they already checked.
#pragma warning disable SPINT001
internal readonly record struct TranslationRecording(LoweringWorkBudget.Recording Budget, int Refusals, int Unrepeatable, int Asked, int Deepest);

internal sealed record CalleeTranslation(RoslynTotalProgramLowerer Lowerer, FrontendProgramLoweringResult Result,
    ImmutableArray<IrVarId> Bindings, int FrameVariable, IrFactoryMark Start, IrFactoryMark End, LoweringWorkBudget.Cost Cost,
    ImmutableArray<IMethodSymbol> Asked, int Depth);
#pragma warning restore SPINT001
