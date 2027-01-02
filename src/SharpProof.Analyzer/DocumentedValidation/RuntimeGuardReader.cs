namespace SharpProof.Analyzer;

internal enum RejectionKind
{
    AtLeast,
    AtMost,
    Equal,
    NotEqual,
    Null,
    NotNull
}

internal readonly record struct RejectionAtom(RejectionKind Kind, long Constant)
{
    internal RejectionAtom Negate()
    {
        return Kind switch
        {
            RejectionKind.AtLeast => new(RejectionKind.AtMost, Constant - 1),
            RejectionKind.AtMost => new(RejectionKind.AtLeast, Constant + 1),
            RejectionKind.Equal => new(RejectionKind.NotEqual, Constant),
            RejectionKind.NotEqual => new(RejectionKind.Equal, Constant),
            RejectionKind.Null => new(RejectionKind.NotNull, 0),
            _ => new(RejectionKind.Null, 0)
        };
    }

    internal DeclaredValidation Accepted()
    {
        return Kind switch
        {
            RejectionKind.AtLeast => new(false, null, Constant - 1, false),
            RejectionKind.AtMost => new(false, Constant + 1, null, false),
            RejectionKind.NotEqual => new(false, Constant, Constant, false),
            RejectionKind.Null => new(true, null, null, false),
            _ => DeclaredValidation.Opaque
        };
    }

    internal static bool TryCanonical(BinaryOperatorKind kind, long constant, out RejectionAtom atom)
    {
        atom = default;
        switch (kind)
        {
            case BinaryOperatorKind.LessThan when constant > long.MinValue:
                atom = new(RejectionKind.AtMost, constant - 1);
                return true;
            case BinaryOperatorKind.LessThanOrEqual when constant < long.MaxValue:
                atom = new(RejectionKind.AtMost, constant);
                return true;
            case BinaryOperatorKind.GreaterThan when constant < long.MaxValue:
                atom = new(RejectionKind.AtLeast, constant + 1);
                return true;
            case BinaryOperatorKind.GreaterThanOrEqual when constant > long.MinValue:
                atom = new(RejectionKind.AtLeast, constant);
                return true;
            case BinaryOperatorKind.Equals:
                atom = new(RejectionKind.Equal, constant);
                return true;
            case BinaryOperatorKind.NotEquals:
                atom = new(RejectionKind.NotEqual, constant);
                return true;
            default:
                return false;
        }
    }
}

internal static class RuntimeGuardReader
{
    private static readonly ImmutableDictionary<ISymbol, DeclaredValidation> NoFacts =
        ImmutableDictionary.Create<ISymbol, DeclaredValidation>(SymbolEqualityComparer.Default);

    private static readonly ImmutableHashSet<string> ValidationResultMethods =
        ImmutableHashSet.Create(StringComparer.Ordinal, "BadRequest", "ValidationProblem", "UnprocessableEntity");

    private static readonly ImmutableHashSet<string> ThrowIfMethods =
        ImmutableHashSet.Create(
            StringComparer.Ordinal,
            "ThrowIfNull",
            "ThrowIfNullOrEmpty",
            "ThrowIfNullOrWhiteSpace",
            "ThrowIfNegative",
            "ThrowIfNegativeOrZero",
            "ThrowIfZero",
            "ThrowIfGreaterThan",
            "ThrowIfGreaterThanOrEqual",
            "ThrowIfLessThan",
            "ThrowIfLessThanOrEqual",
            "ThrowIfEqual",
            "ThrowIfNotEqual");

    internal static ImmutableDictionary<ISymbol, DeclaredValidation> Read(
        Compilation compilation,
        IMethodSymbol method,
        CancellationToken cancellationToken,
        IParameterSymbol? request = null)
    {
        compilation = RepositoryParameterGuard.NotNull(compilation, nameof(compilation));
        method = RepositoryParameterGuard.NotNull(method, nameof(method));
        var block = BodyOperation(compilation, method, cancellationToken);
        if (block is null || block.Operations.IsEmpty)
        {
            return NoFacts;
        }

        var context = new Context(method.Parameters, request);
        var statements = block.Operations;
        var index = 0;
        while (index < statements.Length && TryReadRejection(statements[index], context))
        {
            index++;
        }

        for (var late = index; late < statements.Length; late++)
        {
            if (ContainsRejection(statements[late], top: true)) { MarkMentioned(statements[late], context); }
        }

        return context.Facts;
    }

