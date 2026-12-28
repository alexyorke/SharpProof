using System.Collections.Immutable;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using NUnit.Framework;
using SharpProof.Host;

namespace SharpProof.Worker.Test;

[TestFixture]
[Platform("Linux")]
public sealed class LinuxHostContractTests
{
    [TestCase(Architecture.X64, "linux-x64", "linux-x64")]
    [TestCase(Architecture.Arm64, "linux-arm64", "linux-arm64")]
    [TestCase(Architecture.X64, "linux-musl-x64", "linux-musl-x64")]
    [TestCase(Architecture.Arm64, "linux-musl-arm64", "linux-musl-arm64")]
    [TestCase(Architecture.X64, "alpine.3.21-x64", "linux-musl-x64")]
    [TestCase(Architecture.Arm64, "alpine.3.21-arm64", "linux-musl-arm64")]
    public async Task SupportedNativeHostsUseEmbeddedPins(Architecture architecture, string rid, string expectedPlatform)
    {
        ArgumentNullException.ThrowIfNull(rid);
        ArgumentNullException.ThrowIfNull(expectedPlatform);

        var contract = await new LinuxHostContract(true, architecture, architecture, runtimeIdentifier: rid).ValidateRequiredAsync(TestContext.CurrentContext.CancellationToken);

        Assert.That(contract.Platform, Is.EqualTo(expectedPlatform));
        Assert.That(contract.Z3LibraryBytes, Is.GreaterThan(0));
        Assert.That(contract.Z3LibrarySha256, Does.Match("^[0-9a-f]{64}$"));
        Assert.That(contract.VerifierPackageId, Is.EqualTo("SharpProof.Verifier"));
    }

    [TestCase(false, Architecture.X64, Architecture.X64, "linux-x64")]
    [TestCase(true, Architecture.Arm64, Architecture.X64, "linux-x64")]
    [TestCase(true, Architecture.X86, Architecture.X86, "linux-x86")]
    [TestCase(true, Architecture.X64, Architecture.X64, "linux-musl-arm64")]
    [TestCase(true, Architecture.Arm64, Architecture.Arm64, "linux-bionic-arm64")]
    public async Task UnsupportedHostsFailBeforePayloadLoading(bool linux, Architecture host, Architecture process, string rid)
    {
        ArgumentNullException.ThrowIfNull(rid);

        var contract = new LinuxHostContract(linux, host, process, runtimeIdentifier: rid);

        await Assert.ThatAsync(
            async () => await contract.ValidateRequiredAsync(TestContext.CurrentContext.CancellationToken),
            Throws.TypeOf<PlatformNotSupportedException>()
        );
    }

    [Test]
    public async Task MissingAndMalformedCatalogsCannotAdmitAHost()
    {
        var missing = new LinuxHostContract(openToolchain: static () => null);

        await Assert.ThatAsync(
            async () => await missing.ValidateRequiredAsync(TestContext.CurrentContext.CancellationToken),
            Throws.TypeOf<InvalidDataException>()
        );

        var malformed = new LinuxHostContract(openToolchain: static () => new MemoryStream(Encoding.UTF8.GetBytes("{")));

        await Assert.ThatAsync(
            async () => await malformed.ValidateRequiredAsync(TestContext.CurrentContext.CancellationToken),
            Throws.InstanceOf<JsonException>()
        );
    }

    [TestCase("libraryBytes", "0")]
    [TestCase("librarySha256", "null")]
    [TestCase("librarySha256", "\"short\"")]
    [TestCase("librarySha256", "\"AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA\"")]
    [TestCase("librarySha256", "\"gggggggggggggggggggggggggggggggggggggggggggggggggggggggggggggggg\"")]
    public async Task MalformedNativePinsAreRejected(string property, string jsonValue)
    {
        ArgumentNullException.ThrowIfNull(property);
        ArgumentNullException.ThrowIfNull(jsonValue);

        using var payload = await Payload.CreateAsync();
        var catalog = JsonNode.Parse(payload.Catalog)!;
        catalog["z3"]![property] = JsonNode.Parse(jsonValue);
        payload.Catalog = catalog.ToJsonString();

        await Assert.ThatAsync(
            async () => await payload.Contract.ValidateRequiredAsync(TestContext.CurrentContext.CancellationToken),
            Throws.TypeOf<InvalidDataException>()
        );
    }

