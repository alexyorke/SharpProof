using System.Collections.Immutable;
using System.Globalization;
using SharpProof.Worker.Protocol;

namespace SharpProof.Tool;

internal sealed record ExplainFilter(
    string? ClaimId = null,
    ImmutableHashSet<WorkerClaimOutcome>? Outcomes = null,
    string? MethodFilter = null)
{
    internal bool HasFilter => ClaimId != null || Outcomes != null || !string.IsNullOrWhiteSpace(MethodFilter);

    internal bool Matches(WorkerClaimManifestEntry claim, WorkerClaimResult result)
    {
        ArgumentNullException.ThrowIfNull(claim);
        ArgumentNullException.ThrowIfNull(result);
        if (ClaimId != null && result.ClaimId != ClaimId)
        {
            return false;
        }
        if (Outcomes != null && !Outcomes.Contains(result.Outcome))
        {
            return false;
        }
        if (string.IsNullOrWhiteSpace(MethodFilter) ||
            result.Presentation?.Name.Contains(MethodFilter, StringComparison.OrdinalIgnoreCase) == true ||
            claim.CallableId.Equals(MethodFilter, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // Only documentation IDs contain a qualified method name. Its signature
        // starts at the parameter list or, for parameterless methods, the return type.
        if (!claim.CallableId.StartsWith("M:", StringComparison.Ordinal))
        {
            return false;
        }
        var name = claim.CallableId.AsSpan(2);
        var signature = name.IndexOfAny('(', '~');
        return (signature < 0 ? name : name[..signature]).Contains(MethodFilter, StringComparison.OrdinalIgnoreCase);
    }

    internal static ImmutableHashSet<WorkerClaimOutcome> ParseOutcomes(string? outcomeOption, bool onlyFailures)
    {
        if (onlyFailures && outcomeOption != null)
        {
            throw new ArgumentException("Cannot combine --only-failures with --outcome.");
        }
        if (onlyFailures)
        {
            return [WorkerClaimOutcome.Refuted, WorkerClaimOutcome.Unknown];
        }
        if (outcomeOption == null)
        {
            return [];
        }
        var builder = ImmutableHashSet.CreateBuilder<WorkerClaimOutcome>();
        foreach (var raw in outcomeOption.Split(',', StringSplitOptions.TrimEntries))
        {
            if (!Enum.TryParse<WorkerClaimOutcome>(raw, ignoreCase: true, out var parsed) ||
                parsed is not (WorkerClaimOutcome.Proven or WorkerClaimOutcome.Refuted or WorkerClaimOutcome.Unknown) ||
                !raw.Equals(parsed.ToString(), StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException("Option --outcome must be a comma-separated list of proven, refuted, or unknown.");
            }
            builder.Add(parsed);
        }
        return builder.ToImmutable();
    }
}

internal static class VerificationReport
{
    internal static string Summary(WorkerVerifyResponse response)
    {
        ArgumentNullException.ThrowIfNull(response);

        return string.Format(CultureInfo.InvariantCulture, "SharpProof: {0} selected callables, {1} claims: {2} Proven, {3} Refuted, {4} Unknown; {5} incomplete callables, {6} vacuous claims, {7} declared user/trust assumptions. Run: {8} ({11}); cache: {9}; {10} ms. Unselected methods are not proved. Unchecked calls to methods with preconditions: {12}.", response.Manifest.Callables.Length, response.Manifest.Claims.Length, response.ClaimResults.Count(static claim =>
        {
            global::SharpProof.Internal.InputValidation.Require(claim, nameof(claim));
            return claim.Outcome == WorkerClaimOutcome.Proven;
        }), response.ClaimResults.Count(static claim =>
        {
            global::SharpProof.Internal.InputValidation.Require(claim, nameof(claim));
            return claim.Outcome == WorkerClaimOutcome.Refuted;
        }), response.ClaimResults.Count(static claim =>
        {
            global::SharpProof.Internal.InputValidation.Require(claim, nameof(claim));
            return claim.Outcome == WorkerClaimOutcome.Unknown;
        }), response.CallableResults.Count(static callable =>
        {
            global::SharpProof.Internal.InputValidation.Require(callable, nameof(callable));
            return callable.Coverage == WorkerCallableCoverage.Incomplete;
        }), response.ClaimResults.Count(static claim =>
        {
            global::SharpProof.Internal.InputValidation.Require(claim, nameof(claim));
            return claim.Vacuity != WorkerVacuityKind.None;
        }), response.CallableResults.SelectMany(static callable =>
        {
            global::SharpProof.Internal.InputValidation.Require(callable, nameof(callable));
            return callable.Assumptions;
        }).Where(static assumption =>
        {
            global::SharpProof.Internal.InputValidation.Require(assumption, nameof(assumption));
            return assumption.Kind is WorkerAssumptionKind.UserAssume or WorkerAssumptionKind.TrustedBoundary;
        }).Select(static assumption =>
        {
            global::SharpProof.Internal.InputValidation.Require(assumption, nameof(assumption));
            return (assumption.Kind, assumption.Id);
        }).Distinct().Count(), response.RunStatus, response.Summary.CacheStatus, response.Summary.ElapsedMilliseconds, response.FailureReason, WorkerCallPreconditionCoverage.UncheckedCallSites(response));
    }

    internal static void Write(TextWriter writer, WorkerVerifyResponse response, string? claimId = null)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(response);
        Write(writer, response, new ExplainFilter(ClaimId: claimId));
    }

    internal static void Write(TextWriter writer, WorkerVerifyResponse response, ExplainFilter filter)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(response);
        ArgumentNullException.ThrowIfNull(filter);

        var claims = response.Manifest.Claims.ToDictionary(static claim =>
        {
            global::SharpProof.Internal.InputValidation.Require(claim, nameof(claim));
            return claim.ClaimId;
        }, StringComparer.Ordinal);
        if (filter.ClaimId != null && !claims.ContainsKey(filter.ClaimId))
        {
            throw new ArgumentException("The requested claim is absent from this result.", nameof(filter));
        }

        writer.WriteLine(Summary(response));
        var matched = response.ClaimResults.Where(result =>
        {
            global::SharpProof.Internal.InputValidation.Require(result, nameof(result));
            return filter.Matches(claims[result.ClaimId], result);
        }).ToArray();
        if (filter.Outcomes != null || !string.IsNullOrWhiteSpace(filter.MethodFilter))
        {
            writer.WriteLine(string.Format(CultureInfo.InvariantCulture, "Filter: showing {0} of {1} claims.", matched.Length, response.ClaimResults.Length));
        }
        var matchedCallables = matched.Select(result =>
        {
            global::SharpProof.Internal.InputValidation.Require(result, nameof(result));
            return claims[result.ClaimId].CallableId;
        }).ToHashSet(StringComparer.Ordinal);
        foreach (var result in matched)
        {
            var claim = claims[result.ClaimId];
            var displayName = claim.CallableId.StartsWith("M:", StringComparison.Ordinal) ? claim.CallableId[2..].Replace("~", " -> ", StringComparison.Ordinal) : claim.CallableId;
            if (result.Presentation is { } presentation)
            {
                displayName = presentation.Name + "(" + string.Join(", ", presentation.ParameterNames) + ")";
            }
            writer.WriteLine($"{claim.Location.Path}({claim.Location.Line},{claim.Location.Column}): {result.Outcome} {displayName} [{claim.Kind}] {claim.ClaimId}");
            if (result.Outcome == WorkerClaimOutcome.Unknown)
            {
                var explanation = ReasonCatalog.Explain(result.Reason);
                writer.WriteLine($"  {explanation.Category}: {explanation.Description} ({result.Reason})");
                writer.WriteLine("  Next: " + explanation.NextAction);
                writer.WriteLine("  Help: " + ReasonExplanation.Documentation);
                if (result.Diagnostic is { } diagnostic)
                {
                    writer.WriteLine($"  Origin: {diagnostic.Stage}/{diagnostic.Code} at {diagnostic.Location.Path}({diagnostic.Location.Line},{diagnostic.Location.Column})");
                }
            }

            foreach (var value in result.Model)
            {
                var label = result.Outcome == WorkerClaimOutcome.Refuted ? "Counterexample" : "Candidate model";
                writer.WriteLine($"  {label} {VariableName(result, value.Variable)}: {FormatModelValue(value)} ({value.Kind})");
            }
            if (claim.CallPrecondition is { } call)
            {
                writer.WriteLine($"  Call to {WorkerCallPreconditionTarget.StableCallee(call.Callee)}, clause {call.ClauseOrdinal} {call.DescribeClause(static location => $"{location.Path}({location.Line},{location.Column})")}");
            }
            if (claim.Kind == WorkerClaimKind.Effect)
            {
                writer.WriteLine("  Effect evidence: " + result.EffectCertainty);
                if (result.EffectWitness is { } witness)
                {
                    writer.WriteLine($"  Violation witness {witness.Kind}: {witness.Detail} at {witness.Location.Path}({witness.Location.Line},{witness.Location.Column})");
                }
            }
            foreach (var assumption in result.Assumptions)
            {
                global::SharpProof.Internal.InputValidation.Require(assumption, nameof(assumption));
                writer.WriteLine($"  Assumption {assumption.Kind}: {assumption.Id} ({(assumption.Used ? "used" : "declared")})");
            }

            if (result.Vacuity != WorkerVacuityKind.None)
            {
                writer.WriteLine("  Review vacuity: " + result.Vacuity);
            }
        }

        var callables = response.Manifest.Callables.ToDictionary(static callable =>
        {
            global::SharpProof.Internal.InputValidation.Require(callable, nameof(callable));
            return callable.CallableId;
        }, StringComparer.Ordinal);
        foreach (var result in response.CallableResults)
        {
            global::SharpProof.Internal.InputValidation.Require(result, nameof(result));
            if (result.Coverage != WorkerCallableCoverage.Incomplete ||
                (filter.HasFilter && !matchedCallables.Contains(result.CallableId)))
            {
                continue;
            }
            var callable = callables[result.CallableId];
            var explanation = ReasonCatalog.Explain(result.Reason);
            writer.WriteLine($"{callable.Location.Path}({callable.Location.Line},{callable.Location.Column}): Incomplete {result.CallableId} ({result.Reason})");
            writer.WriteLine("  " + explanation.Description);
            writer.WriteLine("  Next: " + explanation.NextAction);
            writer.WriteLine("  Help: " + ReasonExplanation.Documentation);
        }

        foreach (var error in response.Errors)
        {
            writer.WriteLine($"Run error {error.Code}: {error.Message}");
        }
    }

    internal static string VariableName(WorkerClaimResult result, string variable)
    {
        ArgumentNullException.ThrowIfNull(result);
        ArgumentNullException.ThrowIfNull(variable);
        const string prefix = "parameter:";
        if (result.Presentation is { } presentation && variable.StartsWith(prefix, StringComparison.Ordinal) &&
            int.TryParse(variable.AsSpan(prefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var ordinal) &&
            ordinal < presentation.ParameterNames.Length)
        {
            return presentation.ParameterNames[ordinal];
        }
        return variable;
    }

    internal static string FormatModelValue(WorkerModelValue modelValue)
    {
        ArgumentNullException.ThrowIfNull(modelValue);
        return WorkerModelValueFormatter.Format(modelValue);
    }
}
