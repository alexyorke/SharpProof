namespace SharpProof.Frontend;

internal static class CalleeCopy
{
    internal static IrInstructionMap? Create(IrFactory factory, CalleeTranslation kept, ImmutableArray<IrVarId> bindings)
    {
        factory = RepositoryParameterGuard.NotNull(factory, nameof(factory));
        kept = RepositoryParameterGuard.NotNull(kept, nameof(kept));
        RepositoryParameterGuard.RequireInitialized(bindings.IsDefault, nameof(bindings), "Array must be initialized.");
        var variables = new Dictionary<IrVarId, IrVarId>();
        var operations = new Dictionary<OperationId, OperationId>();
        var rewritten = new Dictionary<IrId, IrTerm>();
        for (var index = 0; index < bindings.Length; index++)
        { variables[kept.Bindings[index]] = bindings[index]; }
        for (var index = kept.Start.Variables; index < kept.End.Variables; index++)
        {
            var original = factory.VariableAt(index);
            var info = factory.GetVariableInfo(original);
            variables[original] = factory.CreateVariable(factory.GetString(info.Name), info.Type);
        }
        for (var index = kept.Start.Operations; index < kept.End.Operations; index++)
        {
            var original = factory.OperationAt(index);
            var info = factory.GetOperationInfo(original);
            var made = factory.CreateOperation(info.Label, info.SourceSpan);
            operations[original] = made;
            if (factory.TryGetAllocationRuntimeType(original, out var runtime))
            { factory.RegisterAllocationRuntimeType(made, runtime); }
        }
        var read = new List<IrTerm>();
        foreach (var block in kept.Result.Program.Blocks)
        {
            foreach (var instruction in block.Instructions)
            { read.AddRange(IrInstructionFacts.ReadTerms(instruction)); }
        }
        if (IrTraversal.CollectVariables(read).Any(variable => variable.Value >= kept.FrameVariable &&
            variable.Value < kept.Start.Variables && !variables.ContainsKey(variable)))
        { return null; }
        Rebuild(factory, kept, read, variables, rewritten);
        return new IrInstructionMap(variables, operations, rewritten);
    }

    private static void Rebuild(IrFactory factory, CalleeTranslation kept, List<IrTerm> read,
        Dictionary<IrVarId, IrVarId> variables, Dictionary<IrId, IrTerm> rewritten)
    {
        var terms = read.Where(term => term.Id.Value < kept.Start.Terms).OrderBy(static term => term.Id.Value).ToList();
        for (var index = kept.Start.Terms; index < kept.End.Terms; index++)
        { terms.Add(factory.TermAt(index)); }
        var unmade = new HashSet<IrVarId>(terms.OfType<IrVariableTerm>().Select(static term => term.Variable));
        var replacements = new Dictionary<IrVarId, IrTerm>();
        foreach (var variable in IrTraversal.CollectVariables(terms).OrderBy(static variable => variable.Value))
        {
            if (!unmade.Contains(variable) && variables.TryGetValue(variable, out var replacement))
            { replacements[variable] = factory.Variable(replacement); }
        }
        foreach (var term in terms)
        {
            if (term is IrVariableTerm { Variable: var named } && variables.TryGetValue(named, out var renamed))
            { replacements[named] = factory.Variable(renamed); }
            _ = IrSubstitution.Replace(factory, term, replacements, rewritten);
        }
    }
}
