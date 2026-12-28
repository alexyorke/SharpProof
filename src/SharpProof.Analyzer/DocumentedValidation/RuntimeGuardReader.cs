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

// One comparison that rejects a parameter's value, in canonical form. For
// example "value < c" rejects as AtMost(c - 1), so each integral comparison has
// exactly one encoding and its negation is the accepted set.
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

    // The values this rejection lets through, as a fact on the subject.
    // Rejecting "!= c" accepts exactly c. Rejecting "== c" leaves every other
    // value, which is not an interval, so it is Unknown.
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

    // Builds the canonical rejection for "value <op> constant". Boundary
    // constants whose adjacent value does not exist are refused rather than
    // wrapped, so every accepted encoding is exact.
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

// Reads the validation a method body performs at entry: the leading statements
// that reject some inputs before any other work. Each rejection is a condition
// that throws, returns a validation result, calls an ArgumentException ThrowIf
// method, or calls a FastEndpoints ThrowError. A rejection whose meaning is not one
// canonical comparison on a single subject leaves each subject it mentions Unknown,
// and so does any later statement that exits the body, since this reader stops at the
// first statement it does not understand.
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

    // The validation each subject is known to be subject to at runtime. A subject is a
    // parameter, or a property of the request parameter when one is given, since an
    // endpoint's request object carries its validated values. Subjects the body never
    // rejects are absent and have no runtime facts.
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
            MarkLateRejections(statements[late], context);
        }

        return context.Facts;
    }

    // What one read of a body knows: the parameters it tracks, the request parameter whose
    // properties it tracks, and the facts established so far.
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

        // A captured parameter can have the same ordinal as a lambda parameter.
        // Use the ordinal to find the candidate, then check its symbol.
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
        // A method body, or the block of a lambda handler. An expression-bodied
        // lambda has no leading statements to read, and a method without source none either.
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

    // Returns false when the statement is not a rejection, which ends the
    // leading run. A rejection that is not understood still counts as one, so
    // the reader continues past it with its subjects marked Unknown.
    private static bool TryReadRejection(IOperation statement, Context context)
    {
        switch (Strip(statement))
        {
            case IConditionalOperation { WhenFalse: null } conditional when RejectsOnEntry(conditional.WhenTrue):
                foreach (var disjunct in Disjuncts(conditional.Condition))
                {
                    ReadDisjunct(disjunct, context);
                }

                return true;

            case IExpressionStatementOperation { Operation: IInvocationOperation invocation }
                when IsThrowIf(invocation):
                // A named paramName can run before the checked value and
                // change it, or invalidate the entry values of later guards.
                if (invocation.Arguments.Any(static argument => argument.Parameter?.Name == "paramName" &&
                    !argument.Value.ConstantValue.HasValue && Strip(argument.Value) is not IParameterReferenceOperation))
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
            case IExpressionStatementOperation { Operation: IInvocationOperation } when IsFastEndpointsThrow(Strip(statement)):
                // An unconditional throw ends the body, so nothing about any
                // parameter is established by a guard here.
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
            // A rejection on a value that is no tracked subject, such as a field, does
            // not restrict any subject's entry value.
            return;
        }

        if (mentioned.Length == 1 &&
            TryRead(disjunct, context, out var subject, out var atom) &&
            subject is not null &&
            SymbolEqualityComparer.Default.Equals(subject, mentioned[0]) &&
            TypeFits(subject, atom))
        {
            context.Accept(subject, atom.Accepted());
            return;
        }

        foreach (var mentionedSubject in mentioned)
        {
            context.Accept(mentionedSubject, DeclaredValidation.Opaque);
        }
    }

    private static void MarkLateRejections(IOperation statement, Context context)
    {
        if (ContainsRejection(statement, top: true))
        {
            MarkMentioned(statement, context);
        }
    }

    private static void MarkMentioned(IOperation operation, Context context)
    {
        foreach (var subject in SubjectsMentioned(operation, context))
        {
            context.Accept(subject, DeclaredValidation.Opaque);
        }
    }

    private static bool TypeFits(ISymbol subject, RejectionAtom atom)
    {
        return SubjectType(subject) is { } type && (atom.Kind is RejectionKind.Null or RejectionKind.NotNull
            ? type.IsReferenceType
            : IntegralDomain.TryGet(type, out _, out _));
    }

    private static ITypeSymbol? SubjectType(ISymbol subject)
    {
        return subject is IParameterSymbol parameter ? parameter.Type : (subject as IPropertySymbol)?.Type;
    }

    // The subject an operation reads: a tracked parameter, or a property of the request
    // parameter. A property read stops the walk, so the request itself is not a subject.
    private static ISymbol? SubjectOf(IOperation operation, Context context)
    {
        switch (Strip(operation))
        {
            case IParameterReferenceOperation reference when context.Tracks(reference.Parameter):
                return reference.Parameter;

            case IPropertyReferenceOperation { Instance: { } instance, Property: var property }
                when context.Request is not null &&
                    Strip(instance) is IParameterReferenceOperation owner &&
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

    // The FastEndpoints calls that record or raise a validation error on the endpoint.
    private static bool IsFastEndpointsThrow(IOperation operation)
    {
        return operation is IExpressionStatementOperation { Operation: IInvocationOperation invocation } &&
            IsFastEndpoints(invocation) &&
            invocation.TargetMethod.Name == "ThrowError";
    }

    private static bool IsFastEndpointsError(IInvocationOperation invocation)
    {
        return IsFastEndpoints(invocation) &&
            invocation.TargetMethod.Name is "ThrowError" or "AddError" or "ThrowIfAnyErrors";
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
        switch (name)
        {
            case "ThrowIfNull" or "ThrowIfNullOrEmpty" or "ThrowIfNullOrWhiteSpace":
                atom = new(RejectionKind.Null, 0);
                return true;
            case "ThrowIfNegative":
                return RejectionAtom.TryCanonical(BinaryOperatorKind.LessThan, 0, out atom);
            case "ThrowIfNegativeOrZero":
                return RejectionAtom.TryCanonical(BinaryOperatorKind.LessThanOrEqual, 0, out atom);
            case "ThrowIfZero":
                return RejectionAtom.TryCanonical(BinaryOperatorKind.Equals, 0, out atom);
        }

        if (bound is null || !TryConstant(bound.Value, out var constant))
        {
            return false;
        }

        var kind = name switch
        {
            "ThrowIfGreaterThan" => BinaryOperatorKind.GreaterThan,
            "ThrowIfGreaterThanOrEqual" => BinaryOperatorKind.GreaterThanOrEqual,
            "ThrowIfLessThan" => BinaryOperatorKind.LessThan,
            "ThrowIfLessThanOrEqual" => BinaryOperatorKind.LessThanOrEqual,
            "ThrowIfEqual" => BinaryOperatorKind.Equals,
            _ => BinaryOperatorKind.NotEquals
        };
        return RejectionAtom.TryCanonical(kind, constant, out atom);
    }

    // Reads one rejecting disjunct as a single canonical comparison on a subject.
    // Anything else, such as a conjunction, a call, or a member access on the subject,
    // is not a canonical rejection.
    private static bool TryRead(IOperation operation, Context context, out ISymbol? subject, out RejectionAtom atom)
    {
        subject = null;
        atom = default;
        switch (Strip(operation))
        {
            case IUnaryOperation { OperatorKind: UnaryOperatorKind.Not } negation:
                if (!TryRead(negation.Operand, context, out subject, out var inner))
                {
                    return false;
                }

                atom = inner.Negate();
                return true;

            case IIsPatternOperation { Pattern: IConstantPatternOperation constant } isNull
                when SubjectOf(isNull.Value, context) is { } nullSubject && IsNullLiteral(constant.Value):
                subject = nullSubject;
                atom = new(RejectionKind.Null, 0);
                return true;

            case IIsPatternOperation { Pattern: INegatedPatternOperation { Pattern: IConstantPatternOperation constant } } isNotNull
                when SubjectOf(isNotNull.Value, context) is { } notNullSubject && IsNullLiteral(constant.Value):
                subject = notNullSubject;
                atom = new(RejectionKind.NotNull, 0);
                return true;

            case IBinaryOperation comparison:
                return TryReadComparison(comparison, context, out subject, out atom);

            default:
                return false;
        }
    }

    private static bool TryReadComparison(IBinaryOperation comparison, Context context, out ISymbol? subject, out RejectionAtom atom)
    {
        subject = null;
        atom = default;
        if (comparison.OperatorMethod != null)
        {
            return false;
        }

        var left = Strip(comparison.LeftOperand);
        var right = Strip(comparison.RightOperand);
        IOperation other;
        bool subjectOnLeft;
        if (SubjectOf(left, context) is { } leftSubject)
        {
            subject = leftSubject;
            other = right;
            subjectOnLeft = true;
        }
        else if (SubjectOf(right, context) is { } rightSubject)
        {
            subject = rightSubject;
            other = left;
            subjectOnLeft = false;
        }
        else
        {
            return false;
        }

        if (IsNullLiteral(other))
        {
            atom = comparison.OperatorKind == BinaryOperatorKind.Equals ? new(RejectionKind.Null, 0)
                : comparison.OperatorKind == BinaryOperatorKind.NotEquals ? new(RejectionKind.NotNull, 0)
                : default;
            return atom.Kind is RejectionKind.Null or RejectionKind.NotNull;
        }

        if (!TryConstant(other, out var constant))
        {
            return false;
        }

        var kind = subjectOnLeft ? comparison.OperatorKind : Mirror(comparison.OperatorKind);
        return RejectionAtom.TryCanonical(kind, constant, out atom);
    }

    // "c < value" is "value > c" once the operands are swapped.
    private static BinaryOperatorKind Mirror(BinaryOperatorKind kind)
    {
        return kind switch
        {
            BinaryOperatorKind.LessThan => BinaryOperatorKind.GreaterThan,
            BinaryOperatorKind.LessThanOrEqual => BinaryOperatorKind.GreaterThanOrEqual,
            BinaryOperatorKind.GreaterThan => BinaryOperatorKind.LessThan,
            BinaryOperatorKind.GreaterThanOrEqual => BinaryOperatorKind.LessThanOrEqual,
            _ => kind
        };
    }

    // A rejection written as "a || b" rejects when either holds, so each
    // disjunct is a separate rejection.
    private static ImmutableArray<IOperation> Disjuncts(IOperation condition)
    {
        var builder = ImmutableArray.CreateBuilder<IOperation>();
        CollectDisjuncts(condition, builder);
        return builder.ToImmutable();
    }

    private static void CollectDisjuncts(IOperation condition, ImmutableArray<IOperation>.Builder builder)
    {
        var stripped = Strip(condition);
        if (stripped is IBinaryOperation { OperatorKind: BinaryOperatorKind.ConditionalOr or BinaryOperatorKind.Or } disjunction)
        {
            CollectDisjuncts(disjunction.LeftOperand, builder);
            CollectDisjuncts(disjunction.RightOperand, builder);
            return;
        }

        builder.Add(stripped);
    }

    // A branch that rejects on entry: a block of one such statement, a throw, a return
    // of a validation result, or a FastEndpoints ThrowError. A return of any other value
    // changes the result rather than rejecting the input, so it is not a rejection.
    private static bool RejectsOnEntry(IOperation branch)
    {
        switch (Strip(branch))
        {
            case IBlockOperation { Operations.Length: 1 } block:
                return RejectsOnEntry(block.Operations[0]);
            case IThrowOperation:
                return true;
            case IReturnOperation { ReturnedValue: { } value }:
                return IsValidationResult(value);
            case IExpressionStatementOperation { Operation: IInvocationOperation }:
                return IsFastEndpointsThrow(Strip(branch));
            default:
                return false;
        }
    }

    private static bool IsValidationResult(IOperation value)
    {
        return Strip(value) is IInvocationOperation invocation &&
            ValidationResultMethods.Contains(invocation.TargetMethod.Name) &&
            NamespaceNames.Of(invocation.TargetMethod.ContainingNamespace).StartsWith("Microsoft.AspNetCore", StringComparison.Ordinal);
    }

    // Whether a statement exits the body or raises an error anywhere inside it. The
    // statement that is the body's own result is not a rejection; an exit nested inside a
    // statement is, because it changes what the caller receives for some inputs.
    private static bool ContainsRejection(IOperation operation, bool top)
    {
        switch (Strip(operation))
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

    private static bool IsNullLiteral(IOperation operation)
    {
        return Strip(operation) is ILiteralOperation literal &&
            (literal.Type is null || literal.ConstantValue is { HasValue: true, Value: null });
    }

    private static bool TryConstant(IOperation operation, out long value)
    {
        var constant = Strip(operation).ConstantValue;
        value = 0;
        if (!constant.HasValue || constant.Value is null)
        {
            return false;
        }

        switch (constant.Value)
        {
            case sbyte or byte or short or ushort or int or uint or long:
                value = Convert.ToInt64(constant.Value, CultureInfo.InvariantCulture);
                return true;
            case ulong unsigned when unsigned <= long.MaxValue:
                value = (long)unsigned;
                return true;
            default:
                return false;
        }
    }

    private static IOperation Strip(IOperation operation)
    {
        return DeclaredValidationReader.Strip(operation);
    }
}
