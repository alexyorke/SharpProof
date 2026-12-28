namespace SharpProof.Analyzer;

internal static class NullObligationDiagnostics
{
    internal static readonly DiagnosticDescriptor Rule = new(
        "SP0065", AnalyzerResources.Localizable(nameof(AnalyzerResources.SP0065_Title)),
        "{0}", "Safety", DiagnosticSeverity.Error, isEnabledByDefault: true,
        description: AnalyzerResources.Localizable(nameof(AnalyzerResources.SP0065_Description)),
        helpLinkUri: "https://github.com/alexyorke/SharpProof/blob/master/docs/diagnostic-examples.md#sp0065");

    internal static void Register(CompilationStartAnalysisContext context)
    {
        context = RepositoryParameterGuard.ValidateInitialized(context, context.Compilation is null, nameof(context), "Value must be initialized.");
        context.RegisterSyntaxNodeAction(Analyze, SyntaxKind.SuppressNullableWarningExpression,
            SyntaxKind.ForEachStatement, SyntaxKind.ForEachVariableStatement, SyntaxKind.AwaitExpression,
            SyntaxKind.ThrowStatement, SyntaxKind.ThrowExpression, SyntaxKind.CastExpression,
            SyntaxKind.ElementAccessExpression, SyntaxKind.SimpleMemberAccessExpression);
        context.RegisterOperationAction(AnalyzeReceiver, OperationKind.Invocation, OperationKind.PropertyReference, OperationKind.FieldReference);
    }

    private static void AnalyzeReceiver(OperationAnalysisContext context)
    {
        context = RepositoryParameterGuard.ValidateInitialized(context, context.Operation is null, nameof(context), "Value must be initialized.");
        context.CancellationToken.ThrowIfCancellationRequested();
        if (context.Operation is IInvocationOperation invocation)
        {
            foreach (var argument in invocation.Arguments)
            {
                if (argument.Parameter?.IsParams == true && argument.Value.ConstantValue is { HasValue: true, Value: null })
                { ReportReceiver(context, argument, "NullParamsArray", "Refuted"); }
            }
        }
        var receiver = context.Operation is IInvocationOperation call
            ? call.Instance : ((IMemberReferenceOperation)context.Operation).Instance;
        if (receiver is null || receiver.Syntax.Parent?.IsKind(SyntaxKind.SuppressNullableWarningExpression) == true)
        { return; }
        var reason = receiver switch
        {
            IEventReferenceOperation => "SubscriberUnproved",
            IPropertyReferenceOperation { Property.Name: "Target" } target when SymbolEqualityComparer.Default.Equals(
                target.Property.ContainingType, context.Compilation.GetTypeByMetadataName("System.WeakReference")) => "WeakReferenceTargetUnproved",
            IInvocationOperation { TargetMethod.Name: "Deserialize" } deserialize when SymbolEqualityComparer.Default.Equals(
                deserialize.TargetMethod.ContainingType, context.Compilation.GetTypeByMetadataName("System.Text.Json.JsonSerializer")) => "DeserializationNullUnproved",
            _ => null
        };
        if (reason != null)
        { ReportReceiver(context, receiver, reason, "Unknown"); }
    }

    private static void ReportReceiver(OperationAnalysisContext context, IOperation operation, string reason, string status)
    {
        context = RepositoryParameterGuard.ValidateInitialized(context, context.Operation is null, nameof(context), "Value must be initialized.");
        operation = ArgumentNullGuard.NotNull(operation, nameof(operation));
        reason = ArgumentNullGuard.NotNull(reason, nameof(reason));
        status = ArgumentNullGuard.NotNull(status, nameof(status));
        var properties = ImmutableDictionary<string, string?>.Empty.Add("Reason", reason).Add("Status", status);
        context.ReportDiagnostic(Diagnostic.Create(Rule, operation.Syntax.GetLocation(), properties, reason));
    }

