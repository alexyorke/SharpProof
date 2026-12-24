namespace SharpProof.Frontend;

// The variables and sites of one copy of a kept translation: the frame's own
// take the place of those it was made with, and every one made while it was
// lowered is made again. Changes nothing for a translation made for this call.
internal sealed class CalleeCopy
{
    internal static readonly CalleeCopy None = new(null);

    private readonly IrFactory? _factory;
    private readonly Dictionary<IrVarId, IrVarId> _variables = [];
    private readonly Dictionary<OperationId, OperationId> _operations = [];
    private ImmutableDictionary<IrId, IrTerm> _terms = ImmutableDictionary<IrId, IrTerm>.Empty;

    private CalleeCopy(IrFactory? factory)
    { _factory = factory; }

    // Null when the program names a variable of the frame that was translated
    // which the new frame has no counterpart for.
    internal static CalleeCopy? Create(IrFactory factory, CalleeTranslation kept, ImmutableArray<IrVarId> bindings)
    {
        factory = RepositoryParameterGuard.NotNull(factory, nameof(factory));
        kept = RepositoryParameterGuard.NotNull(kept, nameof(kept));
        RepositoryParameterGuard.RequireInitialized(bindings.IsDefault, nameof(bindings), "Array must be initialized.");
        var copy = new CalleeCopy(factory);
        for (var index = 0; index < bindings.Length; index++)
        { copy._variables[kept.Bindings[index]] = bindings[index]; }
        // Everything the translation made is made again, used or not and in the
        // same order, so the copy is numbered as a new translation would be.
        for (var index = kept.Start.Variables; index < kept.End.Variables; index++)
        {
            var original = factory.VariableAt(index);
            var info = factory.GetVariableInfo(original);
            copy._variables[original] = factory.CreateVariable(factory.GetString(info.Name), info.Type);
        }
        for (var index = kept.Start.Operations; index < kept.End.Operations; index++)
        {
            var original = factory.OperationAt(index);
            var info = factory.GetOperationInfo(original);
            var made = factory.CreateOperation(info.Label, info.SourceSpan);
            copy._operations[original] = made;
            if (factory.TryGetAllocationRuntimeType(original, out var runtime))
            { factory.RegisterAllocationRuntimeType(made, runtime); }
        }
        var read = new List<IrTerm>();
        foreach (var block in kept.Result.Program.Blocks)
        {
            foreach (var instruction in block.Instructions)
            { read.AddRange(IrInstructionFacts.ReadTerms(instruction)); }
        }
        // One of the frame that was translated, with no counterpart here.
        if (IrTraversal.CollectVariables(read).Any(variable => variable.Value >= kept.FrameVariable &&
            variable.Value < kept.Start.Variables && !copy._variables.ContainsKey(variable)))
        { return null; }
        copy.Rebuild(factory, kept, read);
        return copy;
    }

    // Rebuilds, in the order they were made, every term the translation made
    // and those older ones of the program that name a variable of its frame.
    private void Rebuild(IrFactory factory, CalleeTranslation kept, List<IrTerm> read)
    {
        var terms = read.Where(term => term.Id.Value < kept.Start.Terms).OrderBy(static term => term.Id.Value).ToList();
        for (var index = kept.Start.Terms; index < kept.End.Terms; index++)
        { terms.Add(factory.TermAt(index)); }
        // A variable whose term is older than the translation is looked up
        // first; each other one is made in its turn.
        var unmade = new HashSet<IrVarId>(terms.OfType<IrVariableTerm>().Select(static term => term.Variable));
        var replacements = ImmutableDictionary.CreateBuilder<IrVarId, IrTerm>();
        foreach (var variable in IrTraversal.CollectVariables(terms).OrderBy(static variable => variable.Value))
        {
            if (!unmade.Contains(variable) && _variables.TryGetValue(variable, out var replacement))
            { replacements[variable] = factory.Variable(replacement); }
        }
        // A concatenation the translation evaluated is a new evaluation here.
        var evaluations = new Dictionary<long, long>();
        foreach (var term in terms)
        {
            if (term is IrVariableTerm { Variable: var named } && _variables.TryGetValue(named, out var renamed))
            { replacements[named] = factory.Variable(renamed); }
            var known = replacements.ToImmutable();
            if (term is IrBinaryTerm concat && concat.Allocation > kept.Start.Evaluations)
            {
                var left = IrSubstitution.Replace(factory, concat.Left, known, ref _terms);
                var right = IrSubstitution.Replace(factory, concat.Right, known, ref _terms);
                var again = (IrBinaryTerm)factory.StringConcatEvaluation(left, right,
                    evaluations.TryGetValue(concat.Allocation, out var evaluation) ? evaluation : 0);
                evaluations[concat.Allocation] = again.Allocation;
                _terms = _terms.SetItem(concat.Id, again);
            }
            else
            { _ = IrSubstitution.Replace(factory, term, known, ref _terms); }
        }
    }

    internal IrVarId Variable(IrVarId variable /* SPINT001: all values valid - an unknown id is its own copy */)
    { return _variables.TryGetValue(variable, out var copied) ? copied : variable; }

    internal IrVarId? Variable(IrVarId? variable)
    { return variable is { } present ? Variable(present) : null; }

    internal IrTerm Term(IrTerm term)
    {
        term = RepositoryParameterGuard.NotNull(term, nameof(term));
        return _terms.TryGetValue(term.Id, out var copied) ? copied : term;
    }

    internal IrTerm? Optional(IrTerm? term)
    { return term == null ? null : Term(term); }

    internal ImmutableArray<IrTerm> Terms(ImmutableArray<IrTerm> terms)
    { return _factory == null || terms.IsDefaultOrEmpty ? terms : [.. terms.Select(Term)]; }

    internal ImmutableArray<IrVarId> Variables(ImmutableArray<IrVarId> variables /* SPINT001: all values valid - the default array names no variable */)
    { return _factory == null || variables.IsDefaultOrEmpty ? variables : [.. variables.Select(Variable)]; }

    internal OperationId Site(OperationId site /* SPINT001: all values valid - an unknown id is shared by the copy */)
    { return _operations.TryGetValue(site, out var copied) ? copied : site; }
}