    private sealed class Context
    {
        private ImmutableDictionary<ISymbol, DeclaredValidation>.Builder? _facts;

        public Context(ImmutableArray<IParameterSymbol> parameters, IParameterSymbol? request)
        {
            RepositoryParameterGuard.RequireInitialized(parameters.IsDefault, nameof(parameters), "Array must be initialized.");
            Parameters = parameters;
            Request = request;
        }

        public ImmutableArray<IParameterSymbol> Parameters { get; }

        public IParameterSymbol? Request { get; }

        public ImmutableDictionary<ISymbol, DeclaredValidation> Facts => _facts?.ToImmutable() ?? NoFacts;

        public void Accept(ISymbol subject, DeclaredValidation fact)
        {
            subject = RepositoryParameterGuard.NotNull(subject, nameof(subject));
            fact = RepositoryParameterGuard.NotNull(fact, nameof(fact));
            _facts ??= NoFacts.ToBuilder();
            _facts[subject] = _facts.TryGetValue(subject, out var existing) ? existing.And(fact) : fact;
        }

        public bool Tracks(IParameterSymbol parameter)
        {
            parameter = RepositoryParameterGuard.NotNull(parameter, nameof(parameter));
            return parameter.RefKind == RefKind.None &&
                parameter.Ordinal >= 0 && parameter.Ordinal < Parameters.Length &&
                SymbolEqualityComparer.Default.Equals(Parameters[parameter.Ordinal], parameter);
        }
    }

    private static IBlockOperation? BodyOperation(
        Compilation compilation,
        IMethodSymbol method,
        CancellationToken cancellationToken)
    {
        var syntax = method.DeclaringSyntaxReferences.IsDefaultOrEmpty
            ? null : method.DeclaringSyntaxReferences[0].GetSyntax(cancellationToken);
        var body = syntax switch
        {
            MethodDeclarationSyntax { Body: { } methodBody } => methodBody,
            AnonymousFunctionExpressionSyntax { Block: { } lambdaBody } => lambdaBody,
            _ => null
        };
        if (body is null ||
            !AnalyzedTrees.TryGetSemanticModel(compilation, syntax!.SyntaxTree, out var model) ||
            model is null)
        {
            return null;
        }

        return model.GetOperation(body, cancellationToken) as IBlockOperation;
    }

    private static bool TryReadRejection(IOperation statement, Context context)
    {
        switch (DeclaredValidationReader.Strip(statement))
        {
            case IConditionalOperation { WhenFalse: null } conditional when RejectsOnEntry(conditional.WhenTrue):
                var disjuncts = ImmutableArray.CreateBuilder<IOperation>();
                CollectDisjuncts(conditional.Condition, disjuncts);
                foreach (var disjunct in disjuncts.ToImmutable())
                {
                    ReadDisjunct(disjunct, context);
                }

                return true;

            case IExpressionStatementOperation { Operation: IInvocationOperation invocation }
                when IsThrowIf(invocation):
                if (invocation.Arguments.Any(static argument => argument.Parameter?.Name == "paramName" &&
                    !argument.Value.ConstantValue.HasValue && DeclaredValidationReader.Strip(argument.Value) is not IParameterReferenceOperation))
                {
                    return false;
                }

                if (TryReadThrowIf(invocation, context, out var subject, out var atom) && subject is not null && TypeFits(subject, atom))
                {
                    context.Accept(subject, atom.Accepted());
                }
                else
                {
                    MarkMentioned(invocation, context);
                }

                return true;

            case IThrowOperation:
            case IExpressionStatementOperation { Operation: IInvocationOperation } when IsFastEndpointsThrow(DeclaredValidationReader.Strip(statement)):
                foreach (var parameter in context.Parameters)
                {
                    if (parameter.RefKind == RefKind.None)
                    {
                        context.Accept(parameter, DeclaredValidation.Opaque);
                    }
                }

                return true;

            default:
                return false;
        }
    }

