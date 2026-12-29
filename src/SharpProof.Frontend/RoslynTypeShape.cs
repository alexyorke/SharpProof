using System.Runtime.CompilerServices;

namespace SharpProof.Frontend;

internal sealed class RoslynTypeShape
{
    private static readonly ConditionalWeakTable<ITypeSymbol, RoslynTypeShape> s_shapes = new();

    private RoslynTypeShape(bool closedSealed, ImmutableArray<INamedTypeSymbol> chain)
    {
        ClosedSealed = closedSealed;
        Chain = chain;
    }

    internal bool ClosedSealed { get; }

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
