namespace SharpProof.Analyzer;

internal static class ExternalCallDiagnostics
{
    internal static readonly DiagnosticDescriptor Rule = new(
        "SP0066", AnalyzerResources.Localizable(nameof(AnalyzerResources.SP0066_Title)),
        "{0}", "Safety", DiagnosticSeverity.Error, isEnabledByDefault: true,
        description: AnalyzerResources.Localizable(nameof(AnalyzerResources.SP0066_Description)),
        helpLinkUri: "https://github.com/alexyorke/SharpProof/blob/master/docs/diagnostic-examples.md#sp0066");

    internal static void Register(CompilationStartAnalysisContext context, AnalyzerSession session)
    {
        context = RepositoryParameterGuard.ValidateInitialized(context, context.Compilation is null, nameof(context), "Value must be initialized.");
        session = ArgumentNullGuard.NotNull(session, nameof(session));
        var contract = ContractApiIdentityResolver.ForCompilation(context.Compilation).Contract;
        context.RegisterOperationAction(operation => Analyze(operation, session, contract),
            OperationKind.Invocation, OperationKind.ObjectCreation, OperationKind.PropertyReference,
            OperationKind.Conversion, OperationKind.Unary, OperationKind.Binary, OperationKind.Increment,
            OperationKind.Decrement, OperationKind.CompoundAssignment, OperationKind.EventAssignment,
            OperationKind.DynamicInvocation, OperationKind.DynamicObjectCreation, OperationKind.DynamicIndexerAccess,
            OperationKind.DynamicMemberReference, OperationKind.Loop, OperationKind.Await, OperationKind.Using, OperationKind.UsingDeclaration);
    }

