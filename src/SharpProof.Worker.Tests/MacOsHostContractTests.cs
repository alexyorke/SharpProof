using System.Collections.Immutable;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using NUnit.Framework;
using SharpProof.Host;

namespace SharpProof.Worker.Test;

[TestFixture]
[Platform("Linux")]
public sealed class MacOsHostContractTests
{
    [TestCase(false)]
    [TestCase(true)]
    public void HostSelectionInvokesOnlyTheSelectedBackend(bool isMacOs)
    {
        var macCalls = 0;
        var containerCalls = 0;
        var selected = ContainerContract.SelectHost(
            isMacOs,
            () =>
            {
                macCalls++;
                return "mac";
            },
            () =>
            {
                containerCalls++;
                return "container";
            }
        );

        Assert.That(selected(), Is.EqualTo(isMacOs ? "mac" : "container"));
        Assert.That(macCalls, Is.EqualTo(isMacOs ? 1 : 0));
        Assert.That(containerCalls, Is.EqualTo(isMacOs ? 0 : 1));
    }

    [Test]
    public async Task CurrentHostCannotUseMacVerificationOnLinux()
    {
        await Assert.ThatAsync(
            async () => await MacOsHostContract.Current.ValidateRequiredAsync(TestContext.CurrentContext.CancellationToken),
            Throws.TypeOf<PlatformNotSupportedException>()
        );
    }

    [TestCase(false, Architecture.X64, Architecture.X64)]
    [TestCase(true, Architecture.Arm64, Architecture.X64)]
    [TestCase(true, Architecture.X86, Architecture.X86)]
    public async Task UnsupportedOrTranslatedHostsAreRejected(bool isMacOs, Architecture host, Architecture process)
    {
        var contract = new MacOsHostContract(isMacOs, host, process);

        await Assert.ThatAsync(
            async () => await contract.ValidateRequiredAsync(TestContext.CurrentContext.CancellationToken),
            Throws.TypeOf<PlatformNotSupportedException>()
        );
    }

    [TestCase(Architecture.Arm64, "osx-arm64")]
    [TestCase(Architecture.X64, "osx-x64")]
    public async Task SupportedHostsUseTheEmbeddedArchitecturePin(Architecture architecture, string rid)
    {
        ArgumentNullException.ThrowIfNull(rid);

        var contract = await new MacOsHostContract(true, architecture, architecture).ValidateRequiredAsync(TestContext.CurrentContext.CancellationToken);

        Assert.That(contract.Platform, Is.EqualTo(rid));
        Assert.That(contract.Z3Version, Is.EqualTo("5.4.2"));
        Assert.That(contract.Z3LibraryBytes, Is.GreaterThan(0));
        Assert.That(contract.Z3LibrarySha256, Does.Match("^[0-9a-f]{64}$"));
        Assert.That(contract.VerifierPackageId, Is.EqualTo("SharpProof.Verifier"));
    }

    [Test]
    public async Task MissingOrMalformedToolchainCannotEstablishAContract()
    {
        var missing = new MacOsHostContract(true, Architecture.X64, Architecture.X64, openToolchain: () => null);

        await Assert.ThatAsync(
            async () => await missing.ValidateRequiredAsync(TestContext.CurrentContext.CancellationToken),
            Throws.TypeOf<InvalidDataException>()
        );

        var malformed = new MacOsHostContract(true, Architecture.X64, Architecture.X64, openToolchain: () =>
            new MemoryStream(Encoding.UTF8.GetBytes("{"))
        );

        await Assert.ThatAsync(
            async () => await malformed.ValidateRequiredAsync(TestContext.CurrentContext.CancellationToken),
            Throws.InstanceOf<JsonException>()
        );
    }

    [TestCase(Architecture.Arm64)]
    [TestCase(Architecture.X64)]
    public async Task VerifiedPackageClosureResolvesItsAbsoluteNativePathAndDigest(Architecture architecture)
    {
        using var payload = await Payload.CreateAsync(architecture);

        Assert.That(await payload.Contract.ResolveZ3LibraryRequiredAsync(TestContext.CurrentContext.CancellationToken), Is.EqualTo(payload.NativePath));
        Assert.That(await payload.Contract.GetZ3LibrarySha256RequiredAsync(TestContext.CurrentContext.CancellationToken), Is.EqualTo(payload.NativeDigest));
    }

