namespace SharpProof.Analyzer;

internal static class UnionDiagnostics
{
    internal static readonly DiagnosticDescriptor Rule = new(
        "SP0076", AnalyzerResources.Localizable(nameof(AnalyzerResources.SP0076_Title)),
        "{0}", "Safety", DiagnosticSeverity.Error, isEnabledByDefault: true,
        description: AnalyzerResources.Localizable(nameof(AnalyzerResources.SP0076_Description)),
        helpLinkUri: "https://github.com/alexyorke/SharpProof/blob/master/docs/diagnostic-examples.md#sp0076");

    internal static void Register(CompilationStartAnalysisContext context)
    {
        context = RepositoryParameterGuard.ValidateInitialized(context, context.Compilation is null, nameof(context), "Value must be initialized.");
        var union = context.Compilation.GetTypeByMetadataName("System.Runtime.CompilerServices.UnionAttribute");
        if (union is null)
        { return; }
        var allocationFree = ContractApiIdentityResolver.ForCompilation(context.Compilation).ResolveAttribute(ContractApiMetadata.ZeroAllocations);
        context.RegisterOperationAction(operation => Analyze(operation, union, allocationFree),
            OperationKind.SwitchExpression, OperationKind.Switch, OperationKind.ObjectCreation, OperationKind.Conversion);
    }

    private static void Analyze(OperationAnalysisContext context, INamedTypeSymbol union, INamedTypeSymbol? allocationFree)
    {
        context = RepositoryParameterGuard.ValidateInitialized(context, context.Operation is null, nameof(context), "Value must be initialized.");
        union = ArgumentNullGuard.NotNull(union, nameof(union));
        var operand = context.Operation switch
        {
            ISwitchExpressionOperation expression => expression.Value,
            ISwitchOperation statement => statement.Value,
            _ => context.Operation
        };
        if (operand is IPropertyReferenceOperation { Property.Name: "Value", Property.Type.SpecialType: SpecialType.System_Object, Instance: { } instance })
        { operand = instance; }
        if (operand.Type is not INamedTypeSymbol { TypeKind: TypeKind.Struct } type ||
            !type.GetMembers("Value").OfType<IPropertySymbol>().Any(static property =>
                !property.IsStatic && property.DeclaredAccessibility == Accessibility.Public &&
                property.Type.SpecialType == SpecialType.System_Object) ||
            AnalyzerGeneratedCodePolicy.IsGenerated(context.ContainingSymbol, context.Operation.Syntax.SyntaxTree,
                context.Compilation, context.CancellationToken))
        { return; }
        var storedValue = type.GetMembers("Value").OfType<IPropertySymbol>().FirstOrDefault(static property =>
            !property.IsStatic && property.Type.SpecialType == SpecialType.System_Object &&
            property.ContainingType.GetMembers().OfType<IFieldSymbol>().Any(field =>
                SymbolEqualityComparer.Default.Equals(field.AssociatedSymbol, property)));
        // Roslyn synthesizes UnionAttribute at emit time. A source declaration
        // exposes the compiler-created property before it exposes the marker.
        var compilerUnion = DomainCaseDiagnostics.Union?.GetValue(type) is true;
        var shorthand = compilerUnion && storedValue is { IsImplicitlyDeclared: true };
        if (!compilerUnion && !type.GetAttributes().Any(attribute => SymbolEqualityComparer.Default.Equals(attribute.AttributeClass, union)))
        { return; }
        if (context.Operation is ISwitchOperation or ISwitchExpressionOperation)
        {
            if (shorthand || compilerUnion && type.DeclaringSyntaxReferences.IsEmpty)
            {
                DomainCaseDiagnostics.Check(context, type.InstanceConstructors
                    .Where(static constructor => constructor.DeclaredAccessibility == Accessibility.Public && constructor.Parameters.Length == 1)
                    .Select(static constructor => constructor.Parameters[0].Type));
            }
            if (HandlesEmpty(context.Operation) || storedValue != null && IsInitialized(context, operand, storedValue))
            { return; }
            var empty = storedValue != null && operand is IDefaultValueOperation or
                IObjectCreationOperation { Constructor.IsImplicitlyDeclared: true, Arguments.Length: 0, Initializer: null } or
                IArrayElementReferenceOperation { ArrayReference: IArrayCreationOperation { Initializer: null } };
            Report(context, empty ? "EmptyUnion" : "UnionInitializationUnproved", empty ? "Refuted" : "Unknown");
            return;
        }
        if (allocationFree is null || !context.ContainingSymbol.GetAttributes().Any(attribute =>
            SymbolEqualityComparer.Default.Equals(attribute.AttributeClass, allocationFree)))
        { return; }
        var candidate = context.Operation switch
        {
            IObjectCreationOperation { Arguments.Length: 1 } creation => creation.Arguments[0].Value,
            IConversionOperation conversion => conversion.Operand,
            _ => null
        };
        if (candidate?.Type?.IsValueType == true && storedValue != null)
        {
            if (shorthand)
            {
                Report(context, "UnionCaseBoxing", "Refuted");
                return;
            }
            Report(context, "UnionCaseBoxingUnproved", "Unknown");
        }
    }