    private static void Analyze(OperationAnalysisContext context, AnalyzerSession session, INamedTypeSymbol? contract)
    {
        context = RepositoryParameterGuard.ValidateInitialized(context, context.Operation is null, nameof(context), "Value must be initialized.");
        session = ArgumentNullGuard.NotNull(session, nameof(session));
        context.CancellationToken.ThrowIfCancellationRequested();
        // Attribute construction describes metadata and does not run at the
        // declaration site. Contract attributes have their own validators.
        if (context.Operation.Parent is IAttributeOperation ||
            context.Operation is IDynamicMemberReferenceOperation { Parent: IDynamicInvocationOperation } ||
            OperationAncestors.Of(context.Operation).Any(static parent => parent is INameOfOperation))
        { return; }
        if (context.Operation is IUsingOperation resource)
        {
            CheckCleanup(context, session, contract, resource.Resources, resource.IsAsynchronous);
            return;
        }
        if (context.Operation is IUsingDeclarationOperation declaration)
        {
            CheckCleanup(context, session, contract, declaration.DeclarationGroup, declaration.IsAsynchronous);
            return;
        }
        if (context.Operation is IForEachLoopOperation { Syntax: CommonForEachStatementSyntax loop } collection)
        {
            var model = Frontend.Host.CompilationModelProvider.GetSemanticModel(context.Compilation, loop.SyntaxTree);
            var info = model.GetForEachStatementInfo(loop);
            // The C# compiler lowers a direct array or string iteration to
            // indexing. User-defined element conversions still execute.
            var source = collection.Collection is IConversionOperation { IsImplicit: true } conversion
                ? conversion.Operand : collection.Collection;
            if (source.Type is not IArrayTypeSymbol and not { SpecialType: SpecialType.System_String })
            {
                Check(context, session, contract, info.GetEnumeratorMethod);
                Check(context, session, contract, info.MoveNextMethod);
                Check(context, session, contract, info.CurrentProperty?.GetMethod);
                Check(context, session, contract, info.DisposeMethod);
            }
            Check(context, session, contract, info.ElementConversion.MethodSymbol);
            Check(context, session, contract, info.CurrentConversion.MethodSymbol);
            return;
        }
        if (context.Operation is IAwaitOperation { Syntax: AwaitExpressionSyntax syntax } awaited)
        {
            if (awaited.Operation is IInvocationOperation task && IsVerifiedResourceOperation(context, session, task))
            { return; }
            var model = Frontend.Host.CompilationModelProvider.GetSemanticModel(context.Compilation, syntax.SyntaxTree);
            var info = model.GetAwaitExpressionInfo(syntax);
            Check(context, session, contract, info.GetAwaiterMethod);
            Check(context, session, contract, info.IsCompletedProperty?.GetMethod);
            Check(context, session, contract, info.GetResultMethod);
            if (!info.IsDynamic)
            { return; }
        }
        if (context.Operation is IPropertyReferenceOperation updated &&
            (updated.Parent is IIncrementOrDecrementOperation ||
             updated.Parent is IAssignmentOperation write && write is ICompoundAssignmentOperation or ICoalesceAssignmentOperation &&
             ReferenceEquals(write.Target, updated)))
        {
            Check(context, session, contract, updated.Property.SetMethod);
        }
        if (context.Operation is ICompoundAssignmentOperation compound)
        {
            Check(context, session, contract, compound.InConversion.MethodSymbol);
            Check(context, session, contract, compound.OutConversion.MethodSymbol);
        }
        var method = context.Operation switch
        {
            IInvocationOperation invocation => invocation.TargetMethod,
            IObjectCreationOperation constructorCall => constructorCall.Constructor,
            IConversionOperation conversion => conversion.OperatorMethod,
            IUnaryOperation unary => unary.OperatorMethod,
            IBinaryOperation binary => binary.OperatorMethod,
            IIncrementOrDecrementOperation increment => increment.OperatorMethod,
            ICompoundAssignmentOperation assignment => assignment.OperatorMethod,
            IEventAssignmentOperation { EventReference: IEventReferenceOperation reference } subscription =>
                subscription.Adds ? reference.Event.AddMethod : reference.Event.RemoveMethod,
            IPropertyReferenceOperation property when property.Parent is ISimpleAssignmentOperation assignment &&
                ReferenceEquals(assignment.Target, property) => property.Property.SetMethod,
            IPropertyReferenceOperation property => property.Property.GetMethod,
            _ => null
        };
        if (context.Operation is IDynamicInvocationOperation or IDynamicObjectCreationOperation or IDynamicIndexerAccessOperation or
            IDynamicMemberReferenceOperation or IAwaitOperation { Syntax: AwaitExpressionSyntax })
        {
            if (!AnalyzerGeneratedCodePolicy.IsGenerated(context.ContainingSymbol, context.Operation.Syntax.SyntaxTree, context.Compilation, context.CancellationToken))
            {
                var missing = ImmutableDictionary<string, string?>.Empty
                    .Add("Status", "Unknown").Add("Reason", "MissingExternalSummary").Add("Member", "dynamic");
                context.ReportDiagnostic(Diagnostic.Create(Rule, context.Operation.Syntax.GetLocation(), missing, "dynamic"));
            }
            return;
        }
        Check(context, session, contract, method);
    }

