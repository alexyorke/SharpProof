namespace SharpProof.Frontend;

internal static class EmptySymbolSet
{
    internal static readonly ImmutableHashSet<ISymbol> Default = ImmutableHashSet.Create<ISymbol>(SymbolEqualityComparer.Default);
}
