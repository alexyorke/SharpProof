namespace SharpProof.Smt;

internal static class MethodEquivalenceEngine
{
    private const int MaximumReplaySteps = 10000;

    internal static async Task<MethodEquivalenceResult> VerifyAsync(
        MethodEquivalenceInput left,
        MethodEquivalenceInput right,
        IrSmtBackendOptions options,
        CancellationToken cancellationToken)
    {
        left = ArgumentNullGuard.NotNull(left, nameof(left));
        right = ArgumentNullGuard.NotNull(right, nameof(right));
        options = ArgumentNullGuard.NotNull(options, nameof(options));
        cancellationToken.ThrowIfCancellationRequested();

        if (!MethodEquivalenceProductBuilder.TryBuild(left, right, cancellationToken, out var plan, out var buildFailure))
        {
            return MethodEquivalenceResult.Unknown(buildFailure);
        }

        var product = plan!;
        var factory = product.Factory;
        var preconditionSite = factory.CreateOperation("eq:precondition");

        await using var session = new CallableSolverSession(factory, options);
        var kernel = new ProofKernel(session);

        if (product.Left.HasPrecondition || product.Right.HasPrecondition)
        {
            var samePrecondition = factory.Binary(
                IrBinaryOperator.Equal,
                product.Left.Precondition,
                product.Right.Precondition);
            var preconditionQuery = new VerificationQuery(
                factory,
                [],
                new Goal(factory, samePrecondition, ProofDiagnosticKind.Precondition, new SourceLocationId(0)),
                product.SharedInputs);

            var preOutcome = await kernel.VerifyAsync(preconditionQuery, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();

            if (preOutcome is UnknownOutcome preUnknown)
            {
                return MethodEquivalenceResult.Unknown(preUnknown.Reason, session.ConsumedResourceCount);
            }

            if (preOutcome is RefutedOutcome preRefuted)
            {
                return ValidatePreconditionMismatch(product, preRefuted.Model.Assignments, session.ConsumedResourceCount, cancellationToken);
            }
        }

        var assumptions = ImmutableArray.CreateBuilder<Assumption>(
            product.Left.Facts.Length + product.Right.Facts.Length + 2);
        assumptions.Add(new Assumption(factory, product.Left.Precondition, new LoweredJustification(preconditionSite)));
        assumptions.Add(new Assumption(factory, product.Right.Precondition, new LoweredJustification(preconditionSite)));
        assumptions.AddRange(product.Left.Facts);
        assumptions.AddRange(product.Right.Facts);
        var combinedAssumptions = assumptions.MoveToImmutable();

        var sameNormal = factory.Binary(
            IrBinaryOperator.Equal,
            product.Left.NormalCompletion,
            product.Right.NormalCompletion);
        var sameResult = BuildResultEquality(factory, product);
        var bothExceptional = factory.Binary(
            IrBinaryOperator.AndAlso,
            factory.Unary(IrUnaryOperator.Not, product.Left.NormalCompletion),
            factory.Unary(IrUnaryOperator.Not, product.Right.NormalCompletion));
        var sameException = factory.Binary(
            IrBinaryOperator.OrElse,
            factory.Unary(IrUnaryOperator.Not, bothExceptional),
            factory.Binary(IrBinaryOperator.Equal, product.Left.ExceptionKind, product.Right.ExceptionKind));

        var bothHaveAmbiguousExplicitThrows =
            product.Left.HasExplicitOrUnknownThrow && product.Right.HasExplicitOrUnknownThrow;

        var equivalenceGoal = bothHaveAmbiguousExplicitThrows
            ? factory.Binary(IrBinaryOperator.AndAlso, sameNormal, sameResult)
            : factory.Binary(
                IrBinaryOperator.AndAlso,
                sameNormal,
                factory.Binary(IrBinaryOperator.AndAlso, sameResult, sameException));

        var query = new VerificationQuery(
            factory,
            combinedAssumptions,
            new Goal(factory, equivalenceGoal, ProofDiagnosticKind.Postcondition, new SourceLocationId(1)),
            product.ModelVariables);

        var outcome = await kernel.VerifyAsync(query, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();

        switch (outcome)
        {
            case UnknownOutcome unknown:
                return MethodEquivalenceResult.Unknown(unknown.Reason, session.ConsumedResourceCount);

            case RefutedOutcome refuted:
                return ReplayAndConfirmDivergence(
                    left,
                    right,
                    product,
                    refuted.Model.Assignments,
                    session.ConsumedResourceCount,
                    cancellationToken);

            case ProvenOutcome:
                if (bothHaveAmbiguousExplicitThrows)
                {
                    var noAmbiguousThrow = factory.Unary(
                        IrUnaryOperator.Not,
                        factory.Binary(
                            IrBinaryOperator.AndAlso,
                            bothExceptional,
                            factory.Binary(
                                IrBinaryOperator.OrElse,
                                factory.Binary(
                                    IrBinaryOperator.OrElse,
                                    factory.Binary(IrBinaryOperator.Equal, product.Left.ExceptionKind, factory.Integer((int)IrExceptionKind.Explicit)),
                                    factory.Binary(IrBinaryOperator.Equal, product.Left.ExceptionKind, factory.Integer((int)IrExceptionKind.Unknown))),
                                factory.Binary(
                                    IrBinaryOperator.OrElse,
                                    factory.Binary(IrBinaryOperator.Equal, product.Right.ExceptionKind, factory.Integer((int)IrExceptionKind.Explicit)),
                                    factory.Binary(IrBinaryOperator.Equal, product.Right.ExceptionKind, factory.Integer((int)IrExceptionKind.Unknown))))));

                    var explicitCheck = new VerificationQuery(
                        factory,
                        combinedAssumptions,
                        new Goal(factory, noAmbiguousThrow, ProofDiagnosticKind.Postcondition, new SourceLocationId(2)),
                        product.SharedInputs)
                    {
                        RequireModel = false
                    };
                    var explicitOutcome = await kernel.VerifyAsync(explicitCheck, cancellationToken).ConfigureAwait(false);
                    cancellationToken.ThrowIfCancellationRequested();
                    if (explicitOutcome is not ProvenOutcome)
                    {
                        return MethodEquivalenceResult.Unknown(AbstentionReason.UnsupportedEncoding, session.ConsumedResourceCount);
                    }
                }

                return MethodEquivalenceResult.Equivalent(session.ConsumedResourceCount);

            default:
                return MethodEquivalenceResult.Unknown(AbstentionReason.MalformedBackendResult, session.ConsumedResourceCount);
        }
    }

    private static IrTerm BuildResultEquality(IrFactory factory, MethodEquivalenceProductPlan product)
    {
        if (product.ReturnType is not { } returnType ||
            product.Left.ReturnValue is null ||
            product.Right.ReturnValue is null)
        {
            return factory.Boolean(true);
        }

        var bothNormal = factory.Binary(
            IrBinaryOperator.AndAlso,
            product.Left.NormalCompletion,
            product.Right.NormalCompletion);
        var returnInfo = factory.GetTypeInfo(returnType);
        var equalValues = returnInfo.Kind == IrTypeKind.String
            ? factory.Binary(IrBinaryOperator.StringEquals, product.Left.ReturnValue, product.Right.ReturnValue)
            : factory.Binary(IrBinaryOperator.Equal, product.Left.ReturnValue, product.Right.ReturnValue);

        return factory.Binary(
            IrBinaryOperator.OrElse,
            factory.Unary(IrUnaryOperator.Not, bothNormal),
            equalValues);
    }

    private static MethodEquivalenceResult ValidatePreconditionMismatch(
        MethodEquivalenceProductPlan product,
        ImmutableDictionary<IrVarId, IrValue> assignments,
        long consumedRlimit,
        CancellationToken cancellationToken)
    {
        var interpreter = new IrInterpreter(product.Factory);
        var leftEval = interpreter.Evaluate(product.Left.Precondition, assignments, null, null, cancellationToken);
        var rightEval = interpreter.Evaluate(product.Right.Precondition, assignments, null, null, cancellationToken);
        if (leftEval.Status != IrEvaluationStatus.Value ||
            rightEval.Status != IrEvaluationStatus.Value ||
            leftEval.Value is not { Kind: IrValueKind.Boolean } leftBool ||
            rightEval.Value is not { Kind: IrValueKind.Boolean } rightBool ||
            leftBool.Boolean == rightBool.Boolean)
        {
            return MethodEquivalenceResult.Unknown(AbstentionReason.CounterexampleNotReplayable, consumedRlimit);
        }

        var inputs = ExtractIndexedInputs(product, assignments);
        if (inputs is null)
        {
            return MethodEquivalenceResult.Unknown(AbstentionReason.CounterexampleNotReplayable, consumedRlimit);
        }

        var leftOutcome = new MethodExecutionOutcome(
            leftBool.Boolean ? MethodExecutionOutcomeKind.PreconditionSatisfied : MethodExecutionOutcomeKind.PreconditionViolated);
        var rightOutcome = new MethodExecutionOutcome(
            rightBool.Boolean ? MethodExecutionOutcomeKind.PreconditionSatisfied : MethodExecutionOutcomeKind.PreconditionViolated);
        return MethodEquivalenceResult.NotEquivalent(inputs, leftOutcome, rightOutcome, isPreconditionMismatch: true, consumedRlimit);
    }

    private static MethodEquivalenceResult ReplayAndConfirmDivergence(
        MethodEquivalenceInput left,
        MethodEquivalenceInput right,
        MethodEquivalenceProductPlan product,
        ImmutableDictionary<IrVarId, IrValue> assignments,
        long consumedRlimit,
        CancellationToken cancellationToken)
    {
        var indexedInputs = ExtractIndexedInputs(product, assignments);
        if (indexedInputs is null)
        {
            return MethodEquivalenceResult.Unknown(AbstentionReason.CounterexampleNotReplayable, consumedRlimit);
        }

        if (!TryReplaySide(left, indexedInputs, cancellationToken, out var leftOutcome) ||
            !TryReplaySide(right, indexedInputs, cancellationToken, out var rightOutcome))
        {
            return MethodEquivalenceResult.Unknown(AbstentionReason.CounterexampleNotReplayable, consumedRlimit);
        }

        if (!OutcomesDiverge(leftOutcome!, rightOutcome!))
        {
            return MethodEquivalenceResult.Unknown(AbstentionReason.CounterexampleReplayFailed, consumedRlimit);
        }

        return MethodEquivalenceResult.NotEquivalent(
            indexedInputs,
            leftOutcome!,
            rightOutcome!,
            isPreconditionMismatch: false,
            consumedRlimit);
    }

    private static ImmutableDictionary<int, IrValue>? ExtractIndexedInputs(
        MethodEquivalenceProductPlan product,
        ImmutableDictionary<IrVarId, IrValue> assignments)
    {
        var builder = ImmutableDictionary.CreateBuilder<int, IrValue>();
        for (var index = 0; index < product.SharedInputs.Length; index++)
        {
            if (!assignments.TryGetValue(product.SharedInputs[index], out var value))
            {
                return null;
            }

            builder.Add(index, value);
        }

        return builder.ToImmutable();
    }

    private static bool TryReplaySide(
        MethodEquivalenceInput side,
        ImmutableDictionary<int, IrValue> productInputs,
        CancellationToken cancellationToken,
        out MethodExecutionOutcome? outcome)
    {
        outcome = null;
        var initial = ImmutableDictionary.CreateBuilder<IrVarId, IrValue>();
        for (var index = 0; index < side.Parameters.Length; index++)
        {
            var parameter = side.Parameters[index];
            var targetType = side.Factory.GetVariableInfo(parameter.Entry).Type;
            if (!TryConvertValue(side.Factory, targetType, productInputs[index], out var converted))
            {
                return false;
            }

            initial[parameter.Entry] = converted!;
            initial[parameter.Current] = converted!;
        }

        var initialValues = initial.ToImmutable();
        var options = new IrProgramReplayOptions(request =>
            request.Origin == IrHavocOrigin.Input && initialValues.TryGetValue(request.Variable, out var value)
                ? value
                : null)
        {
            SnapshotVariables = [.. side.Parameters.Select(static p => p.Old)]
        };

        var execution = new IrProgramInterpreter(side.Factory).Execute(
            side.Program,
            initialValues,
            MaximumReplaySteps,
            options,
            cancellationToken);

        if (execution.ConsumedApproximation)
        {
            return false;
        }

        if (execution.Status == IrProgramExecutionStatus.Returned)
        {
            outcome = new MethodExecutionOutcome(MethodExecutionOutcomeKind.Normal, execution.ReturnValue);
            return true;
        }

        if (execution.Status == IrProgramExecutionStatus.Exception && execution.Exception is { } exception)
        {
            outcome = new MethodExecutionOutcome(MethodExecutionOutcomeKind.Exception, ExceptionKind: exception.Kind);
            return true;
        }

        return false;
    }

    private static bool TryConvertValue(
        IrFactory targetFactory,
        IrTypeId targetType,
        IrValue sourceValue,
        out IrValue? converted)
    {
        converted = null;
        switch (sourceValue.Kind)
        {
            case IrValueKind.Boolean:
                converted = targetFactory.CreateBooleanValue(sourceValue.Boolean);
                return true;

            case IrValueKind.Integer:
                converted = targetFactory.CreateIntegerValueFromBits(targetType, sourceValue.IntegerBits);
                return true;

            case IrValueKind.String:
                converted = targetFactory.CreateStringValue(sourceValue.String);
                return true;

            case IrValueKind.Null:
                converted = targetFactory.CreateNullValue(targetType);
                return true;

            case IrValueKind.Sequence:
                var targetInfo = targetFactory.GetTypeInfo(targetType);
                if (targetInfo.ElementType is not { } elementType)
                {
                    return false;
                }

                var elements = ImmutableArray.CreateBuilder<IrValue>(sourceValue.Elements.Length);
                foreach (var element in sourceValue.Elements)
                {
                    if (!TryConvertValue(targetFactory, elementType, element, out var mappedElement))
                    {
                        return false;
                    }
                    elements.Add(mappedElement!);
                }

                converted = targetFactory.CreateSequenceValue(targetType, elements.MoveToImmutable());
                return true;

            default:
                return false;
        }
    }

    private static bool OutcomesDiverge(MethodExecutionOutcome left, MethodExecutionOutcome right)
    {
        if (left.Kind != right.Kind)
        {
            return true;
        }

        if (left.Kind == MethodExecutionOutcomeKind.Normal)
        {
            if (left.ReturnValue is null && right.ReturnValue is null)
            {
                return false;
            }

            if (left.ReturnValue is null || right.ReturnValue is null)
            {
                return true;
            }

            return !ValuesEqual(left.ReturnValue, right.ReturnValue);
        }

        if (left.Kind == MethodExecutionOutcomeKind.Exception)
        {
            if (left.ExceptionKind is IrExceptionKind.Explicit or IrExceptionKind.Unknown &&
                right.ExceptionKind is IrExceptionKind.Explicit or IrExceptionKind.Unknown)
            {
                return false;
            }

            return left.ExceptionKind != right.ExceptionKind;
        }

        return false;
    }

    private static bool ValuesEqual(IrValue left, IrValue right)
    {
        if (left.Kind != right.Kind)
        {
            return false;
        }

        return left.Kind switch
        {
            IrValueKind.Boolean => left.Boolean == right.Boolean,
            IrValueKind.Integer => left.IntegerBits == right.IntegerBits && left.IntegerWidth == right.IntegerWidth,
            IrValueKind.String => string.Equals(left.String, right.String, StringComparison.Ordinal),
            IrValueKind.Null => true,
            IrValueKind.Sequence => left.Elements.Length == right.Elements.Length &&
                left.Elements.Zip(right.Elements, ValuesEqual).All(static same => same),
            _ => false
        };
    }
}
