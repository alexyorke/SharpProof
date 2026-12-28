using SharpProof.Host;
using SharpProof.Ir;
using SharpProof.Smt;

namespace SharpProof.Fuzz;

internal static class FuzzSmtSession
{
    internal static async Task<CallableSolverSession> CreateAsync(IrFactory factory, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(factory);
        await ContainerNativeLibrary.InstallZ3ResolverRequiredAsync(
            typeof(Microsoft.Z3.Context).Assembly, cancellationToken).ConfigureAwait(false);
        return new CallableSolverSession(factory, new IrSmtBackendOptions());
    }
}
