namespace SharpProof.Analyzer;

// A copied ValueTask can share the same single-use source. Track possible
// origins at joins and propagate consumption around back edges.
internal static class ValueTaskDiagnostics
{
    internal static readonly DiagnosticDescriptor Rule = new(
        "SP0068", AnalyzerResources.Localizable(nameof(AnalyzerResources.SP0068_Title)),
        "{0}", "Safety", DiagnosticSeverity.Error, isEnabledByDefault: true,
        description: AnalyzerResources.Localizable(nameof(AnalyzerResources.SP0068_Description)),
        helpLinkUri: "https://github.com/alexyorke/SharpProof/blob/master/docs/diagnostic-examples.md#sp0068");

    private sealed class State
    {
        // Entry values are identified by their parameters. An assignment
        // introduces a separate origin so old aliases retain their history.
        internal Dictionary<ISymbol, HashSet<object>> Aliases { get; } = new(SymbolEqualityComparer.Default);
        internal HashSet<object> Consumed { get; } = [];
        internal HashSet<object> Completed { get; } = [];

        internal bool Merge(State other, bool first)
        {
            other = ArgumentNullGuard.NotNull(other, nameof(other));
            var changed = first;
            foreach (var symbol in Aliases.Keys.Concat(other.Aliases.Keys).Distinct(SymbolEqualityComparer.Default).ToArray())
            {
                var values = first ? new HashSet<object>() : Origins(symbol);
                var count = values.Count;
                values.UnionWith(other.Origins(symbol));
                changed |= values.Count != count;
                Aliases[symbol] = values;
            }
            var before = Consumed.Count;
            Consumed.UnionWith(other.Consumed);
            changed |= before != Consumed.Count;
            var completed = Completed.Count;
            if (first)
            { Completed.UnionWith(other.Completed); }
            else
            { Completed.IntersectWith(other.Completed); }
            return changed || completed != Completed.Count;
        }

        internal State Copy()
        {
            var result = new State();
            result.Merge(this, true);
            return result;
        }

        internal HashSet<object> Origins(ISymbol symbol)
        {
            symbol = ArgumentNullGuard.NotNull(symbol, nameof(symbol));
            return Aliases.TryGetValue(symbol, out var origins) ? origins : [symbol];
        }
    }