    private static void ReadDisjunct(IOperation disjunct, Context context)
    {
        var mentioned = SubjectsMentioned(disjunct, context);
        if (mentioned.IsEmpty)
        {
            return;
        }

        if (mentioned.Length == 1 &&
            TryRead(disjunct, operation => SubjectOf(operation, context), out var subject, out var atom) &&
            subject is not null &&
            SymbolEqualityComparer.Default.Equals(subject, mentioned[0]) &&
            TypeFits(subject, atom))
        { context.Accept(subject, atom.Accepted()); return; }

        foreach (var mentionedSubject in mentioned) { context.Accept(mentionedSubject, DeclaredValidation.Opaque); }
    }

    private static void MarkMentioned(IOperation operation, Context context)
    {
        foreach (var subject in SubjectsMentioned(operation, context)) { context.Accept(subject, DeclaredValidation.Opaque); }
    }

    internal static bool TypeFits(ISymbol subject, RejectionAtom atom)
    {
        return (subject as ITypeSymbol ?? (subject as IParameterSymbol)?.Type ?? (subject as IPropertySymbol)?.Type) is { } type &&
            (atom.Kind is RejectionKind.Null or RejectionKind.NotNull
                ? type.IsReferenceType
                : IntegralDomain.TryGet(type, out _, out _));
    }

    private static ISymbol? SubjectOf(IOperation operation, Context context)
    {
        switch (DeclaredValidationReader.Strip(operation))
        {
            case IParameterReferenceOperation reference when context.Tracks(reference.Parameter):
                return reference.Parameter;

            case IPropertyReferenceOperation { Instance: { } instance, Property: var property }
                when context.Request is not null &&
                    DeclaredValidationReader.Strip(instance) is IParameterReferenceOperation owner &&
                    SymbolEqualityComparer.Default.Equals(owner.Parameter, context.Request):
                return property;

            default:
                return null;
        }
    }

    private static bool IsThrowIf(IInvocationOperation invocation)
    {
        return NamespaceNames.Of(invocation.TargetMethod.ContainingNamespace) == "System" &&
            invocation.TargetMethod.ContainingType is { Name: "ArgumentNullException" or "ArgumentOutOfRangeException" or "ArgumentException" } &&
            SymbolEqualityComparer.Default.Equals(invocation.TargetMethod.ContainingAssembly,
                invocation.SemanticModel?.Compilation.GetSpecialType(SpecialType.System_Object).ContainingAssembly) &&
            ThrowIfMethods.Contains(invocation.TargetMethod.Name);
    }

    private static bool IsFastEndpointsThrow(IOperation operation)
    {
        return operation is IExpressionStatementOperation { Operation: IInvocationOperation invocation } &&
            IsFastEndpointsCall(invocation, throwOnly: true);
    }

    private static bool IsFastEndpointsError(IInvocationOperation invocation)
    { return IsFastEndpointsCall(invocation, throwOnly: false); }

    private static bool IsFastEndpointsCall(IInvocationOperation invocation, bool throwOnly)
    {
        return IsFastEndpoints(invocation) && (throwOnly
            ? invocation.TargetMethod.Name == "ThrowError"
            : invocation.TargetMethod.Name is "ThrowError" or "AddError" or "ThrowIfAnyErrors");
    }

    private static bool IsFastEndpoints(IInvocationOperation invocation)
    {
        return NamespaceNames.Of(invocation.TargetMethod.ContainingNamespace).StartsWith("FastEndpoints", StringComparison.Ordinal);
    }

