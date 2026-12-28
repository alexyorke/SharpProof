namespace SharpProof.Analyzer;

internal sealed class OwnershipDiagnostics
{
    internal static readonly DiagnosticDescriptor Rule = new(
        "SP0078", AnalyzerResources.Localizable(nameof(AnalyzerResources.SP0078_Title)),
        "{0}", "Safety", DiagnosticSeverity.Error, isEnabledByDefault: true,
        description: AnalyzerResources.Localizable(nameof(AnalyzerResources.SP0078_Description)),
        helpLinkUri: "https://github.com/alexyorke/SharpProof/blob/master/docs/diagnostic-examples.md#sp0078");

    private readonly INamedTypeSymbol? _local;
    private readonly INamedTypeSymbol? _unique;
    private readonly INamedTypeSymbol? _sync;
    private readonly INamedTypeSymbol? _affinity;
    private readonly INamedTypeSymbol? _marshal;
    private readonly INamedTypeSymbol? _sta;
    private readonly INamedTypeSymbol? _parallel;

    private OwnershipDiagnostics(Compilation compilation)
    {
        compilation = ArgumentNullGuard.NotNull(compilation, nameof(compilation));
        var identity = ContractApiIdentityResolver.ForCompilation(compilation);
        _local = identity.ResolveAttribute(ContractApiCatalog.Local);
        _unique = identity.ResolveAttribute(ContractApiCatalog.Unique);
        _sync = identity.ResolveAttribute(ContractApiCatalog.Sync);
        _affinity = identity.ResolveAttribute(ContractApiCatalog.ThreadAffine);
        _marshal = compilation.GetTypeByMetadataName("System.Runtime.InteropServices.Marshal");
        _sta = compilation.GetTypeByMetadataName("System.STAThreadAttribute");
        _parallel = compilation.GetTypeByMetadataName("System.Threading.Tasks.Parallel");
    }

    internal static void Register(CompilationStartAnalysisContext context)
    {
        context = RepositoryParameterGuard.ValidateInitialized(context, context.Compilation is null, nameof(context), "Value must be initialized.");
        var analysis = new OwnershipDiagnostics(context.Compilation);
        context.RegisterOperationBlockAction(analysis.Analyze);
    }

    private static bool Has(ISymbol? symbol, INamedTypeSymbol? attribute)
    {
        return attribute != null && symbol != null && symbol.GetAttributes().Any(data =>
            SymbolEqualityComparer.Default.Equals(data.AttributeClass, attribute));
    }

