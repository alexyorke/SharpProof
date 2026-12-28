namespace SharpProof.Analyzer;

// Track outstanding operations by their call site and the possible receivers
// at that site. Only a definite task alias can discharge a pending operation.
internal static class DbContextDiagnostics
{
    internal static readonly DiagnosticDescriptor Rule = new(
        "SP0077", AnalyzerResources.Localizable(nameof(AnalyzerResources.SP0077_Title)),
        "{0}", "Safety", DiagnosticSeverity.Error, isEnabledByDefault: true,
        description: AnalyzerResources.Localizable(nameof(AnalyzerResources.SP0077_Description)),
        helpLinkUri: "https://github.com/alexyorke/SharpProof/blob/master/docs/diagnostic-examples.md#sp0077");

    internal static void Register(CompilationStartAnalysisContext context)
    {
        context = RepositoryParameterGuard.ValidateInitialized(context, context.Compilation is null, nameof(context), "Value must be initialized.");
        if (context.Compilation.GetTypeByMetadataName("Microsoft.EntityFrameworkCore.DbContext") is { } dbContext)
        { context.RegisterOperationBlockAction(block => Analyze(block, dbContext)); }
    }

    private sealed class State
    {
        internal Dictionary<ISymbol, HashSet<ISymbol>> Aliases { get; } = new(SymbolEqualityComparer.Default);
        internal Dictionary<ISymbol, IInvocationOperation> Tasks { get; } = new(SymbolEqualityComparer.Default);
        internal Dictionary<IInvocationOperation, HashSet<ISymbol>> Pending { get; } = [];

        internal HashSet<ISymbol> Origins(ISymbol symbol)
        {
            symbol = ArgumentNullGuard.NotNull(symbol, nameof(symbol));
            return Aliases.TryGetValue(symbol, out var aliases) ? aliases : new(SymbolEqualityComparer.Default) { symbol };
        }

        internal State Copy()
        {
            var copy = new State();
            foreach (var pair in Aliases)
            { copy.Aliases.Add(pair.Key, new(pair.Value, SymbolEqualityComparer.Default)); }
            foreach (var pair in Tasks)
            { copy.Tasks.Add(pair.Key, pair.Value); }
            foreach (var pair in Pending)
            { copy.Pending.Add(pair.Key, new(pair.Value, SymbolEqualityComparer.Default)); }
            return copy;
        }

        internal bool Merge(State incoming)
        {
            incoming = ArgumentNullGuard.NotNull(incoming, nameof(incoming));
            var changed = false;
            foreach (var symbol in Aliases.Keys.Concat(incoming.Aliases.Keys).Distinct(SymbolEqualityComparer.Default))
            {
                var origins = Origins(symbol);
                var count = origins.Count;
                origins.UnionWith(incoming.Origins(symbol));
                changed |= count != origins.Count;
                Aliases[symbol] = origins;
            }
            foreach (var task in Tasks.Keys.ToArray())
            {
                if (!incoming.Tasks.TryGetValue(task, out var source) || !ReferenceEquals(source, Tasks[task]))
                { changed |= Tasks.Remove(task); }
            }
            foreach (var pair in incoming.Pending)
            {
                if (!Pending.TryGetValue(pair.Key, out var origins))
                {
                    Pending.Add(pair.Key, origins = new(SymbolEqualityComparer.Default));
                    changed = true;
                }
                var count = origins.Count;
                origins.UnionWith(pair.Value);
                changed |= count != origins.Count;
            }
            return changed;
        }
    }

