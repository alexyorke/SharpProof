using System.Text.Json;
using SharpProof.CompilerArtifact;
using SharpProof.Worker.Protocol;

namespace SharpProof.Tool;

internal static class VerificationAudit
{
    internal static IReadOnlyList<VerificationChange> Compare(EvidenceSet baseline, EvidenceSet current, CancellationToken cancellation)
    {
        ArgumentNullException.ThrowIfNull(baseline);
        ArgumentNullException.ThrowIfNull(current);
        var changes = VerificationComparison.Compare(baseline.Response, current.Response).ToList();
        var original = baseline.Artifact.Compilation;
        var updated = current.Artifact.Compilation;
        var invalidateAll = baseline.Response.Summary.Versions != current.Response.Summary.Versions ||
            !Same(original.Options, updated.Options) || !Same(original.References, updated.References) ||
            !Same(original.ContractExports.IsDefault ? [] : original.ContractExports,
                updated.ContractExports.IsDefault ? [] : updated.ContractExports);
        var previous = baseline.Response.Manifest.Callables.ToDictionary(static entry => entry.CallableId, StringComparer.Ordinal);
        var results = current.Response.CallableResults.ToDictionary(static entry => entry.CallableId, StringComparer.Ordinal);
        var claims = current.Response.ClaimResults.ToDictionary(static entry => entry.ClaimId, StringComparer.Ordinal);
        var touched = ChangedRoots(baseline.Artifact.ReachableSource, current.Artifact.ReachableSource, cancellation);
        var covered = current.Artifact.ReachableSource?.Roots.Select(static root => root.CallableId).ToHashSet(StringComparer.Ordinal);
        foreach (var method in current.Response.Manifest.Callables)
        {
            cancellation.ThrowIfCancellationRequested();
            if (!invalidateAll && touched != null && covered?.Contains(method.CallableId) == true && !touched.Contains(method.CallableId) &&
                previous.TryGetValue(method.CallableId, out var old) && old.ClaimIds.SequenceEqual(method.ClaimIds) &&
                old.SelectedFeatures.SequenceEqual(method.SelectedFeatures) && Same(old.Assumptions, method.Assumptions))
            { continue; }
            var incomplete = !results.TryGetValue(method.CallableId, out var result) ||
                result.Coverage != WorkerCallableCoverage.Complete || method.ClaimIds.IsEmpty;
            foreach (var id in method.ClaimIds)
            {
                if (!claims.TryGetValue(id, out var claim) || claim.Outcome != WorkerClaimOutcome.Proven ||
                    claim.Vacuity != WorkerVacuityKind.None || claim.Assumptions.Any(static assumption => assumption.Used &&
                        assumption.Kind is WorkerAssumptionKind.UserAssume or WorkerAssumptionKind.TrustedBoundary))
                {
                    incomplete = true;
                    changes.Add(new("Audit requires a complete proof", id, true));
                }
            }
            changes.Add(new(incomplete ? "Changed method has incomplete evidence" : "Changed method verified",
                method.CallableId, incomplete));
        }
        return changes;
    }

    private static bool Same<T>(T left, T right)
    {
        return JsonSerializer.Serialize(left, WorkerProtocolJson.Options) == JsonSerializer.Serialize(right, WorkerProtocolJson.Options);
    }

    // Match source bodies by method identity, since their ordinal and start
    // offset change when unrelated lines move. Propagate changes through the
    // reverse call graph, including recursion. Missing evidence fails closed.
    internal static HashSet<string>? ChangedRoots(CompilerReachableSourceArtifact? baseline,
        CompilerReachableSourceArtifact? current, CancellationToken cancellation)
    {
        if (baseline is not { CollectionComplete: true } || current is not { CollectionComplete: true })
        { return null; }
        var before = baseline.Bodies.ToDictionary(static body => body.BodyId, StringComparer.Ordinal);
        var after = current.Bodies.ToDictionary(static body => body.BodyId, StringComparer.Ordinal);
        var byMethod = before.Values.ToLookup(static body => body.MethodIdentity, StringComparer.Ordinal);
        var callers = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var changed = new HashSet<string>(StringComparer.Ordinal);
        var pending = new Queue<string>();
        foreach (var body in current.Bodies)
        {
            cancellation.ThrowIfCancellationRequested();
            var candidates = byMethod[body.MethodIdentity];
            var match = candidates.Take(2).ToArray();
            if (match.Length != 1 || body.SourceSha256 is null || body.SourceSha256 != match[0].SourceSha256 ||
                !body.CallsComplete || !match[0].CallsComplete ||
                !body.Callees.Select(id => after[id].MethodIdentity).Order(StringComparer.Ordinal)
                    .SequenceEqual(match[0].Callees.Select(id => before[id].MethodIdentity).Order(StringComparer.Ordinal)))
            {
                changed.Add(body.BodyId);
                pending.Enqueue(body.BodyId);
            }
            foreach (var callee in body.Callees)
            {
                if (!callers.TryGetValue(callee, out var parents))
                { callers.Add(callee, parents = []); }
                parents.Add(body.BodyId);
            }
        }
        while (pending.TryDequeue(out var id))
        {
            cancellation.ThrowIfCancellationRequested();
            if (!callers.TryGetValue(id, out var parents))
            { continue; }
            foreach (var parent in parents)
            {
                if (changed.Add(parent))
                { pending.Enqueue(parent); }
            }
        }
        var roots = current.Roots.Where(root => changed.Contains(root.BodyId)).Select(static root => root.CallableId)
            .ToHashSet(StringComparer.Ordinal);
        if (current.Roots.Length == 0)
        { return null; }
        return roots;
    }
}