    private static void CheckCleanup(OperationAnalysisContext context, AnalyzerSession session, INamedTypeSymbol? contract,
        IOperation resources, bool asynchronous)
    {
        context = RepositoryParameterGuard.ValidateInitialized(context, context.Operation is null, nameof(context), "Value must be initialized.");
        session = ArgumentNullGuard.NotNull(session, nameof(session));
        resources = ArgumentNullGuard.NotNull(resources, nameof(resources));
        var name = asynchronous ? "DisposeAsync" : "Dispose";
        var policy = context.Compilation.GetTypeByMetadataName(asynchronous ? "System.IAsyncDisposable" : "System.IDisposable");
        var member = policy?.GetMembers(name).OfType<IMethodSymbol>().FirstOrDefault();
        IEnumerable<ITypeSymbol?> types = resources is IVariableDeclarationGroupOperation group
            ? group.Declarations.SelectMany(static d => d.Declarators).Select(static d => (ITypeSymbol?)d.Symbol.Type)
            : [resources.Type];
        foreach (var type in types)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            if (type == null || resources.ConstantValue is { HasValue: true, Value: null })
            { continue; }
            var implementation = member == null ? null : type.FindImplementationForInterfaceMember(member) as IMethodSymbol;
            // await using prefers the disposal pattern. A ref struct can
            // also provide a pattern instead of an interface implementation.
            if (asynchronous || type.IsRefLikeType)
            {
                implementation = type.GetMembers(name).OfType<IMethodSymbol>().FirstOrDefault(static method =>
                    !method.IsStatic && method.Parameters.IsEmpty && method.DeclaredAccessibility == Accessibility.Public) ?? implementation;
            }
            Check(context, session, contract, implementation ?? member);
        }
    }

    private static void Check(OperationAnalysisContext context, AnalyzerSession session, INamedTypeSymbol? contract, IMethodSymbol? method)
    {
        context = RepositoryParameterGuard.ValidateInitialized(context, context.Operation is null, nameof(context), "Value must be initialized.");
        session = ArgumentNullGuard.NotNull(session, nameof(session));
        if (method is null || method.ContainingType.TypeKind == TypeKind.Error ||
            SymbolEqualityComparer.Default.Equals(method.ContainingAssembly, context.Compilation.Assembly) ||
            SymbolEqualityComparer.Default.Equals(method.ContainingType, contract) ||
            AnalyzerGeneratedCodePolicy.IsGenerated(context.ContainingSymbol, context.Operation.Syntax.SyntaxTree, context.Compilation, context.CancellationToken))
        { return; }
        if (context.Operation is IObjectCreationOperation creation &&
            CSharpOperationSemantics.IsRepeatedCharacterStringCreation(creation) &&
            creation.Arguments.Single(argument => argument.Parameter?.Ordinal == 1).Value.ConstantValue.Value
                is int and >= 0 and <= RoslynTotalExpressionLowerer.MaximumStringLength)
        { return; }
        if (context.Operation is IInvocationOperation call &&
            (FloatingPointDiagnostics.IsIntrinsic(method, context.Compilation) || IsVerifiedResourceOperation(context, session, call)))
        { return; }
        var reason = "MissingExternalSummary";
        if (method.ContainingType.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T &&
            context.Operation is IPropertyReferenceOperation { Instance: { } nullable } access &&
            access.Property.Name is "HasValue" or "Value")
        {
            // The CLR's Nullable<T> accessors have no callbacks. Only
            // Value can fault, and only if the receiver has no value.
            if (access.Property.Name == "HasValue" || VisualBasicDiagnostics.HasValue(nullable, context.CancellationToken))
            { return; }
            reason = "ExternalCompletionUnproved";
        }
        else if (method.ContainingType.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T &&
            method.Name == "GetValueOrDefault" && method.Parameters.Length <= 1)
        { return; }
        else if (context.Operation is IPropertyReferenceOperation propertyReference && CSharpOperationSemantics.IsLength(propertyReference))
        {
            if (HasReceiverProof(context, session, propertyReference.Instance!))
            { return; }
            reason = "ExternalReceiverUnproved";
        }
        else if (session.ApiSpecs.TryGet(method, out var spec))
        {
            var facets = spec.Template.Facets;
            var receiver = context.Operation switch
            {
                IInvocationOperation invocation => invocation.Instance,
                IPropertyReferenceOperation property => property.Instance,
                _ => null
            };
            if (receiver is not null && !HasReceiverProof(context, session, receiver))
            { reason = "ExternalReceiverUnproved"; }
            else if (facets.Throws.Behavior != SpecThrowBehavior.DoesNotThrow || facets.Throws.NormalCompletion != null)
            { reason = "ExternalCompletionUnproved"; }
            else if (facets.Termination?.Behavior != SpecTerminationBehavior.Terminates)
            { reason = "ExternalTerminationUnproved"; }
            else
            { return; }
        }
        var properties = ImmutableDictionary<string, string?>.Empty
            .Add("Status", "Unknown")
            .Add("Reason", reason)
            .Add("Member", method.GetDocumentationCommentId() ?? method.MetadataName);
        context.ReportDiagnostic(Diagnostic.Create(Rule, context.Operation.Syntax.GetLocation(), properties,
            method.GetDocumentationCommentId() ?? method.MetadataName));
    }

    private static bool IsVerifiedResourceOperation(OperationAnalysisContext context, AnalyzerSession session, IInvocationOperation call)
    {
        context = RepositoryParameterGuard.ValidateInitialized(context, context.Operation is null, nameof(context), "Value must be initialized.");
        session = ArgumentNullGuard.NotNull(session, nameof(session));
        call = ArgumentNullGuard.NotNull(call, nameof(call));
        // Only the required worker run can discharge these calls. Its resource
        // verifier checks the runtime premises and the completion of each child.
        var options = context.Options.AnalyzerConfigOptionsProvider.GlobalOptions;
        if (call.TargetMethod.Name is not ("Run" or "WhenAll" or "ConfigureAwait") ||
            context.ContainingSymbol is not IMethodSymbol root ||
            !options.TryGetValue("build_property._SharpProofCompilerManifestPath", out var manifest) || string.IsNullOrWhiteSpace(manifest) ||
            !options.TryGetValue("build_property.SharpProofVerifyPolicy", out var policy) ||
            !string.Equals(policy, "require-proven", StringComparison.OrdinalIgnoreCase) ||
            !root.GetAttributes().Any(attribute => ContractSelectionInventory.Is(attribute, session.Attributes.ResourceUpperBound)) ||
            ResourceForkJoinPlan.TryCreate(root, context.Compilation, context.CancellationToken) is not { } plan)
        { return false; }
        return call.Syntax.Span == plan.Join.Syntax.Span ||
            plan.ConfiguredAwait && call.Instance?.Syntax.Span == plan.Join.Syntax.Span ||
            plan.Join.Arguments[0].Value is IArrayCreationOperation { Initializer: { } initializer } &&
            initializer.ElementValues.Any(child => child.Syntax.Span == call.Syntax.Span);
    }

    private static bool HasReceiverProof(OperationAnalysisContext context, AnalyzerSession session, IOperation receiver)
    {
        context = RepositoryParameterGuard.ValidateInitialized(context, context.Operation is null, nameof(context), "Value must be initialized.");
        session = ArgumentNullGuard.NotNull(session, nameof(session));
        receiver = ArgumentNullGuard.NotNull(receiver, nameof(receiver));
        if (receiver.Type?.IsValueType == true ||
            receiver is IInstanceReferenceOperation or IObjectCreationOperation or IArrayCreationOperation or IConditionalAccessInstanceOperation ||
            receiver.ConstantValue is { HasValue: true, Value: not null })
        { return true; }
        if (receiver.Syntax is not ExpressionSyntax expression)
        {
            return receiver.Language == LanguageNames.VisualBasic &&
                VisualBasicDiagnostics.Guarded(receiver, nullable: false, context.CancellationToken);
        }
        var model = Frontend.Host.CompilationModelProvider.GetSemanticModel(context.Compilation, expression.SyntaxTree);
        var cancellation = context.CancellationToken;
        if (NullObligationDiagnostics.Classify(receiver, model, expression, cancellation) == "Proven")
        { return true; }
        if (receiver is IFieldReferenceOperation { Instance: IInstanceReferenceOperation, Field: { IsReadOnly: true } field } &&
            field.ContainingType.InstanceConstructors.All(static ctor => ctor.IsImplicitlyDeclared) &&
            field.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax(cancellation) is VariableDeclaratorSyntax { Initializer.Value: ArrayCreationExpressionSyntax })
        { return true; }
        var declaration = expression.FirstAncestorOrSelf<MethodDeclarationSyntax>();
        var body = (SyntaxNode?)declaration?.Body ?? declaration?.ExpressionBody?.Expression;
        if (body is null || model.AnalyzeDataFlow(body) is not { Succeeded: true } data)
        { return false; }
        if (receiver is IParameterReferenceOperation { Parameter: { RefKind: RefKind.None } parameter })
        {
            return !data.WrittenInside.Contains(parameter, SymbolEqualityComparer.Default) &&
                parameter.GetAttributes().Any(attribute => ContractSelectionInventory.Is(attribute, session.Attributes.NonNull));
        }
        return receiver is ILocalReferenceOperation { Local: { RefKind: RefKind.None } local } &&
            local.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax(cancellation) is VariableDeclaratorSyntax { Initializer.Value: ArrayCreationExpressionSyntax } variable &&
            variable.Parent?.Parent is LocalDeclarationStatementSyntax statement && statement.Parent == body &&
            variable.Span.End < expression.SpanStart && !data.UnsafeAddressTaken.Contains(local, SymbolEqualityComparer.Default) &&
            !body.DescendantNodes().OfType<IdentifierNameSyntax>().Any(node =>
                SymbolEqualityComparer.Default.Equals(model.GetSymbolInfo(node, cancellation).Symbol, local) &&
                model.GetOperation(node, cancellation)?.Parent is not (IPropertyReferenceOperation or IArrayElementReferenceOperation));
    }
}
