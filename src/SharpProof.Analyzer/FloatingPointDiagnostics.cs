namespace SharpProof.Analyzer;

internal static class FloatingPointDiagnostics
{
    internal static readonly DiagnosticDescriptor Rule = new(
        "SP0072", AnalyzerResources.Localizable(nameof(AnalyzerResources.SP0072_Title)),
        "{0}", "Safety", DiagnosticSeverity.Error, isEnabledByDefault: true,
        description: AnalyzerResources.Localizable(nameof(AnalyzerResources.SP0072_Description)),
        helpLinkUri: "https://github.com/alexyorke/SharpProof/blob/master/docs/diagnostic-examples.md#sp0072");

    internal static void Register(CompilationStartAnalysisContext context)
    {
        context = RepositoryParameterGuard.ValidateInitialized(context, context.Compilation is null, nameof(context), "Value must be initialized.");
        context.RegisterOperationAction(Analyze, OperationKind.Binary, OperationKind.Invocation);
    }

    private static void Analyze(OperationAnalysisContext context)
    {
        context = RepositoryParameterGuard.ValidateInitialized(context, context.Operation is null, nameof(context), "Value must be initialized.");
        var operation = context.Operation;
        if (operation is IBinaryOperation { OperatorMethod: null } binary &&
            binary.OperatorKind is BinaryOperatorKind.LessThan or BinaryOperatorKind.LessThanOrEqual or
                BinaryOperatorKind.GreaterThan or BinaryOperatorKind.GreaterThanOrEqual)
        {
            Check(context, binary.LeftOperand);
            Check(context, binary.RightOperand);
        }
        else if (operation is IInvocationOperation call && IsExtremum(call.TargetMethod, context.Compilation))
        {
            foreach (var argument in call.Arguments)
            { Check(context, argument.Value); }
        }
        else if (operation is IInvocationOperation { TargetMethod.Name: "Sort", Arguments.Length: > 0 } sort &&
            sort.TargetMethod.ContainingType.SpecialType == SpecialType.System_Array &&
            sort.Arguments[0].Value is { Type: IArrayTypeSymbol array } sequence &&
            CSharpOperationSemantics.IsIeeeFloatingPoint(array.ElementType))
        {
            if (sequence is IArrayCreationOperation { Initializer: { } initializer })
            {
                foreach (var element in initializer.ElementValues)
                { Check(context, element); }
            }
            else if (sequence is not IArrayCreationOperation)
            { Report(context, sequence); }
        }
    }

    internal static bool IsIntrinsic(IMethodSymbol method, Compilation compilation)
    {
        method = ArgumentNullGuard.NotNull(method, nameof(method));
        compilation = ArgumentNullGuard.NotNull(compilation, nameof(compilation));
        return IsExtremum(method, compilation) ||
            method is { IsStatic: true, Arity: 0, Parameters.Length: 1, ReturnType.SpecialType: SpecialType.System_Boolean } &&
            method.Name is "IsNaN" or "IsFinite" or "IsInfinity" or "IsPositiveInfinity" or "IsNegativeInfinity" &&
            CSharpOperationSemantics.IsIeeeFloatingPoint(method.ContainingType) &&
            method.Parameters[0].Type.SpecialType == method.ContainingType.SpecialType;
    }

    private static bool IsExtremum(IMethodSymbol method, Compilation compilation)
    {
        method = ArgumentNullGuard.NotNull(method, nameof(method));
        compilation = ArgumentNullGuard.NotNull(compilation, nameof(compilation));
        return method is { IsStatic: true, Arity: 0, Name: "Min" or "Max", Parameters.Length: 2 } &&
            CSharpOperationSemantics.IsIeeeFloatingPoint(method.ReturnType) &&
            method.Parameters.All(parameter => parameter.Type.SpecialType == method.ReturnType.SpecialType) &&
            (SymbolEqualityComparer.Default.Equals(method.ContainingType, compilation.GetTypeByMetadataName("System.Math")) ||
             SymbolEqualityComparer.Default.Equals(method.ContainingType, compilation.GetTypeByMetadataName("System.MathF")));
    }