    private static bool TryReadThrowIf(
        IInvocationOperation invocation,
        Context context,
        out ISymbol? subject,
        out RejectionAtom atom)
    {
        atom = default;
        var (value, bound) = AnalyzerSyntaxHelpers.FirstTwoArguments(invocation);
        subject = value is null ? null : SubjectOf(value.Value, context);
        if (subject is null)
        {
            return false;
        }

        var name = invocation.TargetMethod.Name;
        if (name is "ThrowIfNull" or "ThrowIfNullOrEmpty" or "ThrowIfNullOrWhiteSpace")
        {
            atom = new(RejectionKind.Null, 0);
            return true;
        }

        var kind = name switch
        {
            "ThrowIfNegative" => BinaryOperatorKind.LessThan,
            "ThrowIfNegativeOrZero" => BinaryOperatorKind.LessThanOrEqual,
            "ThrowIfZero" => BinaryOperatorKind.Equals,
            "ThrowIfGreaterThan" => BinaryOperatorKind.GreaterThan,
            "ThrowIfGreaterThanOrEqual" => BinaryOperatorKind.GreaterThanOrEqual,
            "ThrowIfLessThan" => BinaryOperatorKind.LessThan,
            "ThrowIfLessThanOrEqual" => BinaryOperatorKind.LessThanOrEqual,
            "ThrowIfEqual" => BinaryOperatorKind.Equals,
            _ => BinaryOperatorKind.NotEquals
        };
        if (name is "ThrowIfNegative" or "ThrowIfNegativeOrZero" or "ThrowIfZero")
        {
            return RejectionAtom.TryCanonical(kind, 0, out atom);
        }
        if (bound is null || !DeclaredValidationReader.TryConstant(bound.Value, out var constant))
        {
            return false;
        }

        return RejectionAtom.TryCanonical(kind, constant, out atom);
    }

    internal static bool TryRead(IOperation operation, Func<IOperation, ISymbol?> subjectOf, out ISymbol? subject, out RejectionAtom atom)
    {
        subject = null;
        atom = default;
        switch (DeclaredValidationReader.Strip(operation))
        {
            case IUnaryOperation { OperatorKind: UnaryOperatorKind.Not } negation:
                if (!TryRead(negation.Operand, subjectOf, out subject, out var inner))
                {
                    return false;
                }

                atom = inner.Negate();
                return true;

            case IIsPatternOperation { Pattern: IConstantPatternOperation constant } isNull
                when subjectOf(isNull.Value) is { } nullSubject && DeclaredValidationReader.IsNullLiteral(constant.Value):
                subject = nullSubject; atom = new(RejectionKind.Null, 0); return true;

            case IIsPatternOperation { Pattern: INegatedPatternOperation { Pattern: IConstantPatternOperation constant } } isNotNull
                when subjectOf(isNotNull.Value) is { } notNullSubject && DeclaredValidationReader.IsNullLiteral(constant.Value):
                subject = notNullSubject; atom = new(RejectionKind.NotNull, 0); return true;

            case IInvocationOperation nullCheck
                when nullCheck.TargetMethod is { IsStatic: true, Name: "IsNullOrEmpty" or "IsNullOrWhiteSpace" } &&
                    NamespaceNames.Of(nullCheck.TargetMethod.ContainingNamespace) == "System" &&
                    nullCheck.TargetMethod.ContainingType is { Name: "String" } &&
                    SymbolEqualityComparer.Default.Equals(nullCheck.TargetMethod.ContainingAssembly,
                        nullCheck.SemanticModel?.Compilation.GetSpecialType(SpecialType.System_Object).ContainingAssembly) &&
                    nullCheck.Arguments.Length == 1:
                if (subjectOf(nullCheck.Arguments[0].Value) is not { } nullCheckSubject)
                {
                    return false;
                }
                subject = nullCheckSubject;
                atom = new(RejectionKind.Null, 0);
                return true;

            case IBinaryOperation comparison:
                return TryReadComparison(comparison, subjectOf, out subject, out atom);

            default:
                return false;
        }
    }