    private static bool IsInitialized(OperationAnalysisContext context, IOperation operand, IPropertySymbol storedValue)
    {
        context = RepositoryParameterGuard.ValidateInitialized(context, context.Operation is null, nameof(context), "Value must be initialized.");
        operand = ArgumentNullGuard.NotNull(operand, nameof(operand));
        storedValue = ArgumentNullGuard.NotNull(storedValue, nameof(storedValue));
        if (operand is not IObjectCreationOperation { Arguments.Length: 1, Initializer: null } creation)
        { return false; }
        var argument = creation.Arguments[0].Value;
        if (storedValue.IsImplicitlyDeclared && creation.Constructor is { IsImplicitlyDeclared: true })
        { return IsPresent(argument); }
        if (creation.Constructor is not { DeclaringSyntaxReferences.Length: 1 } constructor ||
            constructor.DeclaringSyntaxReferences[0].GetSyntax(context.CancellationToken) is not ConstructorDeclarationSyntax declaration ||
            declaration.Body?.Statements.Count != 1 || declaration.Initializer != null)
        { return false; }
        var model = SharpProof.Frontend.Host.CompilationModelProvider.GetSemanticModel(context.Compilation, declaration.SyntaxTree);
        if (model.GetOperation(declaration.Body.Statements[0], context.CancellationToken) is not IExpressionStatementOperation statement ||
            statement.Operation is not ISimpleAssignmentOperation assignment ||
            assignment.Target is not IPropertyReferenceOperation { Instance: IInstanceReferenceOperation } target ||
            !SymbolEqualityComparer.Default.Equals(target.Property, storedValue) ||
            assignment.Value is not IConversionOperation { OperatorMethod: null, Operand: IParameterReferenceOperation parameter } ||
            !SymbolEqualityComparer.Default.Equals(parameter.Parameter, constructor.Parameters[0]))
        { return false; }
        return IsPresent(argument);
    }

    private static bool IsPresent(IOperation argument)
    {
        argument = ArgumentNullGuard.NotNull(argument, nameof(argument));
        return argument.Type?.IsValueType == true && argument.Type.OriginalDefinition.SpecialType != SpecialType.System_Nullable_T ||
            argument.ConstantValue is { HasValue: true, Value: not null };
    }

    private static bool HandlesEmpty(IOperation operation)
    {
        operation = ArgumentNullGuard.NotNull(operation, nameof(operation));
        if (operation is ISwitchExpressionOperation expression)
        {
            return expression.Arms.Any(static arm => arm.Guard is null &&
                arm.Pattern is IConstantPatternOperation { Value.ConstantValue: { HasValue: true, Value: null } });
        }
        return operation is ISwitchOperation statement && statement.Cases.SelectMany(static section => section.Clauses)
            .Any(static clause => clause is ISingleValueCaseClauseOperation { Value.ConstantValue: { HasValue: true, Value: null } } or
                IPatternCaseClauseOperation { Guard: null, Pattern: IConstantPatternOperation { Value.ConstantValue: { HasValue: true, Value: null } } });
    }

    private static void Report(OperationAnalysisContext context, string reason, string status)
    {
        context = RepositoryParameterGuard.ValidateInitialized(context, context.Operation is null, nameof(context), "Value must be initialized.");
        reason = ArgumentNullGuard.NotNull(reason, nameof(reason));
        status = ArgumentNullGuard.NotNull(status, nameof(status));
        var properties = ImmutableDictionary<string, string?>.Empty.Add("Reason", reason).Add("Status", status);
        context.ReportDiagnostic(Diagnostic.Create(Rule, context.Operation.Syntax.GetLocation(), properties, reason));
    }
}