    internal static void Analyze(OperationBlockAnalysisContext context)
    {
        RepositoryParameterGuard.RequireInitialized(context.Equals(default(OperationBlockAnalysisContext)), nameof(context), "Value must be initialized.");
        foreach (var root in context.OperationBlocks)
        {
            if (!root.DescendantsAndSelf().Any(static operation => IsValueTask(operation.Type)) ||
                AnalyzerGeneratedCodePolicy.IsGenerated(context.OwningSymbol, root.Syntax.SyntaxTree, context.Compilation, context.CancellationToken))
            { continue; }
            var graph = context.GetControlFlowGraph(root);
            var states = new State?[graph.Blocks.Length];
            var pending = new Queue<BasicBlock>();
            var reported = new HashSet<(TextSpan Span, string Reason)>();
            states[0] = new State();
            pending.Enqueue(graph.Blocks[0]);
            while (pending.Count != 0)
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                var block = pending.Dequeue();
                var state = states[block.Ordinal]!.Copy();
                foreach (var operation in block.Operations)
                { Visit(operation, state, context, reported); }
                if (block.BranchValue is { } branch)
                { Visit(branch, state, context, reported); }
                Propagate(block.FallThroughSuccessor);
                Propagate(block.ConditionalSuccessor);

                void Propagate(ControlFlowBranch? edge)
                {
                    if (edge?.Destination is not { IsReachable: true } destination)
                    { return; }
                    var next = state.Copy();
                    if (block.ConditionKind != ControlFlowConditionKind.None &&
                        edge.IsConditionalSuccessor == (block.ConditionKind == ControlFlowConditionKind.WhenTrue) &&
                        block.BranchValue is IPropertyReferenceOperation { Property.Name: "IsCompleted" or "IsCompletedSuccessfully" } property &&
                        Variable(property.Instance) is { } value)
                    { next.Completed.UnionWith(next.Origins(value)); }
                    var first = states[destination.Ordinal] is null;
                    var entry = states[destination.Ordinal] ??= new State();
                    if (entry.Merge(next, first))
                    { pending.Enqueue(destination); }
                }
            }
        }
    }

    private static void Visit(IOperation operation, State state, OperationBlockAnalysisContext context, HashSet<(TextSpan Span, string Reason)> reported)
    {
        operation = ArgumentNullGuard.NotNull(operation, nameof(operation));
        state = ArgumentNullGuard.NotNull(state, nameof(state));
        RepositoryParameterGuard.RequireInitialized(context.Equals(default(OperationBlockAnalysisContext)), nameof(context), "Value must be initialized.");
        reported = ArgumentNullGuard.NotNull(reported, nameof(reported));
        context.CancellationToken.ThrowIfCancellationRequested();
        foreach (var child in operation.ChildOperations)
        { Visit(child, state, context, reported); }
        if (operation is ISimpleAssignmentOperation assignment && Variable(assignment.Target) is { } target)
        {
            var source = Variable(assignment.Value);
            state.Aliases[target] = source is null ? [assignment] : new(state.Origins(source));
            if (source is null)
            {
                state.Completed.Remove(assignment);
                if (assignment.Value is IDefaultValueOperation or IObjectCreationOperation { Arguments.Length: 0 } ||
                    assignment.Value is IObjectCreationOperation { Arguments.Length: 1 } creation &&
                    creation.Arguments[0].Parameter?.Type is { } type && type.TypeKind != TypeKind.Interface &&
                    !TotalLoweringContext.IsTaskType(type))
                { state.Completed.Add(assignment); }
            }
            return;
        }
        var receiver = operation switch
        {
            IAwaitOperation awaited => awaited.Operation,
            IInvocationOperation { TargetMethod.Name: "AsTask" } call => call.Instance,
            IPropertyReferenceOperation { Property.Name: "Result" } property => property.Instance,
            _ => null
        };
        if (Variable(receiver) is not { } symbol)
        { return; }
        var origins = state.Origins(symbol);
        if (operation is IPropertyReferenceOperation && !origins.IsSubsetOf(state.Completed))
        { Report("ValueTaskCompletionUnproved"); }
        if (state.Consumed.Overlaps(origins))
        { Report("ValueTaskRepeatedConsumption"); }
        state.Consumed.UnionWith(origins);

        void Report(string reason)
        {
            reason = ArgumentNullGuard.NotNull(reason, nameof(reason));
            if (reported.Add((operation.Syntax.Span, reason)))
            {
                var properties = ImmutableDictionary<string, string?>.Empty.Add("Reason", reason);
                context.ReportDiagnostic(Diagnostic.Create(Rule, operation.Syntax.GetLocation(), properties, reason));
            }
        }
    }

    private static ISymbol? Variable(IOperation? operation)
    {
        if (operation is IInvocationOperation { TargetMethod.Name: "ConfigureAwait" } configured)
        { operation = configured.Instance; }
        if (!IsValueTask(operation?.Type))
        { return null; }
        return operation switch
        {
            IParameterReferenceOperation parameter => parameter.Parameter,
            ILocalReferenceOperation local => local.Local,
            _ => null
        };
    }

    private static bool IsValueTask(ITypeSymbol? type)
    {
        // ConfigureAwait returns a wrapper that borrows the same consumption
        // right. Keep it in the alias map even when stored in another local.
        return type is { Name: "ValueTask" } && TotalLoweringContext.IsTaskType(type) ||
            type is INamedTypeSymbol { Name: "ConfiguredValueTaskAwaitable", Arity: 0 or 1 } wrapper &&
            SymbolEqualityComparer.Default.Equals(wrapper.OriginalDefinition, wrapper.ContainingAssembly.GetTypeByMetadataName(
                "System.Runtime.CompilerServices." + wrapper.MetadataName));
    }
}