    private static void Analyze(SyntaxNodeAnalysisContext context)
    {
        context = RepositoryParameterGuard.ValidateInitialized(context, context.Node is null, nameof(context), "Value must be initialized.");
        if (context.Node is ElementAccessExpressionSyntax or MemberAccessExpressionSyntax)
        {
            AnalyzeDefaultRead(context);
            return;
        }
        var expression = context.Node switch
        {
            PostfixUnaryExpressionSyntax suppression => suppression.Operand,
            CommonForEachStatementSyntax loop => loop.Expression,
            AwaitExpressionSyntax awaited => awaited.Expression,
            ThrowStatementSyntax thrown => thrown.Expression,
            ThrowExpressionSyntax thrown => thrown.Expression,
            CastExpressionSyntax cast when context.SemanticModel.GetOperation(cast, context.CancellationToken) is IConversionOperation conversion &&
                conversion.GetConversion().IsUnboxing && conversion.Type?.OriginalDefinition.SpecialType != SpecialType.System_Nullable_T => cast.Expression,
            _ => null
        };
        if (expression is null || expression.IsKind(SyntaxKind.SuppressNullableWarningExpression))
        { return; }
        var operation = context.SemanticModel.GetOperation(expression, context.CancellationToken);
        if (operation is null || operation.Type?.TypeKind == TypeKind.Error)
        { return; }
        var outcome = Classify(operation, context.SemanticModel, expression, context.CancellationToken);
        if (outcome == "Proven")
        { return; }
        Report(context, expression, outcome == "Refuted");
    }

    internal static string Classify(IOperation operation, SemanticModel model, ExpressionSyntax expression, CancellationToken cancellation)
    {
        operation = ArgumentNullGuard.NotNull(operation, nameof(operation));
        model = ArgumentNullGuard.NotNull(model, nameof(model));
        expression = ArgumentNullGuard.NotNull(expression, nameof(expression));
        cancellation.ThrowIfCancellationRequested();
        if (operation.Type?.IsValueType == true && operation.Type.OriginalDefinition.SpecialType != SpecialType.System_Nullable_T ||
            operation.ConstantValue is { HasValue: true, Value: not null } ||
            operation is IObjectCreationOperation { Type.OriginalDefinition.SpecialType: not SpecialType.System_Nullable_T } or
                IArrayCreationOperation or IInstanceReferenceOperation ||
            HasGuard(model, expression, cancellation))
        { return "Proven"; }
        // An unconstrained nullable input is itself a counterexample when
        // execution reaches the suppression directly from method entry.
        if (operation is IParameterReferenceOperation { Parameter: { RefKind: RefKind.None, NullableAnnotation: NullableAnnotation.Annotated } parameter } &&
            expression.Parent is PostfixUnaryExpressionSyntax { Parent: ReturnStatementSyntax { Parent: BlockSyntax block } } &&
            block.Statements.Count == 1 && block.Parent is MethodDeclarationSyntax &&
            parameter.GetAttributes().Length == 0)
        { return "Refuted"; }
        return operation.ConstantValue is { HasValue: true, Value: null } || operation is IDefaultValueOperation
            ? "Refuted" : "Unknown";
    }

    private static void AnalyzeDefaultRead(SyntaxNodeAnalysisContext context)
    {
        context = RepositoryParameterGuard.ValidateInitialized(context, context.Node is null, nameof(context), "Value must be initialized.");
        if (context.Node.Parent is AssignmentExpressionSyntax assignment && assignment.Left == context.Node ||
            context.Node.Parent?.IsKind(SyntaxKind.SuppressNullableWarningExpression) == true)
        { return; }
        var operation = context.SemanticModel.GetOperation(context.Node, context.CancellationToken);
        if (operation is IArrayElementReferenceOperation element && ClassifyArrayRead(element) == "Refuted")
        {
            if (element.ArrayReference is IArrayCreationOperation creation &&
                creation.DimensionSizes[0].ConstantValue.Value is int length &&
                element.Indices[0].ConstantValue.Value is int index && index >= 0 && index < length)
            { Report(context, context.Node, isNull: true); }
            else
            {
                var properties = ImmutableDictionary<string, string?>.Empty.Add("Status", "Refuted").Add("Reason", "ArrayIndexOutOfRange");
                context.ReportDiagnostic(Diagnostic.Create(BoundsRule, context.Node.GetLocation(), properties, "ArrayIndexOutOfRange"));
            }
        }
        else if (operation is IFieldReferenceOperation { Instance: IDefaultValueOperation { Type.IsValueType: true } } field &&
            field.Field is { Type.IsReferenceType: true, NullableAnnotation: NullableAnnotation.NotAnnotated })
        { Report(context, context.Node, isNull: true); }
    }

