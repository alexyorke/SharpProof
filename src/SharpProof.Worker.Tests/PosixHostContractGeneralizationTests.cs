using System.Runtime.InteropServices;
using NUnit.Framework;
using SharpProof.Host;

namespace SharpProof.Worker.Test;

[TestFixture]
[Platform("Linux")]
public sealed class PosixHostContractGeneralizationTests
{
    [TestCase(Architecture.X64, "ubuntu.24.04-x64", "linux-x64")]
    [TestCase(Architecture.Arm64, "debian.12-arm64", "linux-arm64")]
    [TestCase(Architecture.X64, "linux-x64", "linux-x64")]
    public async Task GlibcDistroRIDsValidateAgainstPortablePins(Architecture architecture, string rid, string expectedPlatform)
    {
        ArgumentNullException.ThrowIfNull(rid);
        ArgumentNullException.ThrowIfNull(expectedPlatform);

        var contract = await new LinuxHostContract(true, architecture, architecture, runtimeIdentifier: rid)
            .ValidateRequiredAsync(TestContext.CurrentContext.CancellationToken);

        Assert.That(contract.Platform, Is.EqualTo(expectedPlatform));
        Assert.That(contract.Z3LibrarySha256, Does.Match("^[0-9a-f]{64}$"));
    }

    [TestCase(Architecture.Arm64, "linux-bionic-arm64")]
    [TestCase(Architecture.Arm64, "android-arm64")]
    [TestCase(Architecture.X64, "ubuntu.24.04-arm64")]
    [TestCase(Architecture.X64, "linux-musl-arm64")]
    public async Task NonGlibcOrMismatchedArchRIDsStayRejected(Architecture architecture, string rid)
    {
        ArgumentNullException.ThrowIfNull(rid);

        var contract = new LinuxHostContract(true, architecture, architecture, runtimeIdentifier: rid);

        await Assert.ThatAsync(
            async () => await contract.ValidateRequiredAsync(TestContext.CurrentContext.CancellationToken),
            Throws.TypeOf<PlatformNotSupportedException>()
        );
    }
}
