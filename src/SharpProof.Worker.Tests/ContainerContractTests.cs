using System.Collections.Immutable;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using NUnit.Framework;
using SharpProof.Host;

namespace SharpProof.Worker.Test;

[TestFixture]
[NonParallelizable]
[Platform("Linux")]
public sealed class ContainerContractTests
{
    [TestCase(false, Architecture.X64)]
    [TestCase(true, Architecture.Arm64)]
    public void NonCanonicalPlatformsAreRejectedBeforeContractValidation(bool isLinux, Architecture architecture)
    {
        var exception = Assert.Throws<PlatformNotSupportedException>(
            () => ContainerContract.RequireCanonicalPlatform(isLinux, architecture)
        );
        Assert.That(exception!.Message, Does.Contain("Linux amd64"));
    }

    [Test]
    public void CanonicalPlatformPassesBothNativeGuards()
    {
        Assert.DoesNotThrow(() => ContainerContract.RequireCanonicalPlatform(true, Architecture.X64));
        Assert.DoesNotThrow(() => ContainerContract.RequireLinuxZ3Loader(true));
        Assert.Throws<PlatformNotSupportedException>(() => ContainerContract.RequireLinuxZ3Loader(false));
    }

    [TestCase(Architecture.X64, "win-x64", "windows")]
    [TestCase(Architecture.Arm64, "win-arm64", "windowsArm64")]
    [TestCase(Architecture.X86, "win-x86", "windowsX86")]
    public async Task WindowsContractUsesEmbeddedPinnedDllIdentity(Architecture architecture, string rid, string pinProperty)
    {
        ArgumentNullException.ThrowIfNull(rid);
        ArgumentNullException.ThrowIfNull(pinProperty);

        await using var stream = typeof(ContainerContract).Assembly.GetManifestResourceStream("SharpProof.Host.toolchain.json");

        Assert.That(stream, Is.Not.Null);

        using var catalog = await JsonDocument.ParseAsync(stream!, cancellationToken: TestContext.CurrentContext.CancellationToken);
        var z3 = catalog.RootElement.GetProperty("z3");
        var pin = z3.GetProperty(pinProperty);
        var contract = await ContainerContract.ValidateWindowsRequiredAsync(architecture, TestContext.CurrentContext.CancellationToken);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(contract.Platform, Is.EqualTo(rid));
            Assert.That(contract.Z3Version, Is.EqualTo(z3.GetProperty("version").GetString()));
            Assert.That(contract.Z3LibraryBytes, Is.GreaterThan(0));
            Assert.That(contract.Z3LibraryBytes, Is.EqualTo(pin.GetProperty("libraryBytes").GetInt64()));
            Assert.That(contract.Z3LibrarySha256, Does.Match("^[0-9a-f]{64}$"));
            Assert.That(contract.Z3LibrarySha256, Is.EqualTo(pin.GetProperty("librarySha256").GetString()));
        }
        await Assert.ThatAsync(
            async () => await ContainerContract.ValidateWindowsRequiredAsync(Architecture.Arm, TestContext.CurrentContext.CancellationToken),
            Throws.TypeOf<PlatformNotSupportedException>()
        );
    }

    [Test]
    public async Task HostValidationSupportsWindowsX86Wow64AndFreeBsd()
    {
        Assert.That(
            (await ContainerContract.ValidateHostRequiredAsync(true, false, Architecture.X64, Architecture.X86, TestContext.CurrentContext.CancellationToken)).Platform,
            Is.EqualTo("win-x86")
        );
        Assert.That(
            (await ContainerContract.ValidateHostRequiredAsync(true, false, Architecture.X86, Architecture.X86, TestContext.CurrentContext.CancellationToken)).Platform,
            Is.EqualTo("win-x86")
        );
        Assert.That(
            (await ContainerContract.ValidateHostRequiredAsync(false, false, true, Architecture.X64, Architecture.X64, TestContext.CurrentContext.CancellationToken)).Platform,
            Is.EqualTo("freebsd-x64")
        );
        Assert.That(
            (await ContainerContract.ValidateHostRequiredAsync(false, false, true, Architecture.Arm64, Architecture.Arm64, TestContext.CurrentContext.CancellationToken)).Platform,
            Is.EqualTo("freebsd-arm64")
        );
    }

    [Test]
    public async Task OpenedContractStreamEnforcesTheActualByteLimit()
    {
        var parseOpenedStream = typeof(ContainerContract).GetMethod(
            "ReadBoundedJsonAsync",
            BindingFlags.NonPublic | BindingFlags.Static,
            binder: null,
            [typeof(Stream), typeof(CancellationToken)],
            modifiers: null
        );

        Assert.That(parseOpenedStream, Is.Not.Null, "The size bound must be applied to the opened file descriptor.");

        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(new string(' ', 16 * 1024) + "{}"));

        await Assert.ThatAsync(
            async () => await (Task<JsonDocument>)parseOpenedStream!.Invoke(null, [stream, TestContext.CurrentContext.CancellationToken])!,
            Throws.TypeOf<InvalidDataException>().With.Message.Contains("invalid size")
        );
    }

    [Test]
    public void EmbeddedToolchainDigestMustBeLowercaseSha256()
    {
        var requireDigest = typeof(ContainerContract).GetMethod("RequireSha256", BindingFlags.NonPublic | BindingFlags.Static);

        Assert.That(requireDigest, Is.Not.Null);

        using var invalid = JsonDocument.Parse("{\"librarySha256\":\"" + new string('g', 64) + "\"}");

        var exception = Assert.Throws<TargetInvocationException>(
            () => requireDigest!.Invoke(null, [invalid.RootElement, "librarySha256"])
        );
        Assert.That(exception!.InnerException, Is.TypeOf<InvalidDataException>());

        using var valid = JsonDocument.Parse("{\"librarySha256\":\"" + new string('a', 64) + "\"}");

        Assert.That(requireDigest!.Invoke(null, [valid.RootElement, "librarySha256"]), Is.EqualTo(new string('a', 64)));
    }

    [Test]
    public async Task RequiredContractNormalizesMalformedJsonAsInvalidData()
    {
        await AssertInvalidContractPayloadAsync("{");
    }

    [Test]
    public async Task RequiredContractNormalizesNonObjectJsonAsInvalidData()
    {
        await AssertInvalidContractPayloadAsync("[]");
    }

    [Test]
    public async Task RequiredContractRejectsMissingAndMalformedMarkers()
    {
        Assert.That(RuntimeInformation.ProcessArchitecture, Is.EqualTo(Architecture.X64));

        var originalContainer = Environment.GetEnvironmentVariable("SHARPPROOF_CONTAINER");
        var originalContract = Environment.GetEnvironmentVariable("SHARPPROOF_CONTAINER_CONTRACT");
        var canonicalContract = string.IsNullOrWhiteSpace(originalContract) ? "/etc/sharpproof/container-contract.json" : originalContract;
        var canonicalJson = await File.ReadAllTextAsync(canonicalContract, TestContext.CurrentContext.CancellationToken);
        using var temporaryDirectory = new TempDirectory("SharpProof.ContainerContract.");
        var root = temporaryDirectory.FullName;

        try
        {
            Environment.SetEnvironmentVariable("SHARPPROOF_CONTAINER", "0");
            Assert.That((await ContainerContract.ValidateRequiredAsync(TestContext.CurrentContext.CancellationToken)).Platform, Is.EqualTo("linux-x64"));
            await Assert.ThatAsync(
                async () => await ContainerContract.ValidateCanonicalContainerRequiredAsync(TestContext.CurrentContext.CancellationToken),
                Throws.TypeOf<PlatformNotSupportedException>()
            );

            Environment.SetEnvironmentVariable("SHARPPROOF_CONTAINER", "1");
            Environment.SetEnvironmentVariable("SHARPPROOF_CONTAINER_CONTRACT", Path.Combine(root, "missing.json"));
            await Assert.ThatAsync(
                async () => await ContainerContract.ValidateRequiredAsync(TestContext.CurrentContext.CancellationToken),
                Throws.TypeOf<InvalidDataException>()
            );

            var candidate = Path.Combine(root, "contract.json");
            await File.WriteAllTextAsync(candidate, string.Empty, TestContext.CurrentContext.CancellationToken);
            Environment.SetEnvironmentVariable("SHARPPROOF_CONTAINER_CONTRACT", candidate);
            await Assert.ThatAsync(
                async () => await ContainerContract.ValidateRequiredAsync(TestContext.CurrentContext.CancellationToken),
                Throws.TypeOf<InvalidDataException>()
            );

            var mutations = ImmutableArray.Create<Action<JsonObject>>(
                contract =>
                {
                    ArgumentNullException.ThrowIfNull(contract);
                    contract["schemaVersion"] = "1";
                },
                contract =>
                {
                    ArgumentNullException.ThrowIfNull(contract);
                    contract["schemaVersion"] = 1;
                },
                contract =>
                {
                    ArgumentNullException.ThrowIfNull(contract);
                    contract["schemaVersion"] = JsonNode.Parse("2147483648");
                },
                contract =>
                {
                    ArgumentNullException.ThrowIfNull(contract);
                    contract["schemaVersion"] = 2;
                },
                contract =>
                {
                    ArgumentNullException.ThrowIfNull(contract);
                    contract["powershellArchiveSha256"] = new string('0', 64);
                },
                contract =>
                {
                    ArgumentNullException.ThrowIfNull(contract);
                    contract["z3LibraryBytes"] = "invalid";
                },
                contract =>
                {
                    ArgumentNullException.ThrowIfNull(contract);
                    contract["z3LibraryBytes"] = JsonNode.Parse("9223372036854775808");
                },
                contract =>
                {
                    ArgumentNullException.ThrowIfNull(contract);
                    contract["z3LibraryBytes"] = contract["z3LibraryBytes"]!.GetValue<long>() + 1;
                },
                contract =>
                {
                    ArgumentNullException.ThrowIfNull(contract);
                    contract["z3LibrarySha256"] = new string('0', 64);
                },
                contract =>
                {
                    ArgumentNullException.ThrowIfNull(contract);
                    contract["platform"] = " ";
                },
                contract =>
                {
                    ArgumentNullException.ThrowIfNull(contract);
                    contract["platform"] = "linux/arm64";
                },
                contract =>
                {
                    ArgumentNullException.ThrowIfNull(contract);
                    contract.Remove("dotnetTestRuntimeVersion");
                }
            );
            foreach (var mutate in mutations)
            {
                var contract = JsonNode.Parse(canonicalJson)!.AsObject();
                mutate(contract);
                await File.WriteAllTextAsync(candidate, contract.ToJsonString(), TestContext.CurrentContext.CancellationToken);
                await Assert.ThatAsync(
                    async () => await ContainerContract.ValidateRequiredAsync(TestContext.CurrentContext.CancellationToken),
                    Throws.TypeOf<InvalidDataException>()
                );
            }

            await File.WriteAllTextAsync(
                candidate,
                canonicalJson.TrimEnd('}', '\n', '\r') + ",\"unexpected\":true}",
                TestContext.CurrentContext.CancellationToken
            );
            await Assert.ThatAsync(
                async () => await ContainerContract.ValidateRequiredAsync(TestContext.CurrentContext.CancellationToken),
                Throws.TypeOf<InvalidDataException>()
            );

            Environment.SetEnvironmentVariable("SHARPPROOF_CONTAINER_CONTRACT", null);
            Assert.That(await ContainerContract.ValidateRequiredAsync(TestContext.CurrentContext.CancellationToken), Is.Not.Null);
        }
        finally
        {
            Environment.SetEnvironmentVariable("SHARPPROOF_CONTAINER", originalContainer);
            Environment.SetEnvironmentVariable("SHARPPROOF_CONTAINER_CONTRACT", originalContract);
        }
    }

    [Test]
    public async Task Z3PayloadUsesTheDefaultRootAndRejectsTheWrongSize()
    {
        var originalRoot = Environment.GetEnvironmentVariable("SHARPPROOF_NATIVE_ROOT");
        using var temporaryDirectory = new TempDirectory("SharpProof.ContainerContract.");
        var root = temporaryDirectory.FullName;

        try
        {
            Environment.SetEnvironmentVariable("SHARPPROOF_NATIVE_ROOT", null);
            var canonicalLibrary = await ContainerContract.ResolveZ3LibraryRequiredAsync(TestContext.CurrentContext.CancellationToken);
            Assert.That(File.Exists(canonicalLibrary), Is.True);

            Environment.SetEnvironmentVariable("SHARPPROOF_NATIVE_ROOT", root);
            await Assert.ThatAsync(
                async () => await ContainerContract.ResolveZ3LibraryRequiredAsync(TestContext.CurrentContext.CancellationToken),
                Throws.TypeOf<InvalidDataException>()
            );

            var contract = await ContainerContract.ValidateRequiredAsync(TestContext.CurrentContext.CancellationToken);
            Assert.That(contract.ContractVersion, Is.Positive);
            var library = Path.Combine(root, "z3", contract.Z3Version, "linux-x64", "libz3.so");
            Directory.CreateDirectory(Path.GetDirectoryName(library)!);
            await Assert.ThatAsync(
                async () => await ContainerContract.ResolveZ3LibraryRequiredAsync(TestContext.CurrentContext.CancellationToken),
                Throws.TypeOf<InvalidDataException>().With.InnerException.TypeOf<FileNotFoundException>()
            );
            await File.WriteAllTextAsync(library, string.Empty, TestContext.CurrentContext.CancellationToken);
            await Assert.ThatAsync(
                async () => await ContainerContract.ResolveZ3LibraryRequiredAsync(TestContext.CurrentContext.CancellationToken),
                Throws.TypeOf<InvalidDataException>()
            );

            File.Copy(canonicalLibrary, library, overwrite: true);
            await using (var stream = new FileStream(library, FileMode.Open, FileAccess.ReadWrite, FileShare.Read, 4096, FileOptions.Asynchronous))
            {
                var buffer = new byte[1];
                await stream.ReadExactlyAsync(buffer, TestContext.CurrentContext.CancellationToken);
                stream.Position = 0;
                buffer[0] ^= 0xff;
                await stream.WriteAsync(buffer, TestContext.CurrentContext.CancellationToken);
            }
            Assert.That(new FileInfo(library).Length, Is.EqualTo(contract.Z3LibraryBytes));
            await Assert.ThatAsync(
                async () => await ContainerContract.ResolveZ3LibraryRequiredAsync(TestContext.CurrentContext.CancellationToken),
                Throws.TypeOf<InvalidDataException>()
            );
        }
        finally
        {
            Environment.SetEnvironmentVariable("SHARPPROOF_NATIVE_ROOT", originalRoot);
        }
    }

    private static async Task AssertInvalidContractPayloadAsync(string payload)
    {
        ArgumentNullException.ThrowIfNull(payload);
        var originalContainer = Environment.GetEnvironmentVariable("SHARPPROOF_CONTAINER");
        var originalContract = Environment.GetEnvironmentVariable("SHARPPROOF_CONTAINER_CONTRACT");
        using var temporaryDirectory = new TempDirectory("SharpProof.ContainerContract.");
        var root = temporaryDirectory.FullName;
        var candidate = Path.Combine(root, "contract.json");

        try
        {
            await File.WriteAllTextAsync(candidate, payload, TestContext.CurrentContext.CancellationToken);
            Environment.SetEnvironmentVariable("SHARPPROOF_CONTAINER", "1");
            Environment.SetEnvironmentVariable("SHARPPROOF_CONTAINER_CONTRACT", candidate);

            await Assert.ThatAsync(
                async () => await ContainerContract.ValidateRequiredAsync(TestContext.CurrentContext.CancellationToken),
                Throws.TypeOf<InvalidDataException>().With.Message.StartsWith("The SharpProof container contract")
            );
        }
        finally
        {
            Environment.SetEnvironmentVariable("SHARPPROOF_CONTAINER", originalContainer);
            Environment.SetEnvironmentVariable("SHARPPROOF_CONTAINER_CONTRACT", originalContract);
        }
    }
}