    internal static readonly DiagnosticDescriptor BoundsRule = new(
        "SP0073", AnalyzerResources.Localizable(nameof(AnalyzerResources.SP0073_Title)),
        "{0}", "Safety", DiagnosticSeverity.Error, isEnabledByDefault: true,
        description: AnalyzerResources.Localizable(nameof(AnalyzerResources.SP0073_Description)),
        helpLinkUri: "https://github.com/alexyorke/SharpProof/blob/master/docs/diagnostic-examples.md#sp0073");

    internal static string ClassifyArrayRead(IArrayElementReferenceOperation element)
    {
        element = ArgumentNullGuard.NotNull(element, nameof(element));
        if (element.ArrayReference is not IArrayCreationOperation creation || element.Indices.Length != 1 ||
            creation.DimensionSizes.Length != 1 ||
            creation.DimensionSizes[0].ConstantValue is not { HasValue: true, Value: int length } ||
            element.Indices[0].ConstantValue is not { HasValue: true, Value: int index } || length < 0)
        { return "Unknown"; }
        if (index < 0 || index >= length)
        { return "Refuted"; }
        if (element.Type is not { IsReferenceType: true, NullableAnnotation: NullableAnnotation.NotAnnotated })
        { return "Proven"; }
        if (creation.Initializer is null)
        { return "Refuted"; }
        var value = creation.Initializer.ElementValues.ElementAtOrDefault(index);
        if (value is null || !value.ConstantValue.HasValue)
        { return "Unknown"; }
        return value.ConstantValue.Value is null ? "Refuted" : "Proven";
    }

    private static void Report(SyntaxNodeAnalysisContext context, SyntaxNode expression, bool isNull)
    {
        context = RepositoryParameterGuard.ValidateInitialized(context, context.Node is null, nameof(context), "Value must be initialized.");
        expression = ArgumentNullGuard.NotNull(expression, nameof(expression));
        var properties = ImmutableDictionary<string, string?>.Empty
            .Add("Status", isNull ? "Refuted" : "Unknown")
            .Add("Reason", isNull ? "NullValue" : "NonNullUnproved");
        var message = isNull ? "The value is null" : "Cannot prove that the value is non-null";
        context.ReportDiagnostic(Diagnostic.Create(Rule, expression.GetLocation(), properties, message));
    }

    // A nullable annotation is not a runtime check. For an unchanged parameter,
    // walk backwards from its use until every reachable path crosses a null guard.
    private static bool HasGuard(SemanticModel model, ExpressionSyntax expression, CancellationToken cancellation)
    {
        model = ArgumentNullGuard.NotNull(model, nameof(model));
        expression = ArgumentNullGuard.NotNull(expression, nameof(expression));
        if (model.GetSymbolInfo(expression, cancellation).Symbol is not IParameterSymbol { RefKind: RefKind.None } parameter ||
            expression.Ancestors().FirstOrDefault(static node => SourceBodyGraphs.IsBodyDeclaration(node) || node is AnonymousFunctionExpressionSyntax)
                is not MethodDeclarationSyntax declaration ||
            !SymbolEqualityComparer.Default.Equals(parameter.ContainingSymbol, model.GetDeclaredSymbol(declaration, cancellation)))
        { return false; }
        var body = (SyntaxNode?)declaration.Body ?? declaration.ExpressionBody?.Expression;
        if (body is null || model.AnalyzeDataFlow(body) is not { Succeeded: true } data ||
            data.WrittenInside.Contains(parameter, SymbolEqualityComparer.Default) ||
            data.Captured.Contains(parameter, SymbolEqualityComparer.Default))
        { return false; }
        var graph = SharpProof.Frontend.Host.CompilationModelProvider.GetCalleeGraph(model.Compilation, declaration, cancellation);
        var pending = new Stack<BasicBlock>();
        foreach (var block in graph?.Blocks ?? [])
        {
            cancellation.ThrowIfCancellationRequested();
            if (block.IsReachable && (block.Operations.Any(operation => operation.Syntax.Span.Contains(expression.Span)) ||
                block.BranchValue?.Syntax.Span.Contains(expression.Span) == true))
            { pending.Push(block); }
        }
        if (pending.Count == 0)
        { return false; }
        var visited = new HashSet<int>();
        while (pending.Count != 0)
        {
            cancellation.ThrowIfCancellationRequested();
            var block = pending.Pop();
            if (!visited.Add(block.Ordinal))
            { continue; }
            if (block.Predecessors.IsEmpty)
            { return false; }
            foreach (var edge in block.Predecessors)
            {
                if (edge.Source.IsReachable && !Guards(edge, parameter))
                { pending.Push(edge.Source); }
            }
        }
        return true;
    }

