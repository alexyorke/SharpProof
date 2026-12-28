using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using NUnit.Framework;
using SharpProof.Host;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class FreeBsdHostContractTests
{
    [TestCase(Architecture.X64, "freebsd-x64")]
    [TestCase(Architecture.Arm64, "freebsd-arm64")]
    public void EmbeddedToolchainValidatesFreeBsdContract(Architecture architecture, string expectedRid)
    {
        ArgumentNullException.ThrowIfNull(expectedRid);

        var contract = new FreeBsdHostContract(
            isFreeBsd: true,
            hostArchitecture: architecture,
            processArchitecture: architecture
        ).ValidateRequired();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(contract.Platform, Is.EqualTo(expectedRid));
            Assert.That(contract.Z3Version, Is.EqualTo("4.12.2"));
            Assert.That(contract.Z3LibraryBytes, Is.GreaterThan(0));
            Assert.That(contract.Z3LibrarySha256, Does.Match("^[0-9a-f]{64}$"));
            Assert.That(contract.VerifierPackageId, Is.EqualTo("SharpProof.Verifier"));
        }
    }

    [Test]
    public void NonFreeBsdOrMismatchedOrUnsupportedArchitecturesFailClosed()
    {
        Assert.Throws<PlatformNotSupportedException>(
            (Action)(
                () =>
                    new FreeBsdHostContract(
                        isFreeBsd: false,
                        hostArchitecture: Architecture.X64,
                        processArchitecture: Architecture.X64
                    ).ValidateRequired()
            )
        );
        Assert.Throws<PlatformNotSupportedException>(
            (Action)(
                () =>
                    new FreeBsdHostContract(
                        isFreeBsd: true,
                        hostArchitecture: Architecture.X64,
                        processArchitecture: Architecture.Arm64
                    ).ValidateRequired()
            )
        );
        Assert.Throws<PlatformNotSupportedException>(
            (Action)(
                () =>
                    new FreeBsdHostContract(
                        isFreeBsd: true,
                        hostArchitecture: Architecture.X86,
                        processArchitecture: Architecture.X86
                    ).ValidateRequired()
            )
        );
    }

    [TestCase("net6")]
    [TestCase("net8")]
    [TestCase("net10")]
    public async Task ValidatedPayloadsResolveDigestAndLoadPrivateSnapshot(string runtimeFolder)
    {
        ArgumentNullException.ThrowIfNull(runtimeFolder);

        using var directory = new TempDirectory("SharpProof.FreeBsdHostContract.");
        var tools = Path.Combine(directory.FullName, "tools");
        var runtimeDirectory = Path.Combine(tools, runtimeFolder);
        var nativeDirectory = Path.Combine(tools, "native", "freebsd-x64");
        Directory.CreateDirectory(runtimeDirectory);
        Directory.CreateDirectory(nativeDirectory);

        var assemblyPath = Path.Combine(runtimeDirectory, "SharpProof.Host.dll");
        var managedPath = Path.Combine(runtimeDirectory, "Microsoft.Z3.dll");
        var nativePath = Path.Combine(nativeDirectory, "libz3.so");
        var managedBytes = Encoding.UTF8.GetBytes("managed-z3-payload");
        var nativeBytes = Encoding.UTF8.GetBytes("native-freebsd-z3-payload");
        await File.WriteAllBytesAsync(assemblyPath, [], TestContext.CurrentContext.CancellationToken);
        await File.WriteAllBytesAsync(managedPath, managedBytes, TestContext.CurrentContext.CancellationToken);
        await File.WriteAllBytesAsync(nativePath, nativeBytes, TestContext.CurrentContext.CancellationToken);

        var managedSha = Convert.ToHexStringLower(SHA256.HashData(managedBytes));
        var nativeSha = Convert.ToHexStringLower(SHA256.HashData(nativeBytes));
        var toolchainJson = BuildToolchainJson(managedBytes.Length, managedSha, nativeBytes.Length, nativeSha);

        string? loadedSnapshotPath = null;
        var contract = new FreeBsdHostContract(
            isFreeBsd: true,
            hostArchitecture: Architecture.X64,
            processArchitecture: Architecture.X64,
            assemblyLocation: assemblyPath,
            openToolchain: () => new MemoryStream(Encoding.UTF8.GetBytes(toolchainJson)),
            loadLibrary: path =>
            {
                ArgumentNullException.ThrowIfNull(path);
                loadedSnapshotPath = path;
                Assert.That(File.Exists(path), Is.True);
                Assert.That(path, Is.Not.EqualTo(nativePath));
                return new IntPtr(42);
            }
        );

        using (Assert.EnterMultipleScope())
        {
            Assert.That(contract.ResolveZ3LibraryRequired(), Is.EqualTo(nativePath));
            Assert.That(contract.GetZ3LibrarySha256Required(), Is.EqualTo(nativeSha));
            Assert.That(contract.LoadZ3LibraryRequired(), Is.EqualTo(new IntPtr(42)));
            Assert.That(loadedSnapshotPath, Is.Not.Null);
            Assert.That(File.Exists(loadedSnapshotPath), Is.False);
        }
    }

    [Test]
    public async Task MissingTamperedOrMisplacedPayloadsAndBadToolchainFailClosed()
    {
        using var directory = new TempDirectory("SharpProof.FreeBsdHostContract.");
        var tools = Path.Combine(directory.FullName, "tools");
        var runtimeDirectory = Path.Combine(tools, "net10");
        var nativeDirectory = Path.Combine(tools, "native", "freebsd-x64");
        Directory.CreateDirectory(runtimeDirectory);
        Directory.CreateDirectory(nativeDirectory);

        var assemblyPath = Path.Combine(runtimeDirectory, "SharpProof.Host.dll");
        var managedPath = Path.Combine(runtimeDirectory, "Microsoft.Z3.dll");
        var nativePath = Path.Combine(nativeDirectory, "libz3.so");
        var managedBytes = Encoding.UTF8.GetBytes("managed");
        var nativeBytes = Encoding.UTF8.GetBytes("native");
        var managedSha = Convert.ToHexStringLower(SHA256.HashData(managedBytes));
        var nativeSha = Convert.ToHexStringLower(SHA256.HashData(nativeBytes));
        var toolchainJson = BuildToolchainJson(managedBytes.Length, managedSha, nativeBytes.Length, nativeSha);

        // Missing toolchain stream
        Assert.Throws<InvalidDataException>(
            (Action)(() => new FreeBsdHostContract(true, Architecture.X64, Architecture.X64, assemblyPath, () => null).ValidateRequired())
        );

        // Invalid pin digest / size
        var badPinJson = BuildToolchainJson(managedBytes.Length, managedSha, 0, nativeSha);

        Assert.Throws<InvalidDataException>(
            (Action)(
                () =>
                    new FreeBsdHostContract(true, Architecture.X64, Architecture.X64, assemblyPath, () =>
                        new MemoryStream(Encoding.UTF8.GetBytes(badPinJson))
                    ).ValidateRequired()
            )
        );

        var badDigestJson = BuildToolchainJson(managedBytes.Length, managedSha, nativeBytes.Length, new string('z', 64));

        Assert.Throws<InvalidDataException>(
            (Action)(
                () =>
                    new FreeBsdHostContract(true, Architecture.X64, Architecture.X64, assemblyPath, () =>
                        new MemoryStream(Encoding.UTF8.GetBytes(badDigestJson))
                    ).ValidateRequired()
            )
        );

        // Rootless assembly path & outside tools closure
        Assert.Throws<InvalidDataException>(
            (Action)(
                () =>
                    new FreeBsdHostContract(true, Architecture.X64, Architecture.X64, "/", () =>
                        new MemoryStream(Encoding.UTF8.GetBytes(toolchainJson))
                    ).ResolveZ3LibraryRequired()
            )
        );
        Assert.Throws<InvalidDataException>(
            (Action)(
                () =>
                    new FreeBsdHostContract(
                        true,
                        Architecture.X64,
                        Architecture.X64,
                        Path.Combine(directory.FullName, "other", "SharpProof.Host.dll"),
                        () => new MemoryStream(Encoding.UTF8.GetBytes(toolchainJson))
                    ).ResolveZ3LibraryRequired()
            )
        );

        // Missing native file
        var validContract = new FreeBsdHostContract(true, Architecture.X64, Architecture.X64, assemblyPath, () =>
            new MemoryStream(Encoding.UTF8.GetBytes(toolchainJson))
        );

        Assert.Throws<InvalidDataException>((Action)(() => validContract.ResolveZ3LibraryRequired()));

        // Missing managed file when native is valid
        await File.WriteAllBytesAsync(nativePath, nativeBytes, TestContext.CurrentContext.CancellationToken);

        Assert.Throws<InvalidDataException>((Action)(() => validContract.ResolveZ3LibraryRequired()));

        // Tampered managed file (wrong size and wrong digest) when native is valid
        await File.WriteAllBytesAsync(managedPath, Encoding.UTF8.GetBytes("short"), TestContext.CurrentContext.CancellationToken);

        var managedSizeMismatch = Assert.Throws<InvalidDataException>((Action)(() => validContract.ResolveZ3LibraryRequired()));
        Assert.That(managedSizeMismatch!.Message, Does.Contain("pinned digest"));

        var alteredManaged = (byte[])managedBytes.Clone();
        alteredManaged[0] ^= 1;
        await File.WriteAllBytesAsync(managedPath, alteredManaged, TestContext.CurrentContext.CancellationToken);

        var managedDigestMismatch = Assert.Throws<InvalidDataException>((Action)(() => validContract.ResolveZ3LibraryRequired()));
        Assert.That(managedDigestMismatch!.Message, Does.Contain("pinned digest"));

        // Tampered native file
        await File.WriteAllBytesAsync(nativePath, Encoding.UTF8.GetBytes("tampered"), TestContext.CurrentContext.CancellationToken);
        await File.WriteAllBytesAsync(managedPath, managedBytes, TestContext.CurrentContext.CancellationToken);

        Assert.Throws<InvalidDataException>((Action)(() => validContract.ResolveZ3LibraryRequired()));

        // Missing directory
        Directory.Delete(nativeDirectory, recursive: true);

        Assert.Throws<InvalidDataException>((Action)(() => validContract.ResolveZ3LibraryRequired()));
    }

    private static string BuildToolchainJson(long managedBytes, string managedSha, long nativeBytes, string nativeSha)
    {
        return $$"""
            {
              "z3": {
                "version": "4.12.2",
                "managedAssemblyBytes": {{managedBytes}},
                "managedAssemblySha256": "{{managedSha}}",
                "freebsdX64": {
                  "libraryBytes": {{nativeBytes}},
                  "librarySha256": "{{nativeSha}}"
                },
                "freebsdArm64": {
                  "libraryBytes": {{nativeBytes}},
                  "librarySha256": "{{nativeSha}}"
                }
              },
              "support": {
                "verifierPackageId": "SharpProof.Verifier"
              }
            }
            """;
    }
}