    private static void Check(OperationAnalysisContext context, IOperation value)
    {
        context = RepositoryParameterGuard.ValidateInitialized(context, context.Operation is null, nameof(context), "Value must be initialized.");
        value = ArgumentNullGuard.NotNull(value, nameof(value));
        if (value.Type?.SpecialType is not (SpecialType.System_Single or SpecialType.System_Double))
        { return; }
        context.CancellationToken.ThrowIfCancellationRequested();
        if (AnalyzerGeneratedCodePolicy.IsGenerated(context.ContainingSymbol, value.Syntax.SyntaxTree, context.Compilation, context.CancellationToken))
        { return; }
        if (value.ConstantValue.HasValue)
        {
            if (value.ConstantValue.Value is double number && !double.IsNaN(number) ||
                value.ConstantValue.Value is float single && !float.IsNaN(single))
            { return; }
        }
        else if (value is IConversionOperation { OperatorMethod: null, Operand.Type: { } source } &&
            (CSharpOperationSemantics.TryGetScalarInteger(source.SpecialType, out _) || source.SpecialType == SpecialType.System_Decimal))
        { return; }
        else if (value is IParameterReferenceOperation { Parameter.RefKind: RefKind.None } reference &&
            Guarded(reference, context.CancellationToken))
        { return; }
        Report(context, value);
    }

    private static void Report(OperationAnalysisContext context, IOperation value)
    {
        context = RepositoryParameterGuard.ValidateInitialized(context, context.Operation is null, nameof(context), "Value must be initialized.");
        value = ArgumentNullGuard.NotNull(value, nameof(value));
        if (AnalyzerGeneratedCodePolicy.IsGenerated(context.ContainingSymbol, value.Syntax.SyntaxTree, context.Compilation, context.CancellationToken))
        { return; }
        var properties = ImmutableDictionary<string, string?>.Empty.Add("Reason", "NaNExclusionUnproved");
        context.ReportDiagnostic(Diagnostic.Create(Rule, value.Syntax.GetLocation(), properties, "NaNExclusionUnproved"));
    }

    private static bool Guarded(IParameterReferenceOperation reference, CancellationToken cancellation)
    {
        reference = ArgumentNullGuard.NotNull(reference, nameof(reference));
        foreach (var ancestor in OperationAncestors.Of(reference))
        {
            cancellation.ThrowIfCancellationRequested();
            if (ancestor is IConditionalOperation conditional &&
                (conditional.WhenTrue.Syntax.Span.Contains(reference.Syntax.Span) && ExcludesNaN(conditional.Condition, reference.Parameter, true) ||
                 conditional.WhenFalse?.Syntax.Span.Contains(reference.Syntax.Span) == true && ExcludesNaN(conditional.Condition, reference.Parameter, false)))
            {
                return !conditional.Descendants().OfType<IAssignmentOperation>().Any(write => write.Target is IParameterReferenceOperation target &&
                    SymbolEqualityComparer.Default.Equals(target.Parameter, reference.Parameter));
            }
            if (ancestor is not IBlockOperation block)
            { continue; }
            for (var i = 1; i < block.Operations.Length; i++)
            {
                if (block.Operations[i].Syntax.Span.Contains(reference.Syntax.Span) &&
                    block.Operations[i - 1] is IConditionalOperation { WhenFalse: null } guard &&
                    ExcludesNaN(guard.Condition, reference.Parameter, false))
                {
                    var exit = guard.WhenTrue is IBlockOperation { Operations.Length: 1 } branch ? branch.Operations[0] : guard.WhenTrue;
                    return exit is IThrowOperation or IReturnOperation;
                }
            }
        }
        return false;
    }

    private static bool ExcludesNaN(IOperation condition, IParameterSymbol parameter, bool taken)
    {
        condition = ArgumentNullGuard.NotNull(condition, nameof(condition));
        parameter = ArgumentNullGuard.NotNull(parameter, nameof(parameter));
        if (condition is IUnaryOperation { OperatorKind: UnaryOperatorKind.Not, OperatorMethod: null } negated)
        {
            condition = negated.Operand;
            taken = !taken;
        }
        if (condition is IBinaryOperation { OperatorMethod: null, IsLifted: false } comparison &&
            (comparison.LeftOperand is IParameterReferenceOperation left && SymbolEqualityComparer.Default.Equals(left.Parameter, parameter) ||
             comparison.RightOperand is IParameterReferenceOperation right && SymbolEqualityComparer.Default.Equals(right.Parameter, parameter)))
        {
            // IEEE ordered comparisons and equality are false for NaN.
            // Inequality is true for NaN, so only its false path is useful.
            return CSharpOperationSemantics.ExcludesNaN(comparison.OperatorKind, taken);
        }
        return condition is IInvocationOperation { Arguments.Length: 1 } test &&
            test.TargetMethod.ContainingType.SpecialType == parameter.Type.SpecialType &&
            CSharpOperationSemantics.ExcludesNaN(test.TargetMethod.Name, taken) &&
            test.Arguments[0].Value is IParameterReferenceOperation input &&
            SymbolEqualityComparer.Default.Equals(input.Parameter, parameter);
    }
}
