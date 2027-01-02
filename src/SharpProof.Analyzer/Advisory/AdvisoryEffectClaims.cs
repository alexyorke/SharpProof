namespace SharpProof.Analyzer;

internal static class AdvisoryEffectClaims
{
    internal static (AdvisoryEffectSite Site, string Detail)? FindViolation(EffectEvaluationContractKind kind,
        EffectClaimConstraint constraint, ImmutableArray<AdvisoryEffectSite> sites, Compilation compilation)
    {

        RepositoryParameterGuard.ThrowIfInvalid(sites.IsDefault, nameof(sites));
        ArgumentNullGuard.NotNull(constraint, nameof(constraint));
        ArgumentNullGuard.NotNull(compilation, nameof(compilation));
        (AdvisoryEffectSite Site, string Detail)? firstRead = null;
        foreach (var site in sites)
        {
            if (Violation(kind, constraint, site, compilation) is { } detail)
            {
                if (firstRead is not { } read)
                {
                    if (kind != EffectEvaluationContractKind.EffectContract || site.Kind != AdvisoryEffectSiteKind.Read)
                    { return (site, detail); }
                    firstRead = (site, detail);
                }
                else if (site.Kind != AdvisoryEffectSiteKind.Read && site.Location.Equals(read.Site.Location))
                { return (site, detail); }
            }
        }
        return firstRead;
    }

    private static string? Violation(EffectEvaluationContractKind kind, EffectClaimConstraint constraint,
        AdvisoryEffectSite site, Compilation compilation)
    {
        switch (kind)
        {
            case EffectEvaluationContractKind.ResourceUpperBound:
                return null;
            case EffectEvaluationContractKind.ZeroAllocations:
                return site.Kind is AdvisoryEffectSiteKind.Allocation or AdvisoryEffectSiteKind.Lock or AdvisoryEffectSiteKind.Throw ||
                    site.Kind == AdvisoryEffectSiteKind.Call && (site.Effects & IrOpaqueCallEffects.Allocates) != 0
                    ? "may allocate" : null;
            case EffectEvaluationContractKind.EnforcePure:
                return site.Kind == AdvisoryEffectSiteKind.Write && site.Region != IrWriteRegion.Local ||
                    site.Kind == AdvisoryEffectSiteKind.Lock || site.Kind == AdvisoryEffectSiteKind.Read && site.Static ||
                    site.Kind == AdvisoryEffectSiteKind.Call && IrOpaqueCallSite.IsObservablyImpure(site.Effects)
                    ? "may not be observably pure" : null;
            case EffectEvaluationContractKind.AllowedCapabilities:
                var used = Capabilities(site) & ~constraint.Capabilities;
                return used != EffectContractCapabilityKind.None ? "may use capabilities: " + used : null;
            case EffectEvaluationContractKind.DoesNotThrow:
                return site.Escapes ? "may throw " + ThrownName(site) : null;
            case EffectEvaluationContractKind.AllowedExceptions:
                return site.Escapes && !Allowed(site, constraint.ExceptionTypes, compilation) ? "may throw " + ThrownName(site) : null;
            default:
                var effects = Effects(site) & ~constraint.Effects;
                if (site.Escapes && !Allowed(site, constraint.ExceptionTypes, compilation))
                { effects |= EffectContractKind.Throws; }
                var capabilities = Capabilities(site) & ~constraint.Capabilities;
                return effects != EffectContractKind.None || capabilities != EffectContractCapabilityKind.None
                    ? "may have undeclared effects: " + string.Join(", ", ImmutableArray.Create(effects.ToString(), capabilities.ToString())
                        .Where(name => name != "None"))
                    : null;
        }
    }

    private static EffectContractKind Effects(AdvisoryEffectSite site)
    {
        return site.Kind switch
        {
            AdvisoryEffectSiteKind.Allocation => EffectContractKind.Allocates,
            AdvisoryEffectSiteKind.Lock => EffectContractKind.Synchronizes,
            AdvisoryEffectSiteKind.Read => (EffectContractKind)IrOpaqueCallSite.AnyStateReadsMask,
            AdvisoryEffectSiteKind.Throw => EffectContractKind.Allocates |
                (site.Escapes ? EffectContractKind.Throws : EffectContractKind.None),
            AdvisoryEffectSiteKind.Write => site.Region switch
            {
                IrWriteRegion.Local => EffectContractKind.None,
                IrWriteRegion.Parameter => EffectContractKind.WritesArgumentState,
                IrWriteRegion.Static => EffectContractKind.WritesStaticState,
                _ => (EffectContractKind)IrOpaqueCallSite.AnyStateWritesMask
            },
            _ => (EffectContractKind)IrOpaqueCallSite.ProjectEffectBits(site.Effects)
        };
    }

    private static EffectContractCapabilityKind Capabilities(AdvisoryEffectSite site) => site.Kind switch
    {
        AdvisoryEffectSiteKind.Lock => EffectContractCapabilityKind.Synchronization,
        AdvisoryEffectSiteKind.Call => (EffectContractCapabilityKind)IrOpaqueCallSite.ProjectCapabilityBits(site.Effects),
        _ => EffectContractCapabilityKind.None
    };

    private static bool Allowed(AdvisoryEffectSite site, ImmutableArray<INamedTypeSymbol> allowed, Compilation compilation)
    {
        if (site.Exception == IrExceptionKind.Explicit)
        {
            var listed = allowed.Select(CompilerExceptionTypeIdentity.Encode).ToImmutableHashSet(StringComparer.Ordinal);
            return site.ThrownTypes.Any(listed.Contains);
        }
        var core = compilation.GetSpecialType(SpecialType.System_Object).ContainingAssembly;
        var runtime = core.GetTypeByMetadataName(IrExceptionKindFacts.MetadataName(site.Exception));
        return runtime != null && allowed.Any(type => EffectTypeFacts.IsDerivedFrom(runtime, type));
    }

    private static string ThrownName(AdvisoryEffectSite site)
    {
        return site.Exception == IrExceptionKind.Explicit
            ? "an explicit exception"
            : IrExceptionKindFacts.MetadataName(site.Exception);
    }
}
