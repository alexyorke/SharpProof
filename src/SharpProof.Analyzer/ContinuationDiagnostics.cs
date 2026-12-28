using SharpProof.Frontend.Host;

namespace SharpProof.Analyzer;

internal static class ContinuationDiagnostics
{
    internal static readonly DiagnosticDescriptor Rule = new(
        "SP0071", AnalyzerResources.Localizable(nameof(AnalyzerResources.SP0071_Title)),
        "{0}", "Safety", DiagnosticSeverity.Error, isEnabledByDefault: true,
        description: AnalyzerResources.Localizable(nameof(AnalyzerResources.SP0071_Description)),
        helpLinkUri: "https://github.com/alexyorke/SharpProof/blob/master/docs/diagnostic-examples.md#sp0071",
        customTags: [WellKnownDiagnosticTags.CompilationEnd]);

    internal static void Register(CompilationStartAnalysisContext context)
    {
        context = RepositoryParameterGuard.ValidateInitialized(context, context.Compilation is null, nameof(context), "Value must be initialized.");
        context.RegisterOperationAction(Analyze, OperationKind.Invocation, OperationKind.PropertyReference);
        var asyncVoid = new ConcurrentDictionary<IMethodSymbol, Location>(SymbolEqualityComparer.Default);
        var handlers = new ConcurrentDictionary<IMethodSymbol, byte>(SymbolEqualityComparer.Default);
        context.RegisterSymbolAction(symbol =>
        {
            if (symbol.Symbol is IMethodSymbol { IsAsync: true, ReturnsVoid: true } method &&
                method.Locations.FirstOrDefault(static location => location.IsInSource) is { SourceTree: { } tree } location &&
                !AnalyzerGeneratedCodePolicy.IsGenerated(method, tree, symbol.Compilation, symbol.CancellationToken))
            { asyncVoid.TryAdd(method, location); }
        }, SymbolKind.Method);
        context.RegisterOperationAction(operation =>
        {
            if (operation.Operation is IEventAssignmentOperation { Adds: true, HandlerValue: IDelegateCreationOperation creation } &&
                creation.Target is IMethodReferenceOperation handler)
            { handlers.TryAdd(handler.Method.OriginalDefinition, 0); }
        }, OperationKind.EventAssignment);
        context.RegisterOperationAction(operation =>
        {
            if (operation.Operation is IAnonymousFunctionOperation { Symbol: { IsAsync: true, ReturnsVoid: true } } lambda &&
                lambda.Parent?.Parent is not IEventAssignmentOperation &&
                !AnalyzerGeneratedCodePolicy.IsGenerated(lambda.Symbol, lambda.Syntax.SyntaxTree, operation.Compilation, operation.CancellationToken))
            { Report(operation, "AsyncVoidUnobserved"); }
        }, OperationKind.AnonymousFunction);
        context.RegisterCompilationEndAction(end =>
        {
            foreach (var pair in asyncVoid)
            {
                end.CancellationToken.ThrowIfCancellationRequested();
                if (!handlers.ContainsKey(pair.Key.OriginalDefinition))
                {
                    var properties = ImmutableDictionary<string, string?>.Empty.Add("Reason", "AsyncVoidUnobserved").Add("Status", "Unknown");
                    end.ReportDiagnostic(Diagnostic.Create(Rule, pair.Value, properties, "AsyncVoidUnobserved"));
                }
            }
        });
    }

