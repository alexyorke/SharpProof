using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;

namespace SharpProof.Host;

internal sealed class LinuxHostContract
{
    private readonly bool isLinux;
    private readonly Architecture hostArchitecture;
    private readonly Architecture processArchitecture;
    private readonly string runtimeIdentifier;
    private readonly string assemblyLocation;
    private readonly Func<Stream?> openToolchain;
    private readonly Func<FileStream, IntPtr> loadVerifiedLibrary;

    internal static LinuxHostContract Current { get; } = new();

    internal LinuxHostContract(bool? isLinux = null, Architecture? hostArchitecture = null,
        Architecture? processArchitecture = null, string? assemblyLocation = null,
        Func<Stream?>? openToolchain = null, string? runtimeIdentifier = null,
        Func<FileStream, IntPtr>? loadVerifiedLibrary = null)
    {
        this.isLinux = isLinux ?? OperatingSystem.IsLinux();
        this.hostArchitecture = hostArchitecture ?? RuntimeInformation.OSArchitecture;
        this.processArchitecture = processArchitecture ?? RuntimeInformation.ProcessArchitecture;
        this.runtimeIdentifier = runtimeIdentifier ?? RuntimeInformation.RuntimeIdentifier;
        this.assemblyLocation = assemblyLocation ?? typeof(LinuxHostContract).Assembly.Location;
        this.openToolchain = openToolchain ?? OpenEmbeddedToolchain;
        this.loadVerifiedLibrary = loadVerifiedLibrary ?? LoadVerifiedLibrary;
    }

    internal async Task<ContainerContractInfo> ValidateRequiredAsync(CancellationToken cancellationToken = default)
    {
        var rid = RequireRuntimeIdentifier();
        using var catalog = await ReadToolchainAsync(cancellationToken).ConfigureAwait(false);
        var root = catalog.RootElement;
        var z3 = root.GetProperty("z3");
        var native = rid switch
        {
            "linux-arm64" => z3.GetProperty("linuxArm64"),
            "linux-musl-x64" => z3.GetProperty("linuxMuslX64"),
            "linux-musl-arm64" => z3.GetProperty("linuxMuslArm64"),
            _ => z3
        };
        var pin = ReadPin(native, "libraryBytes", "librarySha256");
        return new ContainerContractInfo(1, rid, "host", z3.GetProperty("version").GetString()!,
            pin.Bytes, pin.Sha256, root.GetProperty("support").GetProperty("verifierPackageId").GetString()!);
    }

    internal async Task<string> ResolveZ3LibraryRequiredAsync(CancellationToken cancellationToken = default)
    {
        await using var stream = await OpenZ3LibraryRequiredAsync(cancellationToken).ConfigureAwait(false);
        return stream.Name;
    }

    internal async Task<string> GetZ3LibrarySha256RequiredAsync(CancellationToken cancellationToken = default)
    {
        await using var stream = await OpenZ3LibraryRequiredAsync(cancellationToken).ConfigureAwait(false);
        return (await ValidateRequiredAsync(cancellationToken).ConfigureAwait(false)).Z3LibrarySha256;
    }

    internal async Task<IntPtr> LoadZ3LibraryRequiredAsync(CancellationToken cancellationToken = default)
    {
        await using var stream = await OpenZ3LibraryRequiredAsync(cancellationToken).ConfigureAwait(false);
        return loadVerifiedLibrary(stream);
    }

