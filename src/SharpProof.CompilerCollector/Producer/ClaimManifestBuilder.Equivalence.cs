namespace SharpProof.CompilerCollector;

internal sealed partial class ClaimManifestBuilder
{
    private ImmutableArray<ManifestCallableTarget> AttachEquivalenceClaims(
        ImmutableDictionary<IMethodSymbol, ManifestCallableTarget>.Builder targets)
    {
        if (!ContractsEnabled || _attributes.EquivalentTo is null)
        {
            return [.. targets.Values.OrderBy(static target => target.Entry.CallableId, StringComparer.Ordinal)];
        }

        var groups = new Dictionary<string, List<(IMethodSymbol Method, string CallableId, AttributeData Attribute)>>(StringComparer.Ordinal);
        foreach (var target in targets.Values.OrderBy(static item => item.Entry.CallableId, StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var seenIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var attribute in target.Method.GetAttributes())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!_attributes.IsEquivalentTo(attribute) ||
                    !EquivalenceGroupDiscovery.TryExtractEquivalenceId(attribute, out var id) ||
                    !seenIds.Add(id))
                {
                    continue;
                }

                if (!groups.TryGetValue(id, out var members))
                {
                    members = [];
                    groups.Add(id, members);
                }

                members.Add((target.Method, target.Entry.CallableId, attribute));
            }
        }

        if (groups.Count == 0)
        {
            return [.. targets.Values.OrderBy(static target => target.Entry.CallableId, StringComparer.Ordinal)];
        }

        var ranksByCallable = new Dictionary<string, ImmutableDictionary<string, int>.Builder>(StringComparer.Ordinal);
        foreach (var group in groups.OrderBy(static entry => entry.Key, StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (group.Value.Count < 2)
            {
                continue;
            }

            var orderedMembers = group.Value
                .OrderBy(static member => member.CallableId, StringComparer.Ordinal)
                .ToImmutableArray();
            var anchor = targets[orderedMembers[0].Method];
            var anchorName = anchor.Method.ContainingType.Name + "." + anchor.Method.Name;

            for (var index = 1; index < orderedMembers.Length; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var member = orderedMembers[index];
                var peer = targets[member.Method];
                var compatible = EquivalenceGroupDiscovery.ValidateSignatureCompatibility(
                    anchor.Method,
                    peer.Method,
                    out _);

                if (!ranksByCallable.TryGetValue(peer.Entry.CallableId, out var ranks))
                {
                    ranks = ImmutableDictionary.CreateBuilder<string, int>(StringComparer.Ordinal);
                    ranksByCallable.Add(peer.Entry.CallableId, ranks);
                }

                var fingerprint = "equivalence:" + group.Key + ":" + anchor.Entry.CallableId;
                var claimId = SemanticClaimIdentity.Create(
                    AssemblyName,
                    peer.Entry.CallableId,
                    fingerprint,
                    NextRank(ranks, fingerprint));

                var claimLocation = AttributeLocation(member.Attribute, peer.Method, Location.None);
                var claimEntry = new WorkerClaimManifestEntry
                {
                    ClaimId = claimId,
                    CallableId = peer.Entry.CallableId,
                    Ordinal = peer.Entry.ClaimIds.Length,
                    Kind = WorkerClaimKind.Equivalence,
                    Evidence = WorkerClaimEvidence.Attribute,
                    Location = ToSourceLocation(claimLocation),
                    Equivalence = new WorkerEquivalenceTarget
                    {
                        EquivalenceId = group.Key,
                        PeerCallableId = anchor.Entry.CallableId,
                        PeerName = anchorName,
                        PeerLocation = anchor.Entry.Location,
                        SignatureMismatch = !compatible
                    }
                };

                var updatedEntry = peer.Entry with
                {
                    ClaimIds = peer.Entry.ClaimIds.Add(claimId)
                };
                targets[member.Method] = peer with
                {
                    Entry = updatedEntry,
                    EquivalenceClaims = peer.EquivalenceClaims.Add(claimEntry)
                };
            }
        }

        return [.. targets.Values.OrderBy(static target => target.Entry.CallableId, StringComparer.Ordinal)];
    }
}
