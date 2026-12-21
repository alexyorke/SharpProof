using System.Runtime.CompilerServices;

namespace SharpProof.Frontend;

// What mapping a type needs from its symbol alone: whether it is a closed sealed class and
// the chain of closed classes it derives from. A symbol fixes both, and every method that
// maps the type asked again, each with its own work budget and timer. One answer per symbol
// is shared. A check that is cancelled stores nothing, so another request computes it again.
internal sealed class RoslynTypeShape
{
    private static readonly ConditionalWeakTable<ITypeSymbol, RoslynTypeShape> s_shapes = new();

    private RoslynTypeShape(bool closedSealed, ImmutableArray<INamedTypeSymbol> /* SPINT001: all values valid - the default array is an empty chain */ chain)
    {
        ClosedSealed = closedSealed;
        Chain = chain;
    }

    internal bool ClosedSealed { get; }

    // From the type up to its first ancestor below object; empty when the type is not a closed
    // class or the chain is too long, reaches a framework type or has no base.
    internal ImmutableArray<INamedTypeSymbol> Chain { get; }

    internal static RoslynTypeShape Of(ITypeSymbol type)
    {
        type = RepositoryParameterGuard.NotNull(type, nameof(type));
        return s_shapes.GetValue(type, static created => Compute(created));
    }

    private static RoslynTypeShape Compute(ITypeSymbol type)
    {
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMinutes(SharpProof.Ir.AnalysisDefaults.OperationTimeoutMinutes));
        var closedSealed = CompilerIdentityBridge.IsClosedSealedReferenceType(type, cancellation.Token);
        if (!CompilerIdentityBridge.IsClosedReferenceType(type, cancellation.Token))
        { return new(closedSealed, []); }
        var chain = ImmutableArray.CreateBuilder<INamedTypeSymbol>();
        for (var current = (INamedTypeSymbol)type; current.SpecialType != SpecialType.System_Object; current = current.BaseType!)
        {
            cancellation.Token.ThrowIfCancellationRequested();
            if (chain.Count == 64 || current.BaseType == null || current.SpecialType != SpecialType.None)
            { return new(closedSealed, []); }
            chain.Add(current);
        }
        return new(closedSealed, chain.ToImmutable());
    }
}
