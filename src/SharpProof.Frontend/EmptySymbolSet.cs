namespace SharpProof.Frontend;

internal static class EmptySymbolSet
{
    // Creating an immutable set with its own comparer unites it with the
    // default empty set, and every lowered frame starts a dozen of them.
    internal static readonly ImmutableHashSet<ISymbol> Default = ImmutableHashSet.Create<ISymbol>(SymbolEqualityComparer.Default);
}