    [TestCase("")]
    [TestCase("other/net10/SharpProof.Host.dll")]
    [TestCase("tools/net8/SharpProof.Host.dll")]
    public async Task HostMustResideInsideThePackageToolsClosure(string assemblyLocation)
    {
        ArgumentNullException.ThrowIfNull(assemblyLocation);

        var contract = new MacOsHostContract(true, Architecture.X64, Architecture.X64, assemblyLocation: assemblyLocation);

        await Assert.ThatAsync(
            async () => await contract.ResolveZ3LibraryRequiredAsync(TestContext.CurrentContext.CancellationToken),
            Throws.TypeOf<InvalidDataException>()
        );
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task MissingNativeOrManagedPayloadIsRejected(bool managed)
    {
        using var payload = await Payload.CreateAsync();
        File.Delete(managed ? payload.ManagedPath : payload.NativePath);

        await Assert.ThatAsync(
            async () => await payload.Contract.ResolveZ3LibraryRequiredAsync(TestContext.CurrentContext.CancellationToken),
            Throws.TypeOf<InvalidDataException>().With.Message.Contains("payload is missing")
        );
    }

    [Test]
    public async Task MissingNativeDirectoryIsRejected()
    {
        using var payload = await Payload.CreateAsync();
        Directory.Delete(Path.GetDirectoryName(payload.NativePath)!, recursive: true);

        await Assert.ThatAsync(
            async () => await payload.Contract.ResolveZ3LibraryRequiredAsync(TestContext.CurrentContext.CancellationToken),
            Throws.TypeOf<InvalidDataException>()
        );
    }

    [TestCase(false, false)]
    [TestCase(false, true)]
    [TestCase(true, false)]
    [TestCase(true, true)]
    public async Task ChangedSizeOrDigestOfEitherPayloadIsRejected(bool managed, bool changeSize)
    {
        using var payload = await Payload.CreateAsync();
        var path = managed ? payload.ManagedPath : payload.NativePath;
        var bytes = await File.ReadAllBytesAsync(path, TestContext.CurrentContext.CancellationToken);
        if (changeSize)
        {
            await File.WriteAllBytesAsync(path, [.. bytes, 0], TestContext.CurrentContext.CancellationToken);
        }
        else
        {
            bytes[0] ^= 1;
            await File.WriteAllBytesAsync(path, bytes, TestContext.CurrentContext.CancellationToken);
        }

        await Assert.ThatAsync(
            async () => await payload.Contract.ResolveZ3LibraryRequiredAsync(TestContext.CurrentContext.CancellationToken),
            Throws.TypeOf<InvalidDataException>().With.Message.Contains("pinned digest")
        );
    }

    [Test]
    public async Task LoaderLoadsTheVerifiedAbsolutePath()
    {
        using var payload = await Payload.CreateAsync(
            nativeBytes: (
                await File.ReadAllBytesAsync(await ContainerContract.ResolveZ3LibraryRequiredAsync(TestContext.CurrentContext.CancellationToken), TestContext.CurrentContext.CancellationToken)
            ).ToImmutableArray()
        );
        var handle = await payload.Contract.LoadZ3LibraryRequiredAsync(TestContext.CurrentContext.CancellationToken);
        try
        {
            Assert.That(NativeLibrary.TryGetExport(handle, "Z3_get_version", out _), Is.True);
        }
        finally
        {
            NativeLibrary.Free(handle);
        }
    }

    [Test]
    public async Task LoaderUsesVerifiedSnapshotWhenThePackagePathIsReplaced()
    {
        string? loadedPath = null;
        string? nativePath = null;
        using var payload = await Payload.CreateAsync(loadLibrary: path =>
        {
            ArgumentNullException.ThrowIfNull(path);
            loadedPath = path;
            File.Move(nativePath!, nativePath + ".original");
            File.WriteAllText(nativePath!, "replacement");
            Assert.That(path, Is.Not.EqualTo(nativePath));
            Assert.That(File.ReadAllText(path), Is.EqualTo("native payload"));
            return new IntPtr(1);
        });
        nativePath = payload.NativePath;

        Assert.That(await payload.Contract.LoadZ3LibraryRequiredAsync(TestContext.CurrentContext.CancellationToken), Is.EqualTo(new IntPtr(1)));
        Assert.That(await File.ReadAllTextAsync(nativePath, TestContext.CurrentContext.CancellationToken), Is.EqualTo("replacement"));
        Assert.That(File.Exists(loadedPath), Is.False, "The loaded snapshot must not remain writable by pathname.");
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task SymlinkedToolsDirectoryValidatesTargetName(bool valid)
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        using var p = await Payload.CreateAsync(loadLibrary: static _ => new IntPtr(7));
        var tools = Path.GetDirectoryName(Path.GetDirectoryName(p.ManagedPath)!)!;
        var real = valid ? tools : Path.Combine(Path.GetDirectoryName(tools)!, "disguised");
        var link = valid ? Path.Combine(Path.GetDirectoryName(tools)!, "pkg-link") : tools;
        if (!valid)
        {
            Directory.Move(tools, real);
        }
        Directory.CreateSymbolicLink(link, real);
        var c = valid ? p.CreateContractAt(Path.Combine(link, "net10", "SharpProof.Host.dll")) : p.Contract;
        if (!valid)
        {
            await Assert.ThatAsync(async () => await c.ResolveZ3LibraryRequiredAsync(ct), Throws.TypeOf<InvalidDataException>());
            return;
        }
        Assert.That(await c.ResolveZ3LibraryRequiredAsync(ct), Is.EqualTo(p.NativePath));
        Assert.That(await c.GetZ3LibrarySha256RequiredAsync(ct), Is.EqualTo(p.NativeDigest));
        Assert.That(await c.LoadZ3LibraryRequiredAsync(ct), Is.EqualTo(new IntPtr(7)));
    }

    [TestCase(0, null)]
    [TestCase(1, "null")]
    [TestCase(1, "\"short\"")]
    [TestCase(1, "\"AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA\"")]
    [TestCase(1, "\"gggggggggggggggggggggggggggggggggggggggggggggggggggggggggggggggg\"")]
    public async Task MalformedNativePinsAreRejected(long bytes, string? shaJson)
    {
        var sha = new string('a', 64);
        var pin = $"{{\"libraryBytes\":{bytes},\"librarySha256\":{shaJson ?? $"\"{sha}\""}}}";
        var json = $"{{\"z3\":{{\"version\":\"5.4.2\",\"managedAssemblyBytes\":1,\"managedAssemblySha256\":\"{sha}\"}}," +
            $"\"macos\":{{\"arm64\":{pin},\"x64\":{pin}}},\"support\":{{\"verifierPackageId\":\"SharpProof.Verifier\"}}}}";
        var c = new MacOsHostContract(true, Architecture.X64, Architecture.X64, null, () => new MemoryStream(Encoding.UTF8.GetBytes(json)));
        await Assert.ThatAsync(() => c.ValidateRequiredAsync(TestContext.CurrentContext.CancellationToken),
            Throws.TypeOf<InvalidDataException>());
    }

    private sealed class Payload : IDisposable
    {
        private readonly string root = Path.Combine(Path.GetTempPath(), "SharpProof.MacHost." + Guid.NewGuid().ToString("N"));
        internal string NativePath { get; }
        internal string ManagedPath { get; }
        internal string NativeDigest { get; }
        internal MacOsHostContract Contract { get; }
        internal Func<string, MacOsHostContract> CreateContractAt { get; }

        internal static async Task<Payload> CreateAsync(
            Architecture architecture = Architecture.X64,
            ImmutableArray<byte>? nativeBytes = null,
            Func<string, IntPtr>? loadLibrary = null
        )
        {
            var nativeImage = nativeBytes ?? Encoding.UTF8.GetBytes("native payload").ToImmutableArray();
            if (nativeImage.IsDefault)
            {
                throw new ArgumentNullException(nameof(nativeBytes));
            }
            var managedBytes = Encoding.UTF8.GetBytes("managed payload").ToImmutableArray();
            var payload = new Payload(architecture, nativeImage, managedBytes, loadLibrary);
            try
            {
                var token = TestContext.CurrentContext.CancellationToken;
                await File.WriteAllBytesAsync(payload.NativePath, nativeImage.AsMemory(), token);
                await File.WriteAllBytesAsync(payload.ManagedPath, managedBytes.AsMemory(), token);
                return payload;
            }
            catch
            {
                payload.Dispose();
                throw;
            }
        }

        private Payload(
            Architecture architecture,
            ImmutableArray<byte> nativeImage,
            ImmutableArray<byte> managedBytes,
            Func<string, IntPtr>? loadLibrary
        )
        {
            var rid = architecture == Architecture.Arm64 ? "osx-arm64" : "osx-x64";
            NativePath = Path.Combine(root, "tools", "native", rid, "libz3.dylib");
            ManagedPath = Path.Combine(root, "tools", "net10", "Microsoft.Z3.dll");
            Directory.CreateDirectory(Path.GetDirectoryName(NativePath)!);
            Directory.CreateDirectory(Path.GetDirectoryName(ManagedPath)!);
            NativeDigest = Convert.ToHexStringLower(SHA256.HashData(nativeImage.AsSpan()));
            var pin = new { libraryBytes = nativeImage.Length, librarySha256 = NativeDigest };
            var catalog = JsonSerializer
                .SerializeToUtf8Bytes(
                    new
                    {
                        z3 = new
                        {
                            version = "5.4.2",
                            managedAssemblyBytes = managedBytes.Length,
                            managedAssemblySha256 = Convert.ToHexStringLower(SHA256.HashData(managedBytes.AsSpan())),
                        },
                        macos = new { arm64 = pin, x64 = pin },
                        support = new { verifierPackageId = "SharpProof.Verifier" },
                    }
                )
                .ToImmutableArray();
            CreateContractAt = path =>
                new(true, architecture, architecture, path, () => new MemoryStream(catalog.ToArray(), false), loadLibrary);
            Contract = CreateContractAt(Path.Combine(root, "tools", "net10", "SharpProof.Host.dll"));
        }

        public void Dispose()
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