    private static void Analyze(OperationBlockAnalysisContext context, INamedTypeSymbol dbContext)
    {
        RepositoryParameterGuard.RequireInitialized(context.Equals(default(OperationBlockAnalysisContext)), nameof(context), "Value must be initialized.");
        dbContext = ArgumentNullGuard.NotNull(dbContext, nameof(dbContext));
        foreach (var root in context.OperationBlocks)
        {
            if (!root.DescendantsAndSelf().OfType<IInvocationOperation>().Any(call => IsContext(call.Instance?.Type, dbContext)) ||
                AnalyzerGeneratedCodePolicy.IsGenerated(context.OwningSymbol, root.Syntax.SyntaxTree, context.Compilation, context.CancellationToken))
            { continue; }
            var graph = context.GetControlFlowGraph(root);
            var states = new State?[graph.Blocks.Length];
            var pending = new Queue<BasicBlock>();
            var reported = new HashSet<TextSpan>();
            states[0] = new State();
            pending.Enqueue(graph.Blocks[0]);
            while (pending.Count != 0)
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                var block = pending.Dequeue();
                var state = states[block.Ordinal]!.Copy();
                foreach (var operation in block.Operations)
                { Visit(operation, state, dbContext, context, reported); }
                if (block.BranchValue is { } branch)
                { Visit(branch, state, dbContext, context, reported); }
                Propagate(block.FallThroughSuccessor);
                Propagate(block.ConditionalSuccessor);

                void Propagate(ControlFlowBranch? edge)
                {
                    if (edge?.Destination is not { IsReachable: true } next)
                    { return; }
                    if (states[next.Ordinal] is not { } entry)
                    { states[next.Ordinal] = state.Copy(); }
                    else if (!entry.Merge(state))
                    { return; }
                    pending.Enqueue(next);
                }
            }
        }
    }

    private static void Visit(IOperation operation, State state, INamedTypeSymbol dbContext,
        OperationBlockAnalysisContext context, HashSet<TextSpan> reported)
    {
        operation = ArgumentNullGuard.NotNull(operation, nameof(operation));
        state = ArgumentNullGuard.NotNull(state, nameof(state));
        dbContext = ArgumentNullGuard.NotNull(dbContext, nameof(dbContext));
        RepositoryParameterGuard.RequireInitialized(context.Equals(default(OperationBlockAnalysisContext)), nameof(context), "Value must be initialized.");
        reported = ArgumentNullGuard.NotNull(reported, nameof(reported));
        context.CancellationToken.ThrowIfCancellationRequested();
        if (operation is IFlowAnonymousFunctionOperation or IAnonymousFunctionOperation or ILocalFunctionOperation)
        { return; }
        foreach (var child in operation.ChildOperations)
        { Visit(child, state, dbContext, context, reported); }
        if (operation is ISimpleAssignmentOperation assignment && Symbol(assignment.Target) is { } target)
        {
            if (IsContext(assignment.Target.Type, dbContext))
            {
                var source = Symbol(assignment.Value);
                state.Aliases[target] = source is null ? new(SymbolEqualityComparer.Default) { target } :
                    new(state.Origins(source), SymbolEqualityComparer.Default);
            }
            if (TaskSource(assignment.Value, state) is { } task)
            { state.Tasks[target] = task; }
            else
            { state.Tasks.Remove(target); }
            return;
        }
        if (operation is IAwaitOperation awaited && TaskSource(awaited.Operation, state) is { } completed)
        {
            state.Pending.Remove(completed);
            return;
        }
        if (operation is not IInvocationOperation call || !IsContext(call.Instance?.Type, dbContext) ||
            Symbol(call.Instance) is not { } receiver)
        { return; }
        var origins = state.Origins(receiver);
        if (state.Pending.Values.Any(active => active.Overlaps(origins)) && reported.Add(call.Syntax.Span))
        {
            var properties = ImmutableDictionary<string, string?>.Empty.Add("Status", "Unknown")
                .Add("Reason", "DbContextOperationInFlight").Add("Receiver", receiver.Name);
            context.ReportDiagnostic(Diagnostic.Create(Rule, call.Syntax.GetLocation(), properties, receiver.Name));
        }
        if (TotalLoweringContext.IsTaskType(call.TargetMethod.ReturnType))
        { state.Pending[call] = new(origins, SymbolEqualityComparer.Default); }
    }

    private static IInvocationOperation? TaskSource(IOperation value, State state)
    {
        value = ArgumentNullGuard.NotNull(value, nameof(value));
        state = ArgumentNullGuard.NotNull(state, nameof(state));
        while (value is IInvocationOperation { TargetMethod.Name: "ConfigureAwait" or "AsTask", Instance: { } instance } &&
            instance.Type is { } type && TotalLoweringContext.IsTaskType(type))
        { value = instance; }
        if (value is IInvocationOperation call)
        { return call; }
        return Symbol(value) is { } symbol && state.Tasks.TryGetValue(symbol, out var source) ? source : null;
    }

    private static ISymbol? Symbol(IOperation? value)
    {
        while (value is IConversionOperation { OperatorMethod: null } conversion)
        { value = conversion.Operand; }
        return value switch
        {
            ILocalReferenceOperation local => local.Local,
            IParameterReferenceOperation parameter => parameter.Parameter,
            IFieldReferenceOperation field => field.Field,
            _ => null
        };
    }

    private static bool IsContext(ITypeSymbol? type, INamedTypeSymbol dbContext)
    {
        dbContext = ArgumentNullGuard.NotNull(dbContext, nameof(dbContext));
        for (var current = type; current != null; current = current.BaseType)
        {
            if (SymbolEqualityComparer.Default.Equals(current, dbContext))
            { return true; }
        }
        return false;
    }
}
