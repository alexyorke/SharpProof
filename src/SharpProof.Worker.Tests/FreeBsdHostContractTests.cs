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
    public async Task EmbeddedToolchainValidatesFreeBsdContract(Architecture architecture, string expectedRid)
    {
        ArgumentNullException.ThrowIfNull(expectedRid);

        var contract = await new FreeBsdHostContract(
            isFreeBsd: true,
            hostArchitecture: architecture,
            processArchitecture: architecture
        ).ValidateRequiredAsync(TestContext.CurrentContext.CancellationToken);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(contract.Platform, Is.EqualTo(expectedRid));
            Assert.That(contract.Z3Version, Is.EqualTo("5.4.2"));
            Assert.That(contract.Z3LibraryBytes, Is.GreaterThan(0));
            Assert.That(contract.Z3LibrarySha256, Does.Match("^[0-9a-f]{64}$"));
            Assert.That(contract.VerifierPackageId, Is.EqualTo("SharpProof.Verifier"));
        }
    }

    [Test]
    public async Task NonFreeBsdOrMismatchedOrUnsupportedArchitecturesFailClosed()
    {
        await Assert.ThatAsync(
            async () =>
                await new FreeBsdHostContract(
                    isFreeBsd: false,
                    hostArchitecture: Architecture.X64,
                    processArchitecture: Architecture.X64
                ).ValidateRequiredAsync(TestContext.CurrentContext.CancellationToken),
            Throws.TypeOf<PlatformNotSupportedException>()
        );
        await Assert.ThatAsync(
            async () =>
                await new FreeBsdHostContract(
                    isFreeBsd: true,
                    hostArchitecture: Architecture.X64,
                    processArchitecture: Architecture.Arm64
                ).ValidateRequiredAsync(TestContext.CurrentContext.CancellationToken),
            Throws.TypeOf<PlatformNotSupportedException>()
        );
        await Assert.ThatAsync(
            async () =>
                await new FreeBsdHostContract(
                    isFreeBsd: true,
                    hostArchitecture: Architecture.X86,
                    processArchitecture: Architecture.X86
                ).ValidateRequiredAsync(TestContext.CurrentContext.CancellationToken),
            Throws.TypeOf<PlatformNotSupportedException>()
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

        var resolved = await contract.ResolveZ3LibraryRequiredAsync(TestContext.CurrentContext.CancellationToken);
        var sha = await contract.GetZ3LibrarySha256RequiredAsync(TestContext.CurrentContext.CancellationToken);
        var loaded = await contract.LoadZ3LibraryRequiredAsync(TestContext.CurrentContext.CancellationToken);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(resolved, Is.EqualTo(nativePath));
            Assert.That(sha, Is.EqualTo(nativeSha));
            Assert.That(loaded, Is.EqualTo(new IntPtr(42)));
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

        await Assert.ThatAsync(
            async () => await new FreeBsdHostContract(true, Architecture.X64, Architecture.X64, assemblyPath, () => null).ValidateRequiredAsync(TestContext.CurrentContext.CancellationToken),
            Throws.TypeOf<InvalidDataException>()
        );

        var badPinJson = BuildToolchainJson(managedBytes.Length, managedSha, 0, nativeSha);

        await Assert.ThatAsync(
            async () =>
                await new FreeBsdHostContract(true, Architecture.X64, Architecture.X64, assemblyPath, () =>
                    new MemoryStream(Encoding.UTF8.GetBytes(badPinJson))
                ).ValidateRequiredAsync(TestContext.CurrentContext.CancellationToken),
            Throws.TypeOf<InvalidDataException>()
        );

        var badDigestJson = BuildToolchainJson(managedBytes.Length, managedSha, nativeBytes.Length, new string('z', 64));

        await Assert.ThatAsync(
            async () =>
                await new FreeBsdHostContract(true, Architecture.X64, Architecture.X64, assemblyPath, () =>
                    new MemoryStream(Encoding.UTF8.GetBytes(badDigestJson))
                ).ValidateRequiredAsync(TestContext.CurrentContext.CancellationToken),
            Throws.TypeOf<InvalidDataException>()
        );

        await Assert.ThatAsync(
            async () =>
                await new FreeBsdHostContract(true, Architecture.X64, Architecture.X64, "/", () =>
                    new MemoryStream(Encoding.UTF8.GetBytes(toolchainJson))
                ).ResolveZ3LibraryRequiredAsync(TestContext.CurrentContext.CancellationToken),
            Throws.TypeOf<InvalidDataException>()
        );
        await Assert.ThatAsync(
            async () =>
                await new FreeBsdHostContract(
                    true,
                    Architecture.X64,
                    Architecture.X64,
                    Path.Combine(directory.FullName, "other", "SharpProof.Host.dll"),
                    () => new MemoryStream(Encoding.UTF8.GetBytes(toolchainJson))
                ).ResolveZ3LibraryRequiredAsync(TestContext.CurrentContext.CancellationToken),
            Throws.TypeOf<InvalidDataException>()
        );

        var validContract = new FreeBsdHostContract(true, Architecture.X64, Architecture.X64, assemblyPath, () =>
            new MemoryStream(Encoding.UTF8.GetBytes(toolchainJson))
        );

        await Assert.ThatAsync(
            async () => await validContract.ResolveZ3LibraryRequiredAsync(TestContext.CurrentContext.CancellationToken),
            Throws.TypeOf<InvalidDataException>()
        );

        await File.WriteAllBytesAsync(nativePath, nativeBytes, TestContext.CurrentContext.CancellationToken);

        await Assert.ThatAsync(
            async () => await validContract.ResolveZ3LibraryRequiredAsync(TestContext.CurrentContext.CancellationToken),
            Throws.TypeOf<InvalidDataException>()
        );

        await File.WriteAllBytesAsync(managedPath, Encoding.UTF8.GetBytes("short"), TestContext.CurrentContext.CancellationToken);

        await Assert.ThatAsync(
            async () => await validContract.ResolveZ3LibraryRequiredAsync(TestContext.CurrentContext.CancellationToken),
            Throws.TypeOf<InvalidDataException>().With.Message.Contains("pinned digest")
        );

        var alteredManaged = (byte[])managedBytes.Clone();
        alteredManaged[0] ^= 1;
        await File.WriteAllBytesAsync(managedPath, alteredManaged, TestContext.CurrentContext.CancellationToken);

        await Assert.ThatAsync(
            async () => await validContract.ResolveZ3LibraryRequiredAsync(TestContext.CurrentContext.CancellationToken),
            Throws.TypeOf<InvalidDataException>().With.Message.Contains("pinned digest")
        );

        await File.WriteAllBytesAsync(nativePath, Encoding.UTF8.GetBytes("tampered"), TestContext.CurrentContext.CancellationToken);
        await File.WriteAllBytesAsync(managedPath, managedBytes, TestContext.CurrentContext.CancellationToken);

        await Assert.ThatAsync(
            async () => await validContract.ResolveZ3LibraryRequiredAsync(TestContext.CurrentContext.CancellationToken),
            Throws.TypeOf<InvalidDataException>()
        );

        Directory.Delete(nativeDirectory, recursive: true);

        await Assert.ThatAsync(
            async () => await validContract.ResolveZ3LibraryRequiredAsync(TestContext.CurrentContext.CancellationToken),
            Throws.TypeOf<InvalidDataException>()
        );
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task SymlinkedToolsDirectoryValidatesTargetName(bool valid)
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        using var dir = new TempDirectory("SharpProof.FreeBsdHostContract.Link.");
        var realDir = Path.Combine(dir.FullName, valid ? "tools" : "disguised");
        var linkDir = Path.Combine(dir.FullName, valid ? "pkg-link" : "tools");
        var (rtDir, natDir) = (Path.Combine(realDir, "net10"), Path.Combine(realDir, "native", "freebsd-x64"));
        Directory.CreateDirectory(rtDir);
        Directory.CreateDirectory(natDir);
        Directory.CreateSymbolicLink(linkDir, realDir);
        var (m, n) = ("managed-z3-payload"u8.ToArray(), "native-freebsd-z3-payload"u8.ToArray());
        await File.WriteAllBytesAsync(Path.Combine(rtDir, "Microsoft.Z3.dll"), m, ct);
        var natPath = Path.Combine(natDir, "libz3.so");
        await File.WriteAllBytesAsync(natPath, n, ct);
        var natSha = Convert.ToHexStringLower(SHA256.HashData(n));
        var json = BuildToolchainJson(m.Length, Convert.ToHexStringLower(SHA256.HashData(m)), n.Length, natSha);
        var c = new FreeBsdHostContract(true, Architecture.X64, Architecture.X64, Path.Combine(linkDir, "net10", "SharpProof.Host.dll"),
            () => new MemoryStream(Encoding.UTF8.GetBytes(json)), static _ => new IntPtr(99));
        if (!valid)
        {
            await Assert.ThatAsync(async () => await c.ResolveZ3LibraryRequiredAsync(ct), Throws.TypeOf<InvalidDataException>());
            return;
        }
        Assert.That(await c.ResolveZ3LibraryRequiredAsync(ct), Is.EqualTo(natPath));
        Assert.That(await c.GetZ3LibrarySha256RequiredAsync(ct), Is.EqualTo(natSha));
        Assert.That(await c.LoadZ3LibraryRequiredAsync(ct), Is.EqualTo(new IntPtr(99)));
    }

    [Test]
    public async Task SnapshotCaptureRejectsPayloadLengthMismatch()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        using var dir = new TempDirectory("SharpProof.FreeBsdHostContract.Snapshot.");
        var (path, bytes) = (Path.Combine(dir.FullName, "libz3.so"), "native-payload-grown"u8.ToArray());
        await File.WriteAllBytesAsync(path, bytes, ct);
        var info = new ContainerContractInfo(1, "freebsd-x64", "host", "5.4.2", bytes.Length - 1,
            Convert.ToHexStringLower(SHA256.HashData(bytes)), "SharpProof.Verifier");
        await using var source = File.OpenRead(path);
        await Assert.ThatAsync(
            async () => await ContainerContract.LoadPosixSnapshotAsync(source, info, "libz3.so", "FreeBSD", static _ => new IntPtr(1), ct),
            Throws.TypeOf<InvalidDataException>().With.Message.Contains("pinned length"));
    }

    private static string BuildToolchainJson(long managedBytes, string managedSha, long nativeBytes, string nativeSha)
    {
        return $$"""
            {
              "z3": {
                "version": "5.4.2",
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