    private static bool TryReadComparison(IBinaryOperation comparison, Func<IOperation, ISymbol?> subjectOf, out ISymbol? subject, out RejectionAtom atom)
    {
        subject = null;
        atom = default;
        if (comparison.OperatorMethod != null)
        {
            return false;
        }

        var left = DeclaredValidationReader.Strip(comparison.LeftOperand);
        var right = DeclaredValidationReader.Strip(comparison.RightOperand);
        IOperation other;
        bool subjectOnLeft;
        if (subjectOf(left) is { } leftSubject)
        {
            subject = leftSubject;
            other = right;
            subjectOnLeft = true;
        }
        else if (subjectOf(right) is { } rightSubject)
        {
            subject = rightSubject;
            other = left;
            subjectOnLeft = false;
        }
        else
        {
            return false;
        }

        if (DeclaredValidationReader.IsNullLiteral(other))
        {
            atom = comparison.OperatorKind == BinaryOperatorKind.Equals ? new(RejectionKind.Null, 0)
                : comparison.OperatorKind == BinaryOperatorKind.NotEquals ? new(RejectionKind.NotNull, 0)
                : default;
            return atom.Kind is RejectionKind.Null or RejectionKind.NotNull;
        }

        if (!DeclaredValidationReader.TryConstant(other, out var constant))
        {
            return false;
        }

        var kind = subjectOnLeft ? comparison.OperatorKind : DeclaredValidationReader.Mirror(comparison.OperatorKind);
        return RejectionAtom.TryCanonical(kind, constant, out atom);
    }

    private static void CollectDisjuncts(IOperation condition, ImmutableArray<IOperation>.Builder builder)
    {
        var stripped = DeclaredValidationReader.Strip(condition);
        if (stripped is IBinaryOperation { OperatorKind: BinaryOperatorKind.ConditionalOr or BinaryOperatorKind.Or } disjunction)
        {
            CollectDisjuncts(disjunction.LeftOperand, builder);
            CollectDisjuncts(disjunction.RightOperand, builder);
            return;
        }

        builder.Add(stripped);
    }

    private static bool RejectsOnEntry(IOperation branch)
    {
        switch (DeclaredValidationReader.Strip(branch))
        {
            case IBlockOperation { Operations.Length: 1 } block:
                return RejectsOnEntry(block.Operations[0]);
            case IThrowOperation:
                return true;
            case IReturnOperation { ReturnedValue: { } value }:
                return IsValidationResult(value);
            case IExpressionStatementOperation { Operation: IInvocationOperation }:
                return IsFastEndpointsThrow(DeclaredValidationReader.Strip(branch));
            default:
                return false;
        }
    }

    private static bool IsValidationResult(IOperation value)
    {
        return DeclaredValidationReader.Strip(value) is IInvocationOperation invocation &&
            ValidationResultMethods.Contains(invocation.TargetMethod.Name) &&
            NamespaceNames.Of(invocation.TargetMethod.ContainingNamespace).StartsWith("Microsoft.AspNetCore", StringComparison.Ordinal);
    }

    private static bool ContainsRejection(IOperation operation, bool top)
    {
        switch (DeclaredValidationReader.Strip(operation))
        {
            case IAnonymousFunctionOperation:
                return false;
            case IThrowOperation:
                return true;
            case IReturnOperation returned when !top || (returned.ReturnedValue is { } value && IsValidationResult(value)):
                return true;
            case IExpressionStatementOperation { Operation: IInvocationOperation invocation }
                when IsThrowIf(invocation) || IsFastEndpointsError(invocation):
                return true;
        }

        foreach (var child in operation.ChildOperations)
        {
            if (ContainsRejection(child, top: false))
            {
                return true;
            }
        }

        return false;
    }

    private static ImmutableArray<ISymbol> SubjectsMentioned(IOperation operation, Context context)
    {
        var builder = ImmutableArray.CreateBuilder<ISymbol>();
        CollectSubjects(operation, context, builder);
        return builder.ToImmutable().Distinct<ISymbol>(SymbolEqualityComparer.Default).ToImmutableArray();
    }

    private static void CollectSubjects(IOperation operation, Context context, ImmutableArray<ISymbol>.Builder builder)
    {
        if (SubjectOf(operation, context) is { } subject)
        {
            builder.Add(subject);
            return;
        }

        foreach (var child in operation.ChildOperations)
        {
            CollectSubjects(child, context, builder);
        }
    }

}