    private static bool Guards(ControlFlowBranch edge, IParameterSymbol parameter)
    {
        edge = ArgumentNullGuard.NotNull(edge, nameof(edge));
        parameter = ArgumentNullGuard.NotNull(parameter, nameof(parameter));
        if (edge.Source.ConditionKind == ControlFlowConditionKind.None)
        { return false; }
        var taken = edge.IsConditionalSuccessor == (edge.Source.ConditionKind == ControlFlowConditionKind.WhenTrue);
        var condition = UnwrapGuard(edge.Source.BranchValue!, ref taken);
        if (condition is IIsPatternOperation pattern && IsParameter(pattern.Value, parameter))
        {
            return pattern.Pattern switch
            {
                IConstantPatternOperation constant => !taken && IsNull(constant.Value),
                INegatedPatternOperation { Pattern: IConstantPatternOperation constant } => taken && IsNull(constant.Value),
                _ => false
            };
        }
        return condition is IBinaryOperation { OperatorMethod: null } comparison &&
            comparison.OperatorKind == (taken ? BinaryOperatorKind.NotEquals : BinaryOperatorKind.Equals) &&
            (IsParameter(comparison.LeftOperand, parameter) && IsNull(comparison.RightOperand) ||
             IsParameter(comparison.RightOperand, parameter) && IsNull(comparison.LeftOperand));
    }

    // CFG lowering can leave nested negations inside an explicit comparison
    // with true or false. Only built-in, non-lifted Boolean operators preserve
    // the branch implication.
    internal static IOperation UnwrapGuard(IOperation condition, ref bool taken)
    {
        condition = ArgumentNullGuard.NotNull(condition, nameof(condition));
        while (condition.Type?.SpecialType == SpecialType.System_Boolean)
        {
            if (condition is IUnaryOperation { OperatorKind: UnaryOperatorKind.Not, OperatorMethod: null } negated)
            {
                condition = negated.Operand;
                taken = !taken;
            }
            else if (condition is IBinaryOperation { OperatorMethod: null, IsLifted: false } comparison &&
                comparison.OperatorKind is BinaryOperatorKind.Equals or BinaryOperatorKind.NotEquals &&
                comparison.RightOperand.ConstantValue is { HasValue: true, Value: bool flag })
            {
                condition = comparison.LeftOperand;
                if (flag != (comparison.OperatorKind == BinaryOperatorKind.Equals))
                { taken = !taken; }
            }
            else
            { break; }
        }
        return condition;
    }

    private static bool IsParameter(IOperation value, IParameterSymbol parameter)
    {
        value = ArgumentNullGuard.NotNull(value, nameof(value));
        parameter = ArgumentNullGuard.NotNull(parameter, nameof(parameter));
        return value is IParameterReferenceOperation reference && SymbolEqualityComparer.Default.Equals(reference.Parameter, parameter);
    }

    private static bool IsNull(IOperation value)
    {
        value = ArgumentNullGuard.NotNull(value, nameof(value));
        return value.ConstantValue is { HasValue: true, Value: null };
    }
}
