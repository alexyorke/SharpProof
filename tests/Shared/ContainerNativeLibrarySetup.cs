using NUnit.Framework;
using SharpProof.Host;

// Place the fixture in the common parent namespace so NUnit applies it to
// both SharpProof.Smt.Test and SharpProof.Worker.Test assemblies.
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
