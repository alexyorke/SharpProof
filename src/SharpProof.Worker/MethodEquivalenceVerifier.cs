using SharpProof.Host;

namespace SharpProof.Worker;

internal static class MethodEquivalenceVerifier
{
    internal static async Task VerifyClaimsAsync(
        CompilerCallablePreparation target,
        ImmutableArray<WorkerClaimManifestEntry> equivalenceClaims,
        ImmutableDictionary<string, CompilerCallablePreparation> targetsById,
        WorkerBudgets budgets,
        MethodResourceBudget resourceBudget,
        Action<WorkerClaimResult> publish,
        CancellationToken cancellationToken)
    {
        ArgumentNullGuard.NotNull(target, nameof(target));
        ArgumentNullGuard.NotNull(targetsById, nameof(targetsById));
        ArgumentNullGuard.NotNull(budgets, nameof(budgets));
        ArgumentNullGuard.NotNull(resourceBudget, nameof(resourceBudget));
        ArgumentNullGuard.NotNull(publish, nameof(publish));
        cancellationToken.ThrowIfCancellationRequested();

        if (equivalenceClaims.IsDefaultOrEmpty)
        {
            return;
        }

        var z3Installed = false;
        foreach (var claim in equivalenceClaims)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (claim.Equivalence is not { } equivalence)
            {
                publish(Unknown(target, claim.ClaimId, WorkerClaimReason.UnsupportedContract));
                continue;
            }

            if (equivalence.SignatureMismatch)
            {
                publish(Unknown(target, claim.ClaimId, WorkerClaimReason.UnsupportedContract));
                continue;
            }

            if (!targetsById.TryGetValue(equivalence.PeerCallableId, out var peerTarget))
            {
                publish(Unknown(target, claim.ClaimId, WorkerClaimReason.UnsupportedContract));
                continue;
            }

            if (peerTarget.Total is not { } leftTotal ||
                target.Total is not { } rightTotal ||
                leftTotal.IsBodyAbstraction ||
                rightTotal.IsBodyAbstraction ||
                !leftTotal.EffectsCompleteAtEntry ||
                !rightTotal.EffectsCompleteAtEntry)
            {
                publish(Unknown(target, claim.ClaimId, WorkerClaimReason.UnsupportedBody));
                continue;
            }

            if (!resourceBudget.TryStartQuery())
            {
                publish(Unknown(target, claim.ClaimId, WorkerClaimReason.ResourceLimit));
                continue;
            }

            if (!z3Installed)
            {
                await ContainerNativeLibrary.InstallZ3ResolverRequiredAsync(
                    typeof(Microsoft.Z3.Context).Assembly,
                    cancellationToken).ConfigureAwait(false);
                z3Installed = true;
            }

            var leftInput = CreateInput(leftTotal);
            var rightInput = CreateInput(rightTotal);
            var consumed = 0L;
            using var tracking = resourceBudget.TrackConsumption(() => Volatile.Read(ref consumed));

            var result = await MethodEquivalenceEngine.VerifyAsync(
                leftInput,
                rightInput,
                new IrSmtBackendOptions(budgets.QueryRlimit),
                cancellationToken).ConfigureAwait(false);
            Volatile.Write(ref consumed, result.ConsumedRlimit);

            if (resourceBudget.IsExceeded && result.Verdict != MethodEquivalenceVerdict.Equivalent)
            {
                publish(Unknown(target, claim.ClaimId, WorkerClaimReason.ResourceLimit));
                continue;
            }

            publish(ProjectResult(target, peerTarget, claim, equivalence, result));
        }
    }

    private static MethodEquivalenceInput CreateInput(CompilerTotalCallablePreparation total)
    {
        return new MethodEquivalenceInput(
            total.Program,
            [.. total.Parameters.Select(static parameter =>
                new MethodEquivalenceParameter(parameter.Entry, parameter.Current, parameter.Old))],
            total.Result,
            [.. total.Clauses
                .Where(static clause => clause.Kind == CompilerContractKind.Requires)
                .Select(static clause => new MethodEquivalenceClause(clause.Value, clause.Safe))],
            total.HasReceiver,
            total.IsBodyAbstraction);
    }

    private static WorkerClaimResult ProjectResult(
        CompilerCallablePreparation target,
        CompilerCallablePreparation peerTarget,
        WorkerClaimManifestEntry claim,
        WorkerEquivalenceTarget equivalence,
        MethodEquivalenceResult result)
    {
        switch (result.Verdict)
        {
            case MethodEquivalenceVerdict.Equivalent:
                return CallableClaimResultAssembler.Create(
                    target,
                    claim.ClaimId,
                    WorkerClaimOutcome.Proven,
                    WorkerClaimReason.None,
                    WorkerEffectEvidenceCertainty.Unspecified) with
                {
                    Diagnostic = null
                };

            case MethodEquivalenceVerdict.NotEquivalent:
                return ProjectRefuted(target, peerTarget, claim, equivalence, result);

            default:
                var reason = result.UnknownReason is { } abstention
                    ? WorkerProjections.MapAbstention(abstention)
                    : WorkerClaimReason.UnsupportedBody;
                return Unknown(target, claim.ClaimId, reason);
        }
    }

    private static WorkerClaimResult ProjectRefuted(
        CompilerCallablePreparation target,
        CompilerCallablePreparation peerTarget,
        WorkerClaimManifestEntry claim,
        WorkerEquivalenceTarget equivalence,
        MethodEquivalenceResult result)
    {
        var rightTotal = target.Total!;
        var parameterNames = target.Presentation?.ParameterNames ?? [];
        var modelBuilder = ImmutableArray.CreateBuilder<WorkerModelValue>(result.Inputs.Count);
        var inputParts = new List<string>(result.Inputs.Count);

        for (var index = 0; index < rightTotal.Parameters.Length; index++)
        {
            if (!result.Inputs.TryGetValue(index, out var value))
            {
                return Unknown(target, claim.ClaimId, WorkerClaimReason.MalformedBackendResult);
            }

            var formatted = WorkerProjections.FormatTotalValue(value);
            var isReceiver = rightTotal.HasReceiver && index == rightTotal.Parameters.Length - 1;
            var variableKey = CallableClaimResultAssembler.VariableDisplayName(rightTotal.HasReceiver, index, rightTotal.Parameters.Length);
            var modelValue = new WorkerModelValue
            {
                Variable = variableKey,
                Kind = formatted.Kind,
                Value = formatted.Value
            };
            modelBuilder.Add(modelValue);

            var displayName = isReceiver
                ? CallableClaimResultAssembler.ReceiverVariableName
                : index < parameterNames.Length && !string.IsNullOrWhiteSpace(parameterNames[index])
                    ? parameterNames[index]
                    : "arg" + index.ToString(CultureInfo.InvariantCulture);
            inputParts.Add(displayName + " = " + WorkerModelValueFormatter.Format(modelValue));
        }

        var leftName = !string.IsNullOrWhiteSpace(equivalence.PeerName)
            ? equivalence.PeerName
            : peerTarget.Presentation is { Name.Length: > 0 } peerPresentation
                ? peerPresentation.Name
                : peerTarget.Entry.CallableId;
        var rightName = target.Presentation is { Name.Length: > 0 } targetPresentation
            ? targetPresentation.Name
            : target.Entry.CallableId;

        var leftOutcomeText = FormatOutcome(result.LeftOutcome!);
        var rightOutcomeText = FormatOutcome(result.RightOutcome!);
        var inputsSummary = inputParts.Count == 0 ? "(none)" : string.Join(", ", inputParts);
        var counterexample = "Inputs: " + inputsSummary + "; " +
            leftName + " => " + leftOutcomeText + ", " +
            rightName + " => " + rightOutcomeText;

        var sortedModel = modelBuilder
            .ToImmutable()
            .OrderBy(static item => item.Variable, StringComparer.Ordinal)
            .ToImmutableArray();

        return CallableClaimResultAssembler.Create(
            target,
            claim.ClaimId,
            WorkerClaimOutcome.Refuted,
            WorkerClaimReason.None,
            WorkerEffectEvidenceCertainty.Unspecified) with
        {
            Diagnostic = null,
            Model = sortedModel,
            EquivalenceWitness = new WorkerEquivalenceWitness
            {
                EquivalenceId = equivalence.EquivalenceId,
                LeftCallable = leftName,
                RightCallable = rightName,
                LeftOutcome = leftOutcomeText,
                RightOutcome = rightOutcomeText,
                Counterexample = counterexample
            }
        };
    }

    private static string FormatOutcome(MethodExecutionOutcome outcome)
    {
        return outcome.Kind switch
        {
            MethodExecutionOutcomeKind.Normal => outcome.ReturnValue is { } value
                ? FormatIrValue(value)
                : "void",
            MethodExecutionOutcomeKind.Exception => "throws " + FormatExceptionKind(outcome.ExceptionKind),
            MethodExecutionOutcomeKind.PreconditionSatisfied => "precondition satisfied",
            MethodExecutionOutcomeKind.PreconditionViolated => "precondition violated",
            _ => "unknown"
        };
    }

    private static string FormatIrValue(IrValue value)
    {
        var formatted = WorkerProjections.FormatTotalValue(value);
        return WorkerModelValueFormatter.Format(new WorkerModelValue
        {
            Variable = "result",
            Kind = formatted.Kind,
            Value = formatted.Value
        });
    }

    private static string FormatExceptionKind(IrExceptionKind? kind)
    {
        return kind switch
        {
            IrExceptionKind.DivideByZero => nameof(DivideByZeroException),
            IrExceptionKind.Overflow => nameof(OverflowException),
            IrExceptionKind.NullReference => nameof(NullReferenceException),
            IrExceptionKind.IndexOutOfRange => nameof(IndexOutOfRangeException),
            IrExceptionKind.ArgumentOutOfRange => nameof(ArgumentOutOfRangeException),
            IrExceptionKind.InvalidCast => nameof(InvalidCastException),
            IrExceptionKind.Argument => nameof(ArgumentException),
            _ => nameof(Exception)
        };
    }

    private static WorkerClaimResult Unknown(
        CompilerCallablePreparation target,
        string claimId,
        WorkerClaimReason reason)
    {
        return CallableClaimResultAssembler.Create(
            target,
            claimId,
            WorkerClaimOutcome.Unknown,
            reason,
            WorkerEffectEvidenceCertainty.Unspecified);
    }
}
