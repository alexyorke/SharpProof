namespace SharpProof.Analyzer;

internal static class ResultDiagnostics
{
    internal static readonly DiagnosticDescriptor Rule = new(
        "SP0070", AnalyzerResources.Localizable(nameof(AnalyzerResources.SP0070_Title)),
        "{0}", "Safety", DiagnosticSeverity.Error, isEnabledByDefault: true,
        description: AnalyzerResources.Localizable(nameof(AnalyzerResources.SP0070_Description)),
        helpLinkUri: "https://github.com/alexyorke/SharpProof/blob/master/docs/diagnostic-examples.md#sp0070");

    internal static void Register(CompilationStartAnalysisContext context)
    {
        context = RepositoryParameterGuard.ValidateInitialized(context, context.Compilation is null, nameof(context), "Value must be initialized.");
        var option = context.Compilation.GetTypeByMetadataName("Microsoft.FSharp.Core.FSharpOption`1");
        var result = context.Compilation.GetTypeByMetadataName("Microsoft.FSharp.Core.FSharpResult`2");
        context.RegisterOperationAction(operation => Analyze(operation, option, result), OperationKind.Invocation, OperationKind.PropertyReference);
        context.RegisterOperationBlockAction(block => CheckLocalResults(block, option, result));
    }

    private static void CheckLocalResults(OperationBlockAnalysisContext context, INamedTypeSymbol? option, INamedTypeSymbol? result)
    {
        RepositoryParameterGuard.RequireInitialized(context.Equals(default(OperationBlockAnalysisContext)), nameof(context), "Value must be initialized.");
        foreach (var body in context.OperationBlocks)
        {
            if (AnalyzerGeneratedCodePolicy.IsGenerated(context.OwningSymbol, body.Syntax.SyntaxTree, context.Compilation, context.CancellationToken))
            { continue; }
            foreach (var declaration in body.DescendantsAndSelf().OfType<IVariableDeclaratorOperation>())
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                if (declaration.Initializer?.Value is not IInvocationOperation { Type: INamedTypeSymbol type } call ||
                    !(IsResult(type) || IsFSharpType(type, option) || IsFSharpType(type, result)))
                { continue; }
                var aliases = new HashSet<ISymbol>(SymbolEqualityComparer.Default) { declaration.Symbol };
                var consumed = false;
                foreach (var operation in body.DescendantsAndSelf())
                {
                    context.CancellationToken.ThrowIfCancellationRequested();
                    if (operation is IVariableDeclaratorOperation { Initializer.Value: ILocalReferenceOperation copied } alias &&
                        aliases.Contains(copied.Local))
                    { aliases.Add(alias.Symbol); }
                    if (operation is ILocalReferenceOperation reference && aliases.Contains(reference.Local) &&
                        reference.Parent is not (IVariableInitializerOperation or ISimpleAssignmentOperation { Target: ILocalReferenceOperation }) &&
                        reference.Parent is not ISimpleAssignmentOperation { Target: IDiscardOperation })
                    { consumed = true; break; }
                }
                if (!consumed)
                {
                    var properties = ImmutableDictionary<string, string?>.Empty.Add("Reason", "DiscardedResult").Add("Status", "Unknown");
                    context.ReportDiagnostic(Diagnostic.Create(Rule, call.Syntax.GetLocation(), properties, "DiscardedResult"));
                }
            }
        }
    }

    private static bool IsResult(INamedTypeSymbol result)
    {
        result = ArgumentNullGuard.NotNull(result, nameof(result));
        return result is { Name: "Result", Arity: 2 } &&
            result.GetMembers("IsOk").OfType<IPropertySymbol>().Any(static member =>
                !member.IsStatic && member.Type.SpecialType == SpecialType.System_Boolean) &&
            result.GetMembers("Value").OfType<IPropertySymbol>().Any(member =>
                !member.IsStatic && SymbolEqualityComparer.Default.Equals(member.Type, result.TypeArguments[0]));
    }

    private static void Analyze(OperationAnalysisContext context, INamedTypeSymbol? option, INamedTypeSymbol? fsharpResult)
    {
        context = RepositoryParameterGuard.ValidateInitialized(context, context.Operation is null, nameof(context), "Value must be initialized.");
        var operation = context.Operation;
        var type = operation is IPropertyReferenceOperation property ? property.Instance?.Type : operation.Type;
        if (type is not INamedTypeSymbol result)
        { return; }
        var isOption = IsFSharpType(result, option);
        var isFSharpResult = IsFSharpType(result, fsharpResult);
        var isResult = IsResult(result);
        if (!(isOption || isFSharpResult || isResult) ||
            AnalyzerGeneratedCodePolicy.IsGenerated(context.ContainingSymbol, operation.Syntax.SyntaxTree, context.Compilation, context.CancellationToken))
        { return; }
        string? reason = null;
        if (operation is IInvocationOperation && operation.Parent is IExpressionStatementOperation or
            ISimpleAssignmentOperation { Target: IDiscardOperation })
        { reason = "DiscardedResult"; }
        else if (operation is IPropertyReferenceOperation { Instance: { } instance } payload)
        {
            if (isOption && payload.Property.Name == "Value")
            {
                if (instance.Syntax is not ExpressionSyntax expression ||
                    NullObligationDiagnostics.Classify(instance, SharpProof.Frontend.Host.CompilationModelProvider.GetSemanticModel(
                        context.Compilation, expression.SyntaxTree), expression, context.CancellationToken) != "Proven")
                { reason = "FSharpOptionValueUnproved"; }
            }
            else if ((isResult && payload.Property.Name == "Value" || isFSharpResult && payload.Property.Name == "ResultValue") &&
                !Guarded(instance, "IsOk", context.CancellationToken))
            { reason = "SuccessUnproved"; }
            else if (isFSharpResult && payload.Property.Name == "ErrorValue" && !Guarded(instance, "IsError", context.CancellationToken))
            { reason = "ErrorUnproved"; }
            else if (isResult && payload.Property.Name == "Error" &&
                SymbolEqualityComparer.Default.Equals(payload.Property.Type, result.TypeArguments[1]) &&
                !Guarded(instance, "IsOk", context.CancellationToken, success: false))
            { reason = "ErrorUnproved"; }
        }
        if (reason is null)
        { return; }
        var properties = ImmutableDictionary<string, string?>.Empty.Add("Reason", reason);
        context.ReportDiagnostic(Diagnostic.Create(Rule, operation.Syntax.GetLocation(), properties, reason));
    }

    private static bool IsFSharpType(INamedTypeSymbol candidate, INamedTypeSymbol? definition)
    {
        candidate = ArgumentNullGuard.NotNull(candidate, nameof(candidate));
        return definition is { ContainingAssembly.Name: "FSharp.Core", DeclaringSyntaxReferences.IsEmpty: true } &&
            SymbolEqualityComparer.Default.Equals(candidate.OriginalDefinition, definition);
    }

    private static bool Guarded(IOperation instance, string discriminator, CancellationToken cancellation, bool success = true)
    {
        instance = ArgumentNullGuard.NotNull(instance, nameof(instance));
        discriminator = ArgumentNullGuard.NotNull(discriminator, nameof(discriminator));
        var symbol = Variable(instance);
        if (symbol is null)
        { return false; }
        foreach (var ancestor in OperationAncestors.Of(instance))
        {
            cancellation.ThrowIfCancellationRequested();
            if (ancestor is IConditionalOperation conditional &&
                (conditional.WhenTrue.Syntax.Span.Contains(instance.Syntax.Span) && IsCase(conditional.Condition, symbol, discriminator, success) ||
                 conditional.WhenFalse?.Syntax.Span.Contains(instance.Syntax.Span) == true && IsCase(conditional.Condition, symbol, discriminator, !success)))
            {
                return !conditional.Descendants().OfType<IAssignmentOperation>().Any(write =>
                    SymbolEqualityComparer.Default.Equals(Variable(write.Target), symbol));
            }
            if (ancestor is IBlockOperation block)
            {
                for (var index = 1; index < block.Operations.Length; index++)
                {
                    if (!block.Operations[index].Syntax.Span.Contains(instance.Syntax.Span) ||
                        block.Operations[index - 1] is not IConditionalOperation { WhenFalse: null } guard ||
                        !IsCase(guard.Condition, symbol, discriminator, !success))
                    { continue; }
                    var exit = guard.WhenTrue is IBlockOperation { Operations.Length: 1 } branch ? branch.Operations[0] : guard.WhenTrue;
                    return exit is IReturnOperation or IThrowOperation;
                }
            }
        }
        return false;
    }

    private static bool IsCase(IOperation condition, ISymbol symbol, string discriminator, bool taken)
    {
        condition = ArgumentNullGuard.NotNull(condition, nameof(condition));
        symbol = ArgumentNullGuard.NotNull(symbol, nameof(symbol));
        discriminator = ArgumentNullGuard.NotNull(discriminator, nameof(discriminator));
        if (condition is IUnaryOperation { OperatorKind: UnaryOperatorKind.Not, OperatorMethod: null } negation)
        {
            condition = negation.Operand;
            taken = !taken;
        }
        return taken && condition is IPropertyReferenceOperation property && property.Property.Name == discriminator &&
            SymbolEqualityComparer.Default.Equals(Variable(property.Instance), symbol);
    }

    private static ISymbol? Variable(IOperation? instance)
    {
        return instance switch
        {
            ILocalReferenceOperation local => local.Local,
            IParameterReferenceOperation parameter => parameter.Parameter,
            IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance } self => self.Type,
            _ => null
        };
    }
}