    private async Task<FileStream> OpenZ3LibraryRequiredAsync(CancellationToken cancellationToken)
    {
        var contract = await ValidateRequiredAsync(cancellationToken).ConfigureAwait(false);
        var (tools, runtimeFolder) = GetPackageToolsDirectory();
        using var catalog = await ReadToolchainAsync(cancellationToken).ConfigureAwait(false);
        var managedPin = ReadPin(catalog.RootElement.GetProperty("z3"), "managedAssemblyBytes", "managedAssemblySha256");
        await using var managed = await OpenVerifiedPayloadAsync(PackageAssemblyResolver.ResolveManagedZ3Path(tools, runtimeFolder), managedPin, "managed", cancellationToken).ConfigureAwait(false);
        return await NativePayloadCache.OpenVerifiedNativeLibraryAsync(
            Path.Combine(tools, "native", contract.Platform, "libz3.so"),
            contract.Z3LibraryBytes,
            contract.Z3LibrarySha256,
            missingMessage: "The SharpProof Linux Z3 native payload is missing.",
            digestMismatchMessage: "The SharpProof Linux Z3 native payload does not match its pinned digest.",
            cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    private string RequireRuntimeIdentifier()
    {
        if (!isLinux || hostArchitecture != processArchitecture)
        {
            throw new PlatformNotSupportedException(
                "SharpProof native Linux verification requires matching host and process architecture.");
        }
        var isMusl = runtimeIdentifier.Contains("musl", StringComparison.Ordinal) ||
            runtimeIdentifier.StartsWith("alpine", StringComparison.Ordinal);
        var (glibcRid, muslRid, suffix) = processArchitecture switch
        {
            Architecture.X64 => ("linux-x64", "linux-musl-x64", "-x64"),
            Architecture.Arm64 => ("linux-arm64", "linux-musl-arm64", "-arm64"),
            _ => throw new PlatformNotSupportedException("SharpProof native Linux verification requires ARM64 or x64.")
        };
        if (runtimeIdentifier == glibcRid)
        {
            return glibcRid;
        }
        if (isMusl && (runtimeIdentifier == muslRid || runtimeIdentifier.EndsWith(suffix, StringComparison.Ordinal)))
        {
            return muslRid;
        }
        throw new PlatformNotSupportedException(
            "SharpProof native Linux verification requires the glibc or musl linux-x64/linux-arm64 runtime.");
    }

    private (string ToolsDirectory, string RuntimeFolder) GetPackageToolsDirectory()
    {
        if (!Path.IsPathFullyQualified(assemblyLocation))
        {
            throw new InvalidDataException("The SharpProof Linux host assembly has no absolute package path.");
        }
        var directory = Path.GetDirectoryName(PublicationLease.CanonicalMember(assemblyLocation))!;
        var runtimeFolder = Path.GetFileName(directory);
        if (runtimeFolder is not ("net6" or "net8" or "net10") || Path.GetFileName(Path.GetDirectoryName(directory)) != "tools")
        {
            throw new InvalidDataException("The SharpProof Linux host assembly is outside its package runtime closure.");
        }
        return (Path.GetDirectoryName(directory)!, runtimeFolder);
    }

    private static (long Bytes, string Sha256) ReadPin(JsonElement element, string sizeProperty, string digestProperty)
    {
        var bytes = element.GetProperty(sizeProperty).GetInt64();
        var digest = element.GetProperty(digestProperty).GetString();
        if (bytes <= 0 || digest == null || digest.Length != 64 ||
            digest.Any(static character => character is not (>= '0' and <= '9') and not (>= 'a' and <= 'f')))
        {
            throw new InvalidDataException("The SharpProof Linux payload pin must contain a positive size and lowercase SHA-256 digest.");
        }
        return (bytes, digest);
    }

    private static async Task<FileStream> OpenVerifiedPayloadAsync(string path, (long Bytes, string Sha256) pin, string kind, CancellationToken cancellationToken)
    {
        FileStream? stream = null;
        try
        {
            stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.Asynchronous | FileOptions.SequentialScan);
            var digest = await NativePayloadCache.ComputeSha256HexAsync(stream, cancellationToken).ConfigureAwait(false);
            if (stream.Length != pin.Bytes ||
                !string.Equals(digest, pin.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException("The SharpProof Linux Z3 " + kind + " payload does not match its pinned digest.");
            }
            stream.Position = 0;
            var verified = stream;
            stream = null;
            return verified;
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            throw new InvalidDataException("The SharpProof Linux Z3 " + kind + " payload is missing.", exception);
        }
        finally
        {
            if (stream is not null)
            {
                await stream.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private async Task<JsonDocument> ReadToolchainAsync(CancellationToken cancellationToken)
    {
        await using var stream = openToolchain() ??
            throw new InvalidDataException("The SharpProof host assembly has no embedded toolchain contract.");
        return await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    private static Stream? OpenEmbeddedToolchain()
    {
        return typeof(LinuxHostContract).Assembly.GetManifestResourceStream("SharpProof.Host.toolchain.json");
    }

    private static IntPtr LoadVerifiedLibrary(FileStream stream)
    {
        return ContainerContract.LoadVerifiedZ3Library(stream, isWindows: false);
    }
}
