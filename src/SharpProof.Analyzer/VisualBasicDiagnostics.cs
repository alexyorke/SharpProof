namespace SharpProof.Analyzer;

internal static class VisualBasicDiagnostics
{
    internal static readonly DiagnosticDescriptor Rule = new(
        "SP0067", AnalyzerResources.Localizable(nameof(AnalyzerResources.SP0067_Title)),
        "{0}", "Safety", DiagnosticSeverity.Error, isEnabledByDefault: true,
        description: AnalyzerResources.Localizable(nameof(AnalyzerResources.SP0067_Description)),
        helpLinkUri: "https://github.com/alexyorke/SharpProof/blob/master/docs/diagnostic-examples.md#sp0067",
        customTags: [WellKnownDiagnosticTags.CompilationEnd]);

    internal static void Register(CompilationStartAnalysisContext context)
    {
        context = RepositoryParameterGuard.ValidateInitialized(context, context.Compilation is null, nameof(context), "Value must be initialized.");
        // Registered exclusively by the Visual Basic compilation driver.
        context.RegisterSyntaxTreeAction(tree => CheckOptions(tree, context.Compilation));
        RegisterConstructorDispatch(context);
    }

    // VB runs derived field initializers after the base constructor. Collect
    // calls and reads independently so declaration order and file boundaries
    // do not affect virtual dispatch.
    private static void RegisterConstructorDispatch(CompilationStartAnalysisContext context)
    {
        context = RepositoryParameterGuard.ValidateInitialized(context, context.Compilation is null, nameof(context), "Value must be initialized.");
        var calls = new ConcurrentDictionary<IMethodSymbol, ConcurrentBag<Location>>(SymbolEqualityComparer.Default);
        var reads = new ConcurrentDictionary<IMethodSymbol, Location>(SymbolEqualityComparer.Default);
        context.RegisterOperationAction(action =>
        {
            if (action.ContainingSymbol is IMethodSymbol { MethodKind: MethodKind.Constructor } &&
                action.Operation is IInvocationOperation { IsVirtual: true, Instance: IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance } } call &&
                !AnalyzerGeneratedCodePolicy.IsGenerated(action.ContainingSymbol, call.Syntax.SyntaxTree, action.Compilation, action.CancellationToken))
            {
                calls.GetOrAdd(call.TargetMethod.OriginalDefinition, static _ => []).Add(call.Syntax.GetLocation());
            }
        }, OperationKind.Invocation);
        context.RegisterOperationAction(action =>
        {
            if (action.ContainingSymbol is IMethodSymbol { OverriddenMethod: not null } method &&
                action.Operation is IFieldReferenceOperation { Instance: IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance } } field &&
                SymbolEqualityComparer.Default.Equals(field.Field.ContainingType, method.ContainingType) &&
                !(field.Parent is ISimpleAssignmentOperation assignment && ReferenceEquals(assignment.Target, field)) &&
                !AnalyzerGeneratedCodePolicy.IsGenerated(method, field.Syntax.SyntaxTree, action.Compilation, action.CancellationToken))
            {
                var location = field.Syntax.GetLocation();
                reads.AddOrUpdate(method, location, (_, prior) => prior.SourceSpan.Start <= location.SourceSpan.Start ? prior : location);
            }
        }, OperationKind.FieldReference);
        context.RegisterCompilationEndAction(end =>
        {
            foreach (var read in reads)
            {
                for (var method = read.Key.OverriddenMethod; method != null; method = method.OverriddenMethod)
                {
                    end.CancellationToken.ThrowIfCancellationRequested();
                    if (!calls.TryGetValue(method.OriginalDefinition, out var sites))
                    { continue; }
                    const string reason = "DerivedFieldBeforeInitialization";
                    var properties = ImmutableDictionary<string, string?>.Empty.Add("Reason", reason).Add("Status", "Unknown");
                    foreach (var site in sites)
                    {
                        end.ReportDiagnostic(Diagnostic.Create(Rule, site, [read.Value], properties, reason));
                    }
                }
            }
        });
    }

    private static void CheckOptions(SyntaxTreeAnalysisContext context, Compilation compilation)
    {
        context = RepositoryParameterGuard.ValidateInitialized(context, context.Tree is null, nameof(context), "Value must be initialized.");
        compilation = ArgumentNullGuard.NotNull(compilation, nameof(compilation));
        if (AnalyzerGeneratedCodePolicy.IsGenerated(context.Tree, compilation, context.CancellationToken))
        { return; }
        var location = SharpProof.Compiler.Semantics.VisualBasicBinding.StrictViolation(context.Tree, compilation.Options, context.CancellationToken);
        if (location is null)
        { return; }
        var properties = ImmutableDictionary<string, string?>.Empty.Add("Reason", "OptionStrictRequired");
        context.ReportDiagnostic(Diagnostic.Create(Rule, location,
            properties, "Option Strict On is required"));
    }

    internal static void Analyze(OperationBlockAnalysisContext context)
    {
        RepositoryParameterGuard.RequireInitialized(context.Equals(default(OperationBlockAnalysisContext)), nameof(context), "Value must be initialized.");
        if (CompilerConfiguration.FromOptions(context.Options).Profile != SharpProofProfile.Strict)
        { return; }
        foreach (var block in context.OperationBlocks)
        {
            if (AnalyzerGeneratedCodePolicy.IsGenerated(context.OwningSymbol, block.Syntax.SyntaxTree, context.Compilation, context.CancellationToken))
            { continue; }
            foreach (var operation in block.DescendantsAndSelf())
            {
                context.CancellationToken.ThrowIfCancellationRequested();
                var reason = operation switch
                {
                    IBinaryOperation binary when HasEagerHazard(binary) => "EagerBooleanGuard",
                    IBinaryOperation { IsLifted: true, OperatorKind: BinaryOperatorKind.Equals or BinaryOperatorKind.NotEquals } comparison
                        when !HasValue(comparison.LeftOperand, context.CancellationToken) ||
                             !HasValue(comparison.RightOperand, context.CancellationToken) => "NullableComparison",
                    IConversionOperation { Operand.Type.SpecialType: SpecialType.System_Object, Type.IsValueType: true } conversion
                        when conversion.Type!.OriginalDefinition.SpecialType != SpecialType.System_Nullable_T &&
                             conversion.Operand is not IObjectCreationOperation &&
                             !Guarded(conversion.Operand, nullable: false, context.CancellationToken) => "NothingCoercion",
                    IConversionOperation { Type.TypeKind: TypeKind.Enum } cast when !DeclaredMember(cast) => "EnumMembershipUnproved",
                    IDynamicInvocationOperation or IDynamicMemberReferenceOperation => "LateBinding",
                    _ => null
                };
                if (reason is null)
                { continue; }
                var properties = ImmutableDictionary<string, string?>.Empty.Add("Reason", reason);
                context.ReportDiagnostic(Diagnostic.Create(Rule, operation.Syntax.GetLocation(), properties, reason));
            }
        }
    }

    internal static bool HasValue(IOperation operand, CancellationToken cancellation)
    {
        operand = ArgumentNullGuard.NotNull(operand, nameof(operand));
        return operand.Type?.OriginalDefinition.SpecialType != SpecialType.System_Nullable_T ||
            operand is IConversionOperation { Operand.Type.IsValueType: true } conversion &&
            conversion.Operand.Type.OriginalDefinition.SpecialType != SpecialType.System_Nullable_T ||
            Guarded(operand, nullable: true, cancellation);
    }

    internal static bool Guarded(IOperation value, bool nullable, CancellationToken cancellation)
    {
        value = ArgumentNullGuard.NotNull(value, nameof(value));
        if (Subject(value) is not IParameterSymbol { RefKind: RefKind.None } parameter)
        { return false; }
        foreach (var parent in OperationAncestors.Of(value))
        {
            cancellation.ThrowIfCancellationRequested();
            if (parent is IBinaryOperation { OperatorMethod: null, OperatorKind: BinaryOperatorKind.ConditionalAnd or BinaryOperatorKind.ConditionalOr } logical &&
                logical.RightOperand.Syntax.Span.Contains(value.Syntax.Span) &&
                Proves(logical.LeftOperand, parameter, nullable, logical.OperatorKind == BinaryOperatorKind.ConditionalAnd))
            { return Unchanged(logical, parameter); }
            if (parent is IConditionalOperation conditional &&
                (conditional.WhenTrue.Syntax.Span.Contains(value.Syntax.Span) && Proves(conditional.Condition, parameter, nullable, true) ||
                 conditional.WhenFalse?.Syntax.Span.Contains(value.Syntax.Span) == true && Proves(conditional.Condition, parameter, nullable, false)))
            { return Unchanged(conditional, parameter); }
            if (parent is not IBlockOperation block)
            { continue; }
            for (var index = 1; index < block.Operations.Length; index++)
            {
                if (block.Operations[index].Syntax.Span.Contains(value.Syntax.Span) &&
                    block.Operations[index - 1] is IConditionalOperation { WhenFalse: null } guard &&
                    Proves(guard.Condition, parameter, nullable, false))
                {
                    var exit = guard.WhenTrue is IBlockOperation { Operations.Length: 1 } branch ? branch.Operations[0] : guard.WhenTrue;
                    return exit is IReturnOperation or IThrowOperation && Unchanged(block.Operations[index], parameter);
                }
            }
        }
        return false;
    }

    private static bool Unchanged(IOperation region, IParameterSymbol parameter)
    {
        region = ArgumentNullGuard.NotNull(region, nameof(region));
        parameter = ArgumentNullGuard.NotNull(parameter, nameof(parameter));
        return !region.Descendants().Any(operation => operation switch
        {
            IAssignmentOperation write => SymbolEqualityComparer.Default.Equals(Subject(write.Target), parameter),
            IArgumentOperation { Parameter.RefKind: RefKind.Ref or RefKind.Out } argument =>
                SymbolEqualityComparer.Default.Equals(Subject(argument.Value), parameter),
            _ => false
        });
    }

    private static bool Proves(IOperation condition, IParameterSymbol parameter, bool nullable, bool taken)
    {
        condition = ArgumentNullGuard.NotNull(condition, nameof(condition));
        parameter = ArgumentNullGuard.NotNull(parameter, nameof(parameter));
        // A lifted AndAlso/OrElse can insert a Boolean-to-Nullable conversion
        // around the guard. It preserves both truth values.
        if (condition is IConversionOperation { OperatorMethod: null, Operand.Type.SpecialType: SpecialType.System_Boolean } conversion &&
            conversion.Type?.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T)
        { condition = conversion.Operand; }
        if (condition is IUnaryOperation { OperatorMethod: null, OperatorKind: UnaryOperatorKind.Not } negation)
        {
            condition = negation.Operand;
            taken = !taken;
        }
        if (nullable)
        {
            return taken && condition is IPropertyReferenceOperation { Property.Name: "HasValue", Property.ContainingType.OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } property &&
                SymbolEqualityComparer.Default.Equals(Subject(property.Instance), parameter);
        }
        return condition is IBinaryOperation { OperatorMethod: null } comparison &&
            comparison.OperatorKind == (taken ? BinaryOperatorKind.NotEquals : BinaryOperatorKind.Equals) &&
            (comparison.LeftOperand.ConstantValue is { HasValue: true, Value: null } && SymbolEqualityComparer.Default.Equals(Subject(comparison.RightOperand), parameter) ||
             comparison.RightOperand.ConstantValue is { HasValue: true, Value: null } && SymbolEqualityComparer.Default.Equals(Subject(comparison.LeftOperand), parameter));
    }

    private static bool DeclaredMember(IConversionOperation cast)
    {
        cast = ArgumentNullGuard.NotNull(cast, nameof(cast));
        return cast.ConstantValue is { HasValue: true, Value: { } value } &&
            cast.Type!.GetMembers().OfType<IFieldSymbol>().Any(field => field.HasConstantValue && Equals(field.ConstantValue, value));
    }

    private static bool HasEagerHazard(IBinaryOperation binary)
    {
        binary = ArgumentNullGuard.NotNull(binary, nameof(binary));
        if (binary.OperatorKind is not (BinaryOperatorKind.And or BinaryOperatorKind.Or) ||
            binary.Type?.SpecialType != SpecialType.System_Boolean)
        { return false; }
        var subject = binary.LeftOperand switch
        {
            IBinaryOperation { OperatorMethod: null, OperatorKind: BinaryOperatorKind.Equals or BinaryOperatorKind.NotEquals } guard =>
                guard.RightOperand.ConstantValue.HasValue ? guard.LeftOperand :
                guard.LeftOperand.ConstantValue.HasValue ? guard.RightOperand : null,
            IPropertyReferenceOperation { Property.Name: "HasValue", Property.ContainingType.OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } property => property.Instance,
            _ => null
        };
        var symbol = Subject(subject);
        if (symbol is null)
        { return false; }
        foreach (var operation in binary.RightOperand.DescendantsAndSelf())
        {
            var receiver = operation switch
            {
                IMemberReferenceOperation member => member.Instance,
                IInvocationOperation invocation => invocation.Instance,
                IArrayElementReferenceOperation array => array.ArrayReference,
                IBinaryOperation { OperatorKind: BinaryOperatorKind.Divide or BinaryOperatorKind.IntegerDivide or BinaryOperatorKind.Remainder } division => division.RightOperand,
                _ => null
            };
            if (SymbolEqualityComparer.Default.Equals(Subject(receiver), symbol))
            { return true; }
        }
        return false;
    }

    private static ISymbol? Subject(IOperation? value)
    {
        while (value is IConversionOperation { OperatorMethod: null } conversion)
        { value = conversion.Operand; }
        return value switch
        {
            IParameterReferenceOperation parameter => parameter.Parameter,
            ILocalReferenceOperation local => local.Local,
            _ => null
        };
    }
}
