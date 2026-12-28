namespace SharpProof.Analyzer;

internal static class SharedAccessDiagnostics
{
    internal static readonly DiagnosticDescriptor Rule = new(
        "SP0074", AnalyzerResources.Localizable(nameof(AnalyzerResources.SP0074_Title)),
        "{0}", "Safety", DiagnosticSeverity.Error, isEnabledByDefault: true,
        description: AnalyzerResources.Localizable(nameof(AnalyzerResources.SP0074_Description)),
        helpLinkUri: "https://github.com/alexyorke/SharpProof/blob/master/docs/diagnostic-examples.md#sp0074");

    internal static void Register(CompilationStartAnalysisContext context)
    {
        context = RepositoryParameterGuard.ValidateInitialized(context, context.Compilation is null, nameof(context), "Value must be initialized.");
        context.RegisterOperationAction(Analyze, OperationKind.Invocation);
    }

    private static void Analyze(OperationAnalysisContext context)
    {
        context = RepositoryParameterGuard.ValidateInitialized(context, context.Operation is null, nameof(context), "Value must be initialized.");
        if (context.Operation is not IInvocationOperation call ||
            call.TargetMethod.Name is not ("Run" or "For" or "ForEach" or "Invoke"))
        { return; }
        var task = call.TargetMethod.Name == "Run" && TotalLoweringContext.IsTaskType(call.TargetMethod.ContainingType);
        var parallel = SymbolEqualityComparer.Default.Equals(call.TargetMethod.ContainingType,
            context.Compilation.GetTypeByMetadataName("System.Threading.Tasks.Parallel"));
        if (!task && !parallel || task && call.Parent is IAwaitOperation || AnalyzerGeneratedCodePolicy.IsGenerated(context.ContainingSymbol, call.Syntax.SyntaxTree,
            context.Compilation, context.CancellationToken))
        { return; }
        var block = OperationAncestors.Of(call).OfType<IBlockOperation>().FirstOrDefault();
        if (block is null)
        { return; }
        var callbacks = call.Arguments.SelectMany(static argument => argument.Descendants()).OfType<IAnonymousFunctionOperation>();
        var accesses = new List<Access>();
        foreach (var callback in callbacks)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            Collect(callback.Body, null, context, accesses);
        }
        foreach (var target in call.Arguments.SelectMany(static argument => argument.Descendants()).OfType<IMethodReferenceOperation>())
        {
            if (target.Method.IsStatic || target.Instance is IInstanceReferenceOperation)
            { CollectCallee(target.Method, target, context, accesses); }
        }
        if (accesses.Count == 0)
        { return; }
        var competing = parallel ? accesses : new List<Access>();
        if (task)
        {
            foreach (var statement in block.Operations)
            {
                if (statement.Syntax.SpanStart >= call.Syntax.Span.End)
                { Collect(statement, null, context, competing); }
            }
        }
        foreach (var access in accesses)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            foreach (var other in competing)
            {
                var field = access.Field;
                if (!SymbolEqualityComparer.Default.Equals(field.Field, other.Field.Field) ||
                    !Writes(field) && !Writes(other.Field) || SameLock(access, other))
                { continue; }
                var properties = ImmutableDictionary<string, string?>.Empty.Add("Reason", "UnsynchronizedSharedAccess")
                    .Add("Field", field.Field.GetDocumentationCommentId() ?? field.Field.Name);
                if (task && ReferenceEquals(field, access.Site) && ReferenceEquals(other.Field, other.Site) &&
                    IsDirectConflict(block, call, field, other.Field))
                { properties = properties.Add("Status", "Refuted"); }
                context.ReportDiagnostic(Diagnostic.Create(Rule, access.Site.Syntax.GetLocation(), properties, field.Field.Name));
                break;
            }
        }
    }

    private sealed record Access(IFieldReferenceOperation Field, IOperation Site, IFieldSymbol? Lock)
    {
        public IFieldReferenceOperation Field { get; init; } = Field ?? throw new ArgumentNullException(nameof(Field));
        public IOperation Site { get; init; } = Site ?? throw new ArgumentNullException(nameof(Site));
    }

    private static void CollectCallee(IMethodSymbol method, IOperation site, OperationAnalysisContext context, List<Access> accesses)
    {
        method = ArgumentNullGuard.NotNull(method, nameof(method));
        site = ArgumentNullGuard.NotNull(site, nameof(site));
        context = RepositoryParameterGuard.ValidateInitialized(context, context.Operation is null, nameof(context), "Value must be initialized.");
        accesses = ArgumentNullGuard.NotNull(accesses, nameof(accesses));
        if (Body(method, context) is { } body)
        { Collect(body, site, context, accesses); }
    }

    private static IOperation? Body(IMethodSymbol method, OperationAnalysisContext context)
    {
        method = ArgumentNullGuard.NotNull(method, nameof(method));
        context = RepositoryParameterGuard.ValidateInitialized(context, context.Operation is null, nameof(context), "Value must be initialized.");
        if (method.DeclaringSyntaxReferences.Length != 1 || method.IsAbstract || method.IsVirtual && !method.IsSealed ||
            !SymbolEqualityComparer.Default.Equals(method.ContainingAssembly, context.Compilation.Assembly))
        { return null; }
        var syntax = method.DeclaringSyntaxReferences[0].GetSyntax(context.CancellationToken);
        var model = SharpProof.Frontend.Host.CompilationModelProvider.GetSemanticModel(context.Compilation, syntax.SyntaxTree);
        return model.GetOperation(syntax, context.CancellationToken);
    }

    private static void Collect(IOperation root, IOperation? site, OperationAnalysisContext context, List<Access> accesses)
    {
        root = ArgumentNullGuard.NotNull(root, nameof(root));
        context = RepositoryParameterGuard.ValidateInitialized(context, context.Operation is null, nameof(context), "Value must be initialized.");
        accesses = ArgumentNullGuard.NotNull(accesses, nameof(accesses));
        var visited = new HashSet<IMethodSymbol>(SymbolEqualityComparer.Default);
        var pending = new Stack<(IOperation Body, IOperation? Site, IFieldSymbol? Lock)>();
        pending.Push((root, site, site is null ? null : HeldLock(site)));
        while (pending.Count != 0)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            var current = pending.Pop();
            foreach (var operation in current.Body.DescendantsAndSelf())
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                if (operation is IFieldReferenceOperation field && !field.Field.IsReadOnly && !field.Field.IsConst &&
                    (field.Field.IsStatic || field.Instance is IInstanceReferenceOperation))
                { accesses.Add(new(field, current.Site ?? field, HeldLock(field) ?? current.Lock)); }
                if (operation is IInvocationOperation call && (call.TargetMethod.IsStatic || call.Instance is IInstanceReferenceOperation) &&
                    visited.Add(call.TargetMethod.OriginalDefinition) && Body(call.TargetMethod, context) is { } body)
                { pending.Push((body, current.Site ?? call, HeldLock(call) ?? current.Lock)); }
            }
        }
    }

    private static IFieldSymbol? HeldLock(IOperation operation)
    {
        operation = ArgumentNullGuard.NotNull(operation, nameof(operation));
        var locked = OperationAncestors.Of(operation).OfType<ILockOperation>().FirstOrDefault()?.LockedValue;
        return locked is IFieldReferenceOperation { Field.IsReadOnly: true } field &&
            (field.Field.IsStatic || field.Instance is IInstanceReferenceOperation) ? field.Field : null;
    }

    // The callback can execute between the read and write of the caller's
    // increment. Restrict witnesses to adjacent, unconditional operations.
    private static bool IsDirectConflict(IBlockOperation block, IInvocationOperation call,
        IFieldReferenceOperation field, IFieldReferenceOperation other)
    {
        block = ArgumentNullGuard.NotNull(block, nameof(block));
        call = ArgumentNullGuard.NotNull(call, nameof(call));
        field = ArgumentNullGuard.NotNull(field, nameof(field));
        other = ArgumentNullGuard.NotNull(other, nameof(other));
        if (!field.Field.IsStatic || field.Field.Type.SpecialType != SpecialType.System_Int32 ||
            field.Parent is not IIncrementOrDecrementOperation { Parent: IOperation operation } ||
            operation is not (IReturnOperation or IExpressionStatementOperation) ||
            operation.Parent is not IBlockOperation { Parent: IAnonymousFunctionOperation } callback ||
            callback.Operations.Length > 2 || !ReferenceEquals(callback.Operations[0], operation) ||
            other.Parent is not IIncrementOrDecrementOperation { Parent: IExpressionStatementOperation write } ||
            call.Parent is not IExpressionStatementOperation start)
        { return false; }
        var index = block.Operations.IndexOf(start);
        return index >= 0 && index + 1 < block.Operations.Length && ReferenceEquals(block.Operations[index + 1], write);
    }

    internal static string ClassifyLocalAccesses(IBlockOperation block)
    {
        block = ArgumentNullGuard.NotNull(block, nameof(block));
        // A synchronous region containing only field operations and locks
        // introduces no concurrent callback within the method.
        return block.Descendants().All(static operation => operation is IBlockOperation or ILockOperation or
            IExpressionStatementOperation or IIncrementOrDecrementOperation or IFieldReferenceOperation or
            IInstanceReferenceOperation or IReturnOperation or IConversionOperation or ILiteralOperation)
            ? "Proven" : "Unknown";
    }

    private static bool Writes(IFieldReferenceOperation field)
    {
        field = ArgumentNullGuard.NotNull(field, nameof(field));
        return field.Parent is IIncrementOrDecrementOperation ||
            field.Parent is IAssignmentOperation assignment && ReferenceEquals(assignment.Target, field);
    }

    private static bool SameLock(Access left, Access right)
    {
        left = ArgumentNullGuard.NotNull(left, nameof(left));
        right = ArgumentNullGuard.NotNull(right, nameof(right));
        return left.Lock != null && SymbolEqualityComparer.Default.Equals(left.Lock, right.Lock);
    }
}
