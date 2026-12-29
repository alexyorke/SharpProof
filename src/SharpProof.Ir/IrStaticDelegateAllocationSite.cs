namespace SharpProof.Ir;

internal static class IrStaticDelegateAllocationSite
{
    internal const string Description = "StaticDelegateAllocation";

    internal static bool Matches(IrFactory factory, IrAllocationInstruction allocation)
    {
        factory = RepositoryParameterGuard.NotNull(factory, nameof(factory));
        allocation = RepositoryParameterGuard.NotNull(allocation, nameof(allocation));
        return factory.IsDelegateReferenceType(allocation.AllocatedType) &&
            IrOperationSites.Describe(factory, allocation.Operation) == Description;
    }
}