    private void Analyze(OperationBlockAnalysisContext context)
    {
        RepositoryParameterGuard.RequireInitialized(context.Equals(default(OperationBlockAnalysisContext)), nameof(context), "Value must be initialized.");
        if (context.OwningSymbol is not IMethodSymbol method)
        { return; }
        var localReturn = _local != null && method.GetReturnTypeAttributes().Any(data =>
            SymbolEqualityComparer.Default.Equals(data.AttributeClass, _local));
        var synchronized = Has(method, _sync);
        var sta = Has(method, _sta) || Has(method, _affinity) || Has(method.ContainingType, _affinity);
        foreach (var root in context.OperationBlocks)
        {
            if (root is IAttributeOperation ||
                AnalyzerGeneratedCodePolicy.IsGenerated(method, root.Syntax.SyntaxTree, context.Compilation, context.CancellationToken))
            { continue; }
            foreach (var parameter in method.Parameters)
            {
                if (Has(parameter, _local))
                { CheckBorrowed(root, parameter, method, context); }
                if (Has(parameter, _unique))
                { CheckOwned(root, parameter, root, context); }
            }
            foreach (var operation in root.DescendantsAndSelf())
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                if (localReturn && operation is IReturnOperation { ReturnedValue: { } value } &&
                    value is not (IArrayCreationOperation or IObjectCreationOperation))
                { Report(context, operation, "LocalReturnUnproved"); }
                if (operation is IVariableDeclaratorOperation { Initializer.Value: { } initial } declaration &&
                    initial.Type is INamedTypeSymbol { IsComImport: true } && initial is IInvocationOperation or IPropertyReferenceOperation or IObjectCreationOperation)
                { CheckOwned(root, declaration.Symbol, declaration, context); }
                if (operation is IForEachLoopOperation loop && Unwrap(loop.Collection).Type is INamedTypeSymbol { IsComImport: true })
                { Report(context, loop.Collection, "ComEnumeratorOwnershipUnproved"); }
                var receiver = operation switch
                {
                    IInvocationOperation invocation => invocation.Instance,
                    IMemberReferenceOperation member => member.Instance,
                    _ => null
                };
                if (receiver is IInvocationOperation or IPropertyReferenceOperation &&
                    receiver.Type is INamedTypeSymbol { IsComImport: true })
                { Report(context, receiver, "UnnamedComWrapper"); }
                if (operation is IInvocationOperation call && (Has(call.TargetMethod, _affinity) || Has(call.TargetMethod.ContainingType, _affinity)) &&
                    (!sta || Background(call)))
                { Report(context, call, "ThreadAffinityUnproved"); }
                if (receiver?.Type is INamedTypeSymbol { IsComImport: true } && Background(operation))
                { Report(context, operation, "BackgroundComAccess"); }
                if (synchronized && operation is IFieldReferenceOperation { Field.IsReadOnly: false, Field.IsConst: false } field &&
                    !OperationAncestors.Of(field).OfType<ILockOperation>().Any(static guard =>
                        guard.LockedValue is IFieldReferenceOperation { Field.IsReadOnly: true }))
                { Report(context, field, "UnsynchronizedField"); }
            }
        }
    }

    private bool Background(IOperation operation)
    {
        operation = ArgumentNullGuard.NotNull(operation, nameof(operation));
        return OperationAncestors.Of(operation).OfType<IInvocationOperation>().Any(call =>
            call.TargetMethod.Name == "Run" && TotalLoweringContext.IsTaskType(call.TargetMethod.ContainingType) ||
            SymbolEqualityComparer.Default.Equals(call.TargetMethod.ContainingType, _parallel));
    }

    private void CheckBorrowed(IOperation root, IParameterSymbol parameter, IMethodSymbol method, OperationBlockAnalysisContext context)
    {
        root = ArgumentNullGuard.NotNull(root, nameof(root));
        parameter = ArgumentNullGuard.NotNull(parameter, nameof(parameter));
        method = ArgumentNullGuard.NotNull(method, nameof(method));
        RepositoryParameterGuard.RequireInitialized(context.Equals(default(OperationBlockAnalysisContext)), nameof(context), "Value must be initialized.");
        var aliases = new HashSet<ISymbol>(SymbolEqualityComparer.Default) { parameter };
        foreach (var operation in root.DescendantsAndSelf())
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            if (operation is IVariableDeclaratorOperation { Initializer.Value: { } initial } declaration &&
                IsAlias(initial, aliases))
            { aliases.Add(declaration.Symbol); }
            if (operation is ISimpleAssignmentOperation assignment && IsAlias(assignment.Value, aliases))
            {
                if (assignment.Target is ILocalReferenceOperation local)
                { aliases.Add(local.Local); }
                else
                { Report(context, assignment, "LocalEscape"); }
            }
            if (operation is IReturnOperation { ReturnedValue: { } value } && IsAlias(value, aliases))
            { Report(context, operation, "LocalEscape"); }
            if (operation is IArgumentOperation argument && IsAlias(argument.Value, aliases) &&
                (argument.Parameter?.RefKind != RefKind.None || !Has(argument.Parameter, _local) ||
                 argument.Parameter?.ContainingSymbol is not IMethodSymbol callee ||
                 !SymbolEqualityComparer.Default.Equals(callee.ContainingAssembly, context.Compilation.Assembly)))
            { Report(context, argument, "LocalCallEscapeUnproved"); }
            if (IsAlias(operation, aliases) && operation is IParameterReferenceOperation or ILocalReferenceOperation &&
                (method.IsAsync || OperationAncestors.Of(operation).Any(static ancestor =>
                    ancestor is IAnonymousFunctionOperation or ILocalFunctionOperation || ancestor.Kind == OperationKind.YieldReturn)))
            { Report(context, operation, "LocalCapture"); }
        }
    }

    private void CheckOwned(IOperation root, ISymbol owner, IOperation origin, OperationBlockAnalysisContext context)
    {
        root = ArgumentNullGuard.NotNull(root, nameof(root));
        owner = ArgumentNullGuard.NotNull(owner, nameof(owner));
        origin = ArgumentNullGuard.NotNull(origin, nameof(origin));
        RepositoryParameterGuard.RequireInitialized(context.Equals(default(OperationBlockAnalysisContext)), nameof(context), "Value must be initialized.");
        var aliases = new HashSet<ISymbol>(SymbolEqualityComparer.Default) { owner };
        var releases = new List<IInvocationOperation>();
        foreach (var operation in root.DescendantsAndSelf())
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            if (operation is IVariableDeclaratorOperation { Initializer.Value: { } initial } declaration && IsAlias(initial, aliases))
            {
                aliases.Add(declaration.Symbol);
                Report(context, operation, "UniqueAlias");
            }
            if (operation is ISimpleAssignmentOperation assignment && IsAlias(assignment.Value, aliases))
            {
                if (assignment.Target is ILocalReferenceOperation local)
                { aliases.Add(local.Local); }
                Report(context, operation, "UniqueAlias");
            }
            if (operation is IInvocationOperation call && IsRelease(call, aliases))
            { releases.Add(call); }
        }
        if (releases.Count != 1)
        { Report(context, origin, releases.Count == 0 ? "ReleaseUnproved" : "RepeatedRelease"); return; }
        var release = releases[0];
        var cleanup = OperationAncestors.Of(release).OfType<ITryOperation>()
            .FirstOrDefault(attempt => attempt.Finally?.Operations.Length == 1 &&
                attempt.Finally.Operations[0] is IExpressionStatementOperation statement && ReferenceEquals(statement.Operation, release));
        if (cleanup?.Parent is not IBlockOperation enclosing ||
            !ReferenceEquals(enclosing, root) && !ReferenceEquals(enclosing.Parent, root) ||
            !IsImmediateCleanup(enclosing, cleanup, origin))
        { Report(context, origin, "ExceptionalReleaseUnproved"); }
        foreach (var reference in root.DescendantsAndSelf().Where(static operation =>
            operation is IParameterReferenceOperation or ILocalReferenceOperation))
        {
            if (reference.Syntax.SpanStart >= release.Syntax.Span.End && IsAlias(reference, aliases))
            { Report(context, reference, "UseAfterRelease"); }
        }
    }

    private static bool IsImmediateCleanup(IBlockOperation enclosing, ITryOperation cleanup, IOperation origin)
    {
        enclosing = ArgumentNullGuard.NotNull(enclosing, nameof(enclosing));
        cleanup = ArgumentNullGuard.NotNull(cleanup, nameof(cleanup));
        origin = ArgumentNullGuard.NotNull(origin, nameof(origin));
        var index = enclosing.Operations.IndexOf(cleanup);
        if (origin is IVariableDeclaratorOperation declaration)
        {
            return index > 0 && enclosing.Operations[index - 1] is IVariableDeclarationGroupOperation group &&
                group.Declarations.Length == 1 && group.Declarations[0].Declarators.Length == 1 &&
                ReferenceEquals(group.Declarations[0].Declarators[0], declaration);
        }
        return index == 0;
    }

    private bool IsRelease(IInvocationOperation call, HashSet<ISymbol> aliases)
    {
        call = ArgumentNullGuard.NotNull(call, nameof(call));
        aliases = ArgumentNullGuard.NotNull(aliases, nameof(aliases));
        return call.TargetMethod.Name == "Dispose" && call.Arguments.IsEmpty && call.Instance is { } handle && IsAlias(handle, aliases) ||
            call.TargetMethod.Name is "ReleaseComObject" or "FinalReleaseComObject" &&
            SymbolEqualityComparer.Default.Equals(call.TargetMethod.ContainingType, _marshal) &&
            call.Arguments.Length == 1 && IsAlias(call.Arguments[0].Value, aliases);
    }

    private static IOperation Unwrap(IOperation value)
    {
        value = ArgumentNullGuard.NotNull(value, nameof(value));
        while (value is IConversionOperation { OperatorMethod: null } conversion)
        { value = conversion.Operand; }
        return value;
    }

    private static bool IsAlias(IOperation value, HashSet<ISymbol> aliases)
    {
        value = ArgumentNullGuard.NotNull(value, nameof(value));
        aliases = ArgumentNullGuard.NotNull(aliases, nameof(aliases));
        return Unwrap(value) switch
        {
            ILocalReferenceOperation local => aliases.Contains(local.Local),
            IParameterReferenceOperation parameter => aliases.Contains(parameter.Parameter),
            _ => false
        };
    }

    private static void Report(OperationBlockAnalysisContext context, IOperation operation, string reason)
    {
        RepositoryParameterGuard.RequireInitialized(context.Equals(default(OperationBlockAnalysisContext)), nameof(context), "Value must be initialized.");
        operation = ArgumentNullGuard.NotNull(operation, nameof(operation));
        reason = ArgumentNullGuard.NotNull(reason, nameof(reason));
        var properties = ImmutableDictionary<string, string?>.Empty.Add("Reason", reason).Add("Status", "Unknown");
        context.ReportDiagnostic(Diagnostic.Create(Rule, operation.Syntax.GetLocation(), properties, reason));
    }
}
