namespace SharpProof.Analyzer;

internal static class ResourceLifetimeDiagnostics
{
    internal static readonly DiagnosticDescriptor Rule = new(
        "SP0069", AnalyzerResources.Localizable(nameof(AnalyzerResources.SP0069_Title)),
        "{0}", "Safety", DiagnosticSeverity.Error, isEnabledByDefault: true,
        description: AnalyzerResources.Localizable(nameof(AnalyzerResources.SP0069_Description)),
        helpLinkUri: "https://github.com/alexyorke/SharpProof/blob/master/docs/diagnostic-examples.md#sp0069");

    internal static void Analyze(OperationBlockAnalysisContext context)
    {
        RepositoryParameterGuard.RequireInitialized(context.Equals(default(OperationBlockAnalysisContext)), nameof(context), "Value must be initialized.");
        var disposable = context.Compilation.GetTypeByMetadataName("System.IDisposable");
        var asyncDisposable = context.Compilation.GetTypeByMetadataName("System.IAsyncDisposable");
        var pool = context.Compilation.GetTypeByMetadataName("System.Buffers.ArrayPool`1");
        var memoryPool = context.Compilation.GetTypeByMetadataName("System.Buffers.MemoryPool`1");
        var objectPool = context.Compilation.GetTypeByMetadataName("Microsoft.Extensions.ObjectPool.ObjectPool`1");
        foreach (var body in context.OperationBlocks)
        {
            if (AnalyzerGeneratedCodePolicy.IsGenerated(context.OwningSymbol, body.Syntax.SyntaxTree, context.Compilation, context.CancellationToken))
            { continue; }
            foreach (var operation in body.DescendantsAndSelf())
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                if (operation is IExpressionStatementOperation statement &&
                    (statement.Operation is ISimpleAssignmentOperation { Target: IDiscardOperation } discard
                        ? discard.Value : statement.Operation) is { } discarded &&
                    FreshOwner(context.Compilation, discarded, disposable, asyncDisposable, context.CancellationToken))
                { Report(context.ReportDiagnostic, discarded, "DisposalUnproved"); }
                if (operation is not IVariableDeclaratorOperation declaration || InitialValue(declaration) is not { } value)
                { continue; }
                var rented = value is IInvocationOperation { TargetMethod.Name: "Rent" } rent && IsPool(rent, pool);
                var borrowed = value is IInvocationOperation { TargetMethod.Name: "Get" } get && IsPool(get, objectPool);
                var owner = value is IInvocationOperation { TargetMethod.Name: "Rent" } memory && IsPool(memory, memoryPool);
                if (!rented && !borrowed && !owner &&
                    !FreshOwner(context.Compilation, value, disposable, asyncDisposable, context.CancellationToken))
                { continue; }
                var scope = OperationAncestors.Of(declaration).OfType<IBlockOperation>().FirstOrDefault();
                if (scope is not null && (rented || borrowed || owner ||
                    context.OwningSymbol is not IMethodSymbol { IsStatic: true, IsAsync: false } || !ReturnsLocal(scope, declaration)))
                { Check(context.Compilation, context.ReportDiagnostic, scope, declaration, rented || borrowed, borrowed ? objectPool : pool, context.CancellationToken); }
            }
        }
    }

    // In VB the declaration can carry an initializer shared by all its
    // declarators (Dim a, b As New D). Each local has its own lifetime.
    private static IOperation? InitialValue(IVariableDeclaratorOperation declaration)
    {
        declaration = ArgumentNullGuard.NotNull(declaration, nameof(declaration));
        return declaration.Initializer?.Value ?? (declaration.Parent as IVariableDeclarationOperation)?.Initializer?.Value;
    }

    // Only a straight-line return of the sole fresh local transfers its
    // obligation without a cleanup, alias, mutation or intervening throw.
    private static bool ReturnsLocal(IBlockOperation body, IVariableDeclaratorOperation declaration)
    {
        body = ArgumentNullGuard.NotNull(body, nameof(body));
        declaration = ArgumentNullGuard.NotNull(declaration, nameof(declaration));
        return !declaration.Symbol.IsUsing && body.Parent is IMethodBodyOperation &&
            body.Operations.Length == 2 &&
            body.Operations[0] is IVariableDeclarationGroupOperation { Declarations.Length: 1 } group &&
            body.Operations[1] is IReturnOperation { ReturnedValue: ILocalReferenceOperation local } &&
            group.Declarations[0].Declarators.Length == 1 &&
            SymbolEqualityComparer.Default.Equals(local.Local, declaration.Symbol);
    }

    private static bool FreshOwner(Compilation compilation, IOperation value, INamedTypeSymbol? disposable,
        INamedTypeSymbol? asyncDisposable, CancellationToken cancellation)
    {
        compilation = ArgumentNullGuard.NotNull(compilation, nameof(compilation));
        value = ArgumentNullGuard.NotNull(value, nameof(value));
        HashSet<IMethodSymbol>? visited = null;
        while (true)
        {
            cancellation.ThrowIfCancellationRequested();
            if (value is IConversionOperation { IsImplicit: true, Conversion.IsReference: true, OperatorMethod: null } conversion)
            { value = conversion.Operand; }
            if (value is not IInvocationOperation call)
            {
                return value is IObjectCreationOperation { Type: { } type } &&
                    type.AllInterfaces.Any(iface => SymbolEqualityComparer.Default.Equals(iface, disposable) ||
                        SymbolEqualityComparer.Default.Equals(iface, asyncDisposable));
            }
            var helper = call.TargetMethod;
            if (!helper.IsStatic || helper.ReturnsVoid || helper.IsAsync || helper.DeclaringSyntaxReferences.Length != 1 ||
                !SymbolEqualityComparer.Default.Equals(helper.ContainingAssembly, compilation.Assembly) ||
                !(visited ??= new HashSet<IMethodSymbol>(SymbolEqualityComparer.Default)).Add(helper.OriginalDefinition))
            { return false; }
            var syntax = helper.DeclaringSyntaxReferences[0].GetSyntax(cancellation);
            var model = SharpProof.Frontend.Host.CompilationModelProvider.GetSemanticModel(compilation, syntax.SyntaxTree);
            var operation = model.GetOperation(syntax, cancellation);
            var body = operation is IMethodBodyOperation method ? method.BlockBody ?? method.ExpressionBody :
                (operation as ILocalFunctionOperation)?.Body;
            if (body is null)
            { return false; }
            if (body.Operations.Length == 1 && body.Operations[0] is IReturnOperation { ReturnedValue: { } result })
            { value = result; }
            else if (body.Operations.FirstOrDefault() is IVariableDeclarationGroupOperation { Declarations.Length: 1 } group &&
                group.Declarations[0].Declarators.FirstOrDefault() is { Initializer.Value: { } initial } local && ReturnsLocal(body, local))
            { value = initial; }
            else
            { return false; }
        }
    }

    private static bool IsPool(IInvocationOperation invocation, INamedTypeSymbol? pool)
    {
        invocation = ArgumentNullGuard.NotNull(invocation, nameof(invocation));
        return pool != null && SymbolEqualityComparer.Default.Equals(invocation.TargetMethod.ContainingType.OriginalDefinition, pool);
    }

    internal static string Check(Compilation compilation, Action<Diagnostic> report,
        IBlockOperation scope, IVariableDeclaratorOperation declaration, bool rented, INamedTypeSymbol? pool, CancellationToken cancellation)
    {
        compilation = ArgumentNullGuard.NotNull(compilation, nameof(compilation));
        report = ArgumentNullGuard.NotNull(report, nameof(report));
        scope = ArgumentNullGuard.NotNull(scope, nameof(scope));
        declaration = ArgumentNullGuard.NotNull(declaration, nameof(declaration));
        var automatic = declaration.Symbol.IsUsing && !rented;
        var aliases = new HashSet<ILocalSymbol>(SymbolEqualityComparer.Default) { declaration.Symbol };
        var origin = (InitialValue(declaration) as IInvocationOperation)?.Instance;
        if (origin is IParameterReferenceOperation { Parameter.RefKind: RefKind.None } receiver &&
            scope.Descendants().Any(operation => operation is IAssignmentOperation { Target: IParameterReferenceOperation target } &&
                SymbolEqualityComparer.Default.Equals(target.Parameter, receiver.Parameter) ||
                operation is IArgumentOperation { Parameter.RefKind: RefKind.Ref or RefKind.Out, Value: IParameterReferenceOperation argument } &&
                SymbolEqualityComparer.Default.Equals(argument.Parameter, receiver.Parameter)))
        { origin = null; }
        var pending = new HashSet<ILocalSymbol>(SymbolEqualityComparer.Default);
        var unobserved = false;
        var released = false;
        var escaped = false;
        var unprotected = false;
        var afterDeclaration = false;
        var straightLine = true;
        var violation = false;
        foreach (var statement in scope.Operations)
        {
            cancellation.ThrowIfCancellationRequested();
            if (!afterDeclaration)
            {
                afterDeclaration = statement.Syntax.Span.Contains(declaration.Syntax.Span);
                continue;
            }
            if (statement is IVariableDeclarationGroupOperation group)
            {
                foreach (var local in group.DescendantsAndSelf().OfType<IVariableDeclaratorOperation>())
                {
                    var initial = InitialValue(local);
                    if (initial is ILocalReferenceOperation copy && aliases.Contains(copy.Local) ||
                        initial is IPropertyReferenceOperation { Property.Name: "Memory", Instance: ILocalReferenceOperation owner } &&
                        aliases.Contains(owner.Local))
                    { aliases.Add(local.Symbol); }
                }
            }
            if (statement is IReturnOperation { ReturnedValue: ILocalReferenceOperation returned } && aliases.Contains(returned.Local))
            { escaped = true; }
            if (statement is IExpressionStatementOperation { Operation: ISimpleAssignmentOperation assignment })
            {
                var copied = assignment.Value is ILocalReferenceOperation stored && aliases.Contains(stored.Local);
                if (assignment.Target is IFieldReferenceOperation && copied)
                { escaped = true; }
                if (assignment.Target is ILocalReferenceOperation target)
                {
                    if (copied)
                    { aliases.Add(target.Local); }
                    else
                    { aliases.Remove(target.Local); }
                }
            }
            // An asynchronous borrower must finish before the owner can
            // release the underlying storage, even inside a finally.
            if (statement is IExpressionStatementOperation { Operation: IAwaitOperation { Operation: ILocalReferenceOperation observed } })
            { pending.Remove(observed.Local); }
            foreach (var call in statement.DescendantsAndSelf().OfType<IInvocationOperation>())
            {
                if (!TotalLoweringContext.IsTaskType(call.TargetMethod.ReturnType) ||
                    !call.Arguments.Any(argument => argument.DescendantsAndSelf().OfType<ILocalReferenceOperation>().Any(local => aliases.Contains(local.Local))) ||
                    call.Parent is IAwaitOperation)
                { continue; }
                if (call.Parent is IVariableInitializerOperation { Parent: IVariableDeclaratorOperation task })
                { pending.Add(task.Symbol); }
                else if (call.Parent is IVariableInitializerOperation { Parent: IVariableDeclarationOperation { Declarators.Length: 1 } groupTask })
                { pending.Add(groupTask.Declarators[0].Symbol); }
                else
                { unobserved = true; }
            }
            if (statement is ITryOperation { Finally: { } cleanup } &&
                cleanup.Operations.Length == 1 && Release(compilation, cleanup.Operations[0], aliases, rented, pool, origin, cancellation))
            {
                if (unobserved || pending.Count != 0)
                { Report(report, cleanup, "PendingResourceUse"); violation = true; }
                if (released || automatic)
                { Report(report, cleanup, "RepeatedRelease"); }
                straightLine = false;
                released = true;
                continue;
            }
            if (Release(compilation, statement, aliases, rented, pool, origin, cancellation))
            {
                if (unobserved || pending.Count != 0)
                { Report(report, statement, "PendingResourceUse"); violation = true; }
                if (released || automatic)
                {
                    Report(report, statement, "RepeatedRelease");
                    violation = true;
                }
                released = true;
                continue;
            }
            straightLine &= statement is IReturnOperation or IVariableDeclarationGroupOperation or IExpressionStatementOperation &&
                !statement.Descendants().Any(static child => child is IConditionalOperation or IInvocationOperation or IAwaitOperation or IAnonymousFunctionOperation);
            if (released)
            {
                foreach (var reference in statement.DescendantsAndSelf().OfType<ILocalReferenceOperation>())
                {
                    if (aliases.Contains(reference.Local))
                    {
                        Report(report, reference, "UseAfterRelease");
                        violation = true;
                    }
                }
            }
            else if (!escaped && statement.DescendantsAndSelf().Any(static operation =>
                operation is IInvocationOperation or IAwaitOperation or IThrowOperation or IReturnOperation or IObjectCreationOperation))
            { unprotected = true; }
        }
        if (automatic)
        {
            if (escaped)
            { Report(report, declaration, "UseAfterRelease"); return "Unknown"; }
            if (unobserved || pending.Count != 0)
            { Report(report, declaration, "PendingResourceUse"); return "Unknown"; }
            return violation || released ? "Unknown" : "Proven";
        }
        if (escaped && !released)
        { Report(report, declaration, "OwnershipTransferUnproved"); }
        else if (!released)
        { Report(report, declaration, rented ? "PoolReturnUnproved" : "DisposalUnproved"); }
        else if (unprotected && !violation)
        { Report(report, declaration, "ExceptionalCleanupUnproved"); }
        if (!straightLine || !afterDeclaration || escaped)
        { return "Unknown"; }
        if (violation || !released)
        { return "Refuted"; }
        return unprotected ? "Unknown" : "Proven";
    }

    private static bool Release(Compilation compilation, IOperation statement, HashSet<ILocalSymbol> aliases,
        bool rented, INamedTypeSymbol? pool, IOperation? origin, CancellationToken cancellation)
    {
        compilation = ArgumentNullGuard.NotNull(compilation, nameof(compilation));
        statement = ArgumentNullGuard.NotNull(statement, nameof(statement));
        aliases = ArgumentNullGuard.NotNull(aliases, nameof(aliases));
        if (statement is not IExpressionStatementOperation expression)
        { return false; }
        var operation = expression.Operation is IAwaitOperation awaited ? awaited.Operation : expression.Operation;
        if (operation is not IInvocationOperation invocation)
        { return false; }
        if (invocation.TargetMethod is { IsStatic: true, DeclaringSyntaxReferences.Length: 1 } helper &&
            invocation.Arguments.Length == 1 && invocation.Arguments[0].Value is ILocalReferenceOperation passed &&
            aliases.Contains(passed.Local) && helper.Parameters.Length == 1 && helper.Parameters[0].RefKind == RefKind.None)
        {
            return ReleasesParameter(compilation, helper, rented, pool, origin, cancellation);
        }
        if (rented)
        {
            if (invocation.TargetMethod.Name != "Return" || !IsPool(invocation, pool) ||
                invocation.Arguments.FirstOrDefault()?.Value is not ILocalReferenceOperation buffer || !aliases.Contains(buffer.Local))
            { return false; }
            return SameSharedPool(origin, invocation.Instance);
        }
        return invocation.Instance is ILocalReferenceOperation handle && aliases.Contains(handle.Local) &&
            (invocation.TargetMethod.Name == "Dispose" || invocation.TargetMethod.Name == "DisposeAsync" && expression.Operation is IAwaitOperation);
    }

    // Follow only calls whose parameter is passed directly along every exit.
    // A finally can discharge the obligation even if the protected body throws.
    private static bool ReleasesParameter(Compilation compilation, IMethodSymbol helper, bool rented,
        INamedTypeSymbol? pool, IOperation? origin, CancellationToken cancellation)
    {
        compilation = ArgumentNullGuard.NotNull(compilation, nameof(compilation));
        helper = ArgumentNullGuard.NotNull(helper, nameof(helper));
        var visited = new HashSet<IMethodSymbol>(SymbolEqualityComparer.Default);
        while (visited.Add(helper.OriginalDefinition))
        {
            cancellation.ThrowIfCancellationRequested();
            if (!helper.IsStatic || helper.Parameters.Length != 1 || helper.Parameters[0].RefKind != RefKind.None ||
                helper.DeclaringSyntaxReferences.Length != 1 || !SymbolEqualityComparer.Default.Equals(helper.ContainingAssembly, compilation.Assembly))
            { return false; }
            var syntax = helper.DeclaringSyntaxReferences[0].GetSyntax(cancellation);
            var model = SharpProof.Frontend.Host.CompilationModelProvider.GetSemanticModel(compilation, syntax.SyntaxTree);
            if (model.GetOperation(syntax, cancellation) is not IMethodBodyOperation method ||
                (method.BlockBody ?? method.ExpressionBody) is not { Operations.Length: 1 } body)
            { return false; }
            var statement = body.Operations[0];
            if (statement is ITryOperation { Finally.Operations.Length: 1 } attempt)
            {
                if (attempt.Body.Descendants().OfType<IParameterReferenceOperation>().Any())
                { return false; }
                statement = attempt.Finally!.Operations[0];
            }
            if (statement is not IExpressionStatementOperation { Operation: IInvocationOperation call })
            { return false; }
            if (!rented && call.TargetMethod.Name == "Dispose" && call.Arguments.IsEmpty &&
                call.Instance is IParameterReferenceOperation reference &&
                SymbolEqualityComparer.Default.Equals(reference.Parameter, helper.Parameters[0]))
            { return true; }
            if (call.Arguments.FirstOrDefault()?.Value is not IParameterReferenceOperation passed ||
                !SymbolEqualityComparer.Default.Equals(passed.Parameter, helper.Parameters[0]))
            { return false; }
            if (rented && call.TargetMethod.Name == "Return" && IsPool(call, pool))
            { return SameSharedPool(origin, call.Instance); }
            if (call.Arguments.Length != 1)
            { return false; }
            helper = call.TargetMethod;
        }
        return false;
    }

    private static bool SameSharedPool(IOperation? origin, IOperation? destination)
    {
        return origin is IParameterReferenceOperation { Parameter.RefKind: RefKind.None } parameter &&
            destination is IParameterReferenceOperation returnedParameter &&
            SymbolEqualityComparer.Default.Equals(parameter.Parameter, returnedParameter.Parameter) ||
            origin is IPropertyReferenceOperation { Property.Name: "Shared", Property.IsStatic: true } shared &&
            destination is IPropertyReferenceOperation returned &&
            SymbolEqualityComparer.Default.Equals(shared.Property, returned.Property);
    }

    private static void Report(Action<Diagnostic> report, IOperation operation, string reason)
    {
        report = ArgumentNullGuard.NotNull(report, nameof(report));
        operation = ArgumentNullGuard.NotNull(operation, nameof(operation));
        reason = ArgumentNullGuard.NotNull(reason, nameof(reason));
        var properties = ImmutableDictionary<string, string?>.Empty.Add("Reason", reason);
        report(Diagnostic.Create(Rule, operation.Syntax.GetLocation(), properties, reason));
    }
}