    private static void Analyze(OperationAnalysisContext context)
    {
        context = RepositoryParameterGuard.ValidateInitialized(context, context.Operation is null, nameof(context), "Value must be initialized.");
        if (context.ContainingSymbol is not IMethodSymbol method)
        { return; }
        if (context.Operation is IInvocationOperation { TargetMethod.Name: "Run", Parent: IAwaitOperation } scheduled &&
            TotalLoweringContext.IsTaskType(scheduled.TargetMethod.ContainingType) &&
            scheduled.Arguments.Length == 1 && scheduled.Arguments[0].Value is IDelegateCreationOperation { Target: IAnonymousFunctionOperation callback } &&
            callback.Body.Operations.Length == 1 &&
            callback.Body.Operations[0] is IReturnOperation { ReturnedValue: IInvocationOperation invoked } &&
            invoked.TargetMethod.IsAsync && !AnalyzerGeneratedCodePolicy.IsGenerated(method, scheduled.Syntax.SyntaxTree,
                context.Compilation, context.CancellationToken))
        {
            Report(context, "RedundantTaskRun");
            return;
        }
        var blocked = context.Operation switch
        {
            IPropertyReferenceOperation { Property.Name: "Result" } property => property.Instance,
            IInvocationOperation { TargetMethod.Name: "Wait" } wait => wait.Instance,
            IInvocationOperation { TargetMethod.Name: "GetResult", Instance: IInvocationOperation { TargetMethod.Name: "GetAwaiter" } awaiter } => awaiter.Instance,
            _ => null
        };
        var sleep = context.Operation is IInvocationOperation { TargetMethod.Name: "Sleep" } invocation &&
            SymbolEqualityComparer.Default.Equals(invocation.TargetMethod.ContainingType, context.Compilation.GetTypeByMetadataName("System.Threading.Thread"));
        if (!sleep && (blocked?.Type is not { } type || !TotalLoweringContext.IsTaskType(type)))
        { return; }
        if (AnalyzerGeneratedCodePolicy.IsGenerated(method, context.Operation.Syntax.SyntaxTree, context.Compilation, context.CancellationToken))
        { return; }
        var sta = context.Compilation.GetTypeByMetadataName("System.STAThreadAttribute");
        var singleThread = sta != null && method.GetAttributes().Any(attribute => SymbolEqualityComparer.Default.Equals(attribute.AttributeClass, sta));
        var reason = OperationAncestors.Of(context.Operation).Any(static operation => operation is ILockOperation) ? "BlockingUnderLock" :
            method.IsAsync ? "BlockingAsyncPath" :
            method.MethodKind == MethodKind.StaticConstructor && !sleep ? "StaticConstructorWait" :
            singleThread && blocked is IInvocationOperation call && CapturesContext(context, call.TargetMethod) ? "CapturedContinuationWait" : null;
        if (reason is null)
        { return; }
        var properties = ImmutableDictionary<string, string?>.Empty.Add("Reason", reason);
        if (reason == "CapturedContinuationWait" && blocked is IInvocationOperation source &&
            IsDirectCapture(context, source.TargetMethod))
        {
            properties = properties.Add("Status", "Refuted")
                .Add("Assumption", "SingleThreadSynchronizationContext");
        }
        context.ReportDiagnostic(Diagnostic.Create(Rule, context.Operation.Syntax.GetLocation(), properties, reason));
    }

    private static void Report(OperationAnalysisContext context, string reason)
    {
        context = RepositoryParameterGuard.ValidateInitialized(context, context.Operation is null, nameof(context), "Value must be initialized.");
        reason = ArgumentNullGuard.NotNull(reason, nameof(reason));
        var properties = ImmutableDictionary<string, string?>.Empty.Add("Reason", reason).Add("Status", "Unknown");
        context.ReportDiagnostic(Diagnostic.Create(Rule, context.Operation.Syntax.GetLocation(), properties, reason));
    }

