using NUnit.Framework;
using SharpProof.Host;

namespace SharpProof;

[SetUpFixture]
public sealed class ContainerNativeLibrarySetup
{
    [OneTimeSetUp]
    public Task InstallVerifiedZ3()
    {
        return ContainerNativeLibrary.InstallZ3ResolverRequiredAsync(typeof(Microsoft.Z3.Context).Assembly, TestContext.CurrentContext.CancellationToken);
    }
}