    [TestCase("")]
    [TestCase("relative/tools/net10/SharpProof.Host.dll")]
    [TestCase("/other/net10/SharpProof.Host.dll")]
    [TestCase("/tools/net9/SharpProof.Host.dll")]
    public async Task PayloadResolutionRequiresTheExactPackageClosure(string location)
    {
        ArgumentNullException.ThrowIfNull(location);

        var contract = new LinuxHostContract(assemblyLocation: location);

        await Assert.ThatAsync(
            async () => await contract.ResolveZ3LibraryRequiredAsync(TestContext.CurrentContext.CancellationToken),
            Throws.TypeOf<InvalidDataException>()
        );
    }

    [TestCase(Architecture.X64, false)]
    [TestCase(Architecture.Arm64, false)]
    [TestCase(Architecture.X64, true)]
    [TestCase(Architecture.Arm64, true)]
    public async Task NativeAndManagedPayloadsAreVerifiedFromTheSelectedPackageClosure(Architecture architecture, bool musl)
    {
        using var payload = await Payload.CreateAsync(architecture, musl: musl);

        Assert.That(await payload.Contract.ResolveZ3LibraryRequiredAsync(TestContext.CurrentContext.CancellationToken), Is.EqualTo(payload.NativePath));
        Assert.That(await payload.Contract.GetZ3LibrarySha256RequiredAsync(TestContext.CurrentContext.CancellationToken), Is.EqualTo(payload.NativeDigest));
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
    public async Task ChangedNativeOrManagedPayloadCannotBeLoaded(bool managed, bool size)
    {
        using var payload = await Payload.CreateAsync();
        var path = managed ? payload.ManagedPath : payload.NativePath;
        var bytes = await File.ReadAllBytesAsync(path, TestContext.CurrentContext.CancellationToken);
        if (size)
        {
            bytes = [.. bytes, 0];
        }
        else
        {
            bytes[0] ^= 1;
        }
        await File.WriteAllBytesAsync(path, bytes, TestContext.CurrentContext.CancellationToken);

        await Assert.ThatAsync(
            async () => await payload.Contract.LoadZ3LibraryRequiredAsync(TestContext.CurrentContext.CancellationToken),
            Throws.TypeOf<InvalidDataException>().With.Message.Contains("pinned digest")
        );
    }

    [Test]
    public async Task LoaderUsesTheVerifiedDescriptorEvenIfThePathIsReplaced()
    {
        using var payload = await Payload.CreateAsync(
            nativeBytes: (
                await File.ReadAllBytesAsync(await ContainerContract.ResolveZ3LibraryRequiredAsync(TestContext.CurrentContext.CancellationToken), TestContext.CurrentContext.CancellationToken)
            ).ToImmutableArray(),
            loadVerified: static stream =>
            {
                ArgumentNullException.ThrowIfNull(stream);
                var path = stream.Name;
                File.Delete(path);
                File.WriteAllText(path, "unverified replacement");
                return ContainerContract.LoadVerifiedZ3Library(stream, isWindows: false);
            }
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
    public async Task DefaultLoaderLoadsTheValidatedNativePayload()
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
    public async Task NativeRoutingIgnoresContainerPayloadOverridesButRetainsCanonicalMarkerValidation()
    {
        var container = Environment.GetEnvironmentVariable("SHARPPROOF_CONTAINER");
        var nativeRoot = Environment.GetEnvironmentVariable("SHARPPROOF_NATIVE_ROOT");
        try
        {
            Environment.SetEnvironmentVariable("SHARPPROOF_CONTAINER", null);
            Environment.SetEnvironmentVariable("SHARPPROOF_NATIVE_ROOT", "/untrusted/native");
            Assert.That((await ContainerContract.ValidateRequiredAsync(TestContext.CurrentContext.CancellationToken)).Platform, Is.EqualTo("linux-x64"));
            Assert.That((await LinuxHostContract.Current.ValidateRequiredAsync(TestContext.CurrentContext.CancellationToken)).Platform, Is.EqualTo("linux-x64"));
            // The test host is not installed under a package tools/net10 closure.
            await Assert.ThatAsync(
                async () => await ContainerContract.ResolveZ3LibraryRequiredAsync(TestContext.CurrentContext.CancellationToken),
                Throws.TypeOf<InvalidDataException>()
            );
            await Assert.ThatAsync(
                async () => await ContainerContract.GetZ3LibrarySha256RequiredAsync(TestContext.CurrentContext.CancellationToken),
                Throws.TypeOf<InvalidDataException>()
            );
            await Assert.ThatAsync(
                async () => await ContainerContract.LoadZ3LibraryRequiredAsync(TestContext.CurrentContext.CancellationToken),
                Throws.TypeOf<InvalidDataException>()
            );
        }
        finally
        {
            Environment.SetEnvironmentVariable("SHARPPROOF_CONTAINER", container);
            Environment.SetEnvironmentVariable("SHARPPROOF_NATIVE_ROOT", nativeRoot);
        }
    }

    private sealed class Payload : IDisposable
    {
        private readonly string root = Path.Combine(Path.GetTempPath(), "SharpProof.LinuxHost." + Guid.NewGuid().ToString("N"));
        internal string NativePath { get; }
        internal string ManagedPath { get; }
        internal string NativeDigest { get; }
        internal string Catalog;
        internal LinuxHostContract Contract { get; }

        internal static async Task<Payload> CreateAsync(
            Architecture architecture = Architecture.X64,
            ImmutableArray<byte>? nativeBytes = null,
            Func<FileStream, IntPtr>? loadVerified = null,
            bool musl = false
        )
        {
            var nativeImage = nativeBytes ?? Encoding.UTF8.GetBytes("native payload").ToImmutableArray();
            if (nativeImage.IsDefault)
            {
                throw new ArgumentNullException(nameof(nativeBytes));
            }
            var managedBytes = Encoding.UTF8.GetBytes("managed payload").ToImmutableArray();
            var payload = new Payload(architecture, nativeImage, managedBytes, loadVerified, musl);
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
            Func<FileStream, IntPtr>? loadVerified,
            bool musl
        )
        {
            var rid = (architecture, musl) switch
            {
                (Architecture.Arm64, true) => "linux-musl-arm64",
                (Architecture.Arm64, false) => "linux-arm64",
                (_, true) => "linux-musl-x64",
                _ => "linux-x64",
            };
            NativePath = Path.Combine(root, "tools", "native", rid, "libz3.so");
            ManagedPath = Path.Combine(root, "tools", "net10", "Microsoft.Z3.dll");
            Directory.CreateDirectory(Path.GetDirectoryName(NativePath)!);
            Directory.CreateDirectory(Path.GetDirectoryName(ManagedPath)!);
            NativeDigest = Convert.ToHexStringLower(SHA256.HashData(nativeImage.AsSpan()));
            var pin = new { libraryBytes = nativeImage.Length, librarySha256 = NativeDigest };
            Catalog = JsonSerializer.Serialize(
                new
                {
                    z3 = new
                    {
                        version = "4.12.2",
                        libraryBytes = pin.libraryBytes,
                        librarySha256 = pin.librarySha256,
                        managedAssemblyBytes = managedBytes.Length,
                        managedAssemblySha256 = Convert.ToHexStringLower(SHA256.HashData(managedBytes.AsSpan())),
                        linuxArm64 = pin,
                        linuxMuslX64 = pin,
                        linuxMuslArm64 = pin,
                    },
                    support = new { verifierPackageId = "SharpProof.Verifier" },
                }
            );
            Contract = new LinuxHostContract(
                true,
                architecture,
                architecture,
                Path.Combine(root, "tools", "net10", "SharpProof.Host.dll"),
                () => new MemoryStream(Encoding.UTF8.GetBytes(Catalog)),
                rid,
                loadVerified
            );
        }

        public void Dispose()
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