    // A single unconditional delay can suspend before the blocking caller
    // returns. Under the stated context assumption its continuation needs
    // the very thread occupied by the wait.
    private static bool IsDirectCapture(OperationAnalysisContext context, IMethodSymbol method)
    {
        context = RepositoryParameterGuard.ValidateInitialized(context, context.Operation is null, nameof(context), "Value must be initialized.");
        method = ArgumentNullGuard.NotNull(method, nameof(method));
        if (!method.IsAsync || method.DeclaringSyntaxReferences.Length != 1 ||
            method.DeclaringSyntaxReferences[0].GetSyntax(context.CancellationToken) is not Microsoft.CodeAnalysis.CSharp.Syntax.MethodDeclarationSyntax declaration ||
            declaration.Body?.Statements.Count != 1)
        { return false; }
        var model = CompilationModelProvider.GetSemanticModel(context.Compilation, declaration.SyntaxTree);
        return model.GetOperation(declaration.Body.Statements[0], context.CancellationToken) is IExpressionStatementOperation statement &&
            statement.Operation is IAwaitOperation { Operation: IInvocationOperation { TargetMethod.Name: "Delay", Arguments.Length: 1 } delay } &&
            TotalLoweringContext.IsTaskType(delay.TargetMethod.ContainingType) &&
            delay.Arguments[0].Value.ConstantValue is { HasValue: true, Value: int duration } && duration > 0;
    }

    internal static string ClassifyLocalWaits(IBlockOperation block)
    {
        block = ArgumentNullGuard.NotNull(block, nameof(block));
        // A direct return of the already completed task has no wait edge.
        return block.Operations.Length == 1 && block.Operations[0] is IReturnOperation returned &&
            returned.ReturnedValue is IConversionOperation { Operand: IPropertyReferenceOperation { Property.Name: "CompletedTask" } property } &&
            TotalLoweringContext.IsTaskType(property.Property.ContainingType) ? "Proven" : "Unknown";
    }

    // Follow awaited source calls. ConfigureAwait(false) suppresses capture at
    // its own site but cannot remove a capture inside the called method.
    private static bool CapturesContext(OperationAnalysisContext context, IMethodSymbol target)
    {
        context = RepositoryParameterGuard.ValidateInitialized(context, context.Operation is null, nameof(context), "Value must be initialized.");
        target = ArgumentNullGuard.NotNull(target, nameof(target));
        var pending = new Stack<IMethodSymbol>();
        var visited = new HashSet<IMethodSymbol>(SymbolEqualityComparer.Default);
        pending.Push(target.OriginalDefinition);
        while (pending.Count != 0)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            var method = pending.Pop();
            if (!visited.Add(method) || method.DeclaringSyntaxReferences.Length != 1 ||
                !SymbolEqualityComparer.Default.Equals(method.ContainingAssembly, context.Compilation.Assembly))
            { continue; }
            var syntax = method.DeclaringSyntaxReferences[0].GetSyntax(context.CancellationToken);
            if (!SourceBodyGraphs.IsBodyDeclaration(syntax))
            { continue; }
            var graph = CompilationModelProvider.GetCalleeGraph(context.Compilation, syntax, context.CancellationToken);
            if (graph is null)
            { continue; }
            foreach (var block in graph.Blocks)
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                if (!block.IsReachable)
                { continue; }
                var roots = block.BranchValue is { } branch ? block.Operations.Add(branch) : block.Operations;
                foreach (var operation in roots.SelectMany(static root => root.DescendantsAndSelf()))
                {
                    if (operation is not IAwaitOperation awaited)
                    { continue; }
                    var operand = awaited.Operation;
                    if (operand is not IInvocationOperation { TargetMethod.Name: "ConfigureAwait", Arguments.Length: 1 } configured ||
                        configured.Arguments[0].Value.ConstantValue is not { HasValue: true, Value: false } ||
                        !TotalLoweringContext.IsTaskType(configured.TargetMethod.ContainingType))
                    { return true; }
                    if (configured.Instance is IInvocationOperation nested)
                    { pending.Push(nested.TargetMethod.OriginalDefinition); }
                }
                if (block.FallThroughSuccessor?.Semantics == ControlFlowBranchSemantics.Return &&
                    block.BranchValue is IInvocationOperation returned)
                { pending.Push(returned.TargetMethod.OriginalDefinition); }
            }
        }
        return false;
    }
}
