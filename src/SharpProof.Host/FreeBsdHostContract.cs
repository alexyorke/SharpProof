using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;

namespace SharpProof.Host;

internal sealed class FreeBsdHostContract
{
    private const string EmbeddedToolchainName = "SharpProof.Host.toolchain.json";
    private readonly bool isFreeBsd;
    private readonly Architecture hostArchitecture;
    private readonly Architecture processArchitecture;
    private readonly string assemblyLocation;
    private readonly Func<Stream?> openToolchain;
    private readonly Func<string, IntPtr> loadLibrary;

    internal static FreeBsdHostContract Current { get; } = new();

    internal FreeBsdHostContract(
        bool? isFreeBsd = null,
        Architecture? hostArchitecture = null,
        Architecture? processArchitecture = null,
        string? assemblyLocation = null,
        Func<Stream?>? openToolchain = null,
        Func<string, IntPtr>? loadLibrary = null)
    {
        this.isFreeBsd = isFreeBsd ?? OperatingSystem.IsFreeBSD();
        this.hostArchitecture = hostArchitecture ?? RuntimeInformation.OSArchitecture;
        this.processArchitecture = processArchitecture ?? RuntimeInformation.ProcessArchitecture;
        this.assemblyLocation = assemblyLocation ?? typeof(FreeBsdHostContract).Assembly.Location;
        this.openToolchain = openToolchain ?? OpenEmbeddedToolchain;
        this.loadLibrary = loadLibrary ?? NativeLibrary.Load;
    }

    internal async Task<ContainerContractInfo> ValidateRequiredAsync(CancellationToken cancellationToken = default)
    {
        var rid = RequireRuntimeIdentifier();
        using var catalog = await ReadToolchainAsync(cancellationToken).ConfigureAwait(false);
        var root = catalog.RootElement;
        var z3 = root.GetProperty("z3");
        var native = z3.GetProperty(rid == "freebsd-arm64" ? "freebsdArm64" : "freebsdX64");
        var pin = ReadPin(native, "libraryBytes", "librarySha256");
        return new ContainerContractInfo(
            1,
            rid,
            "host",
            z3.GetProperty("version").GetString()!,
            pin.Bytes,
            pin.Sha256,
            root.GetProperty("support").GetProperty("verifierPackageId").GetString()!);
    }

    internal async Task<string> ResolveZ3LibraryRequiredAsync(CancellationToken cancellationToken = default)
    {
        var contract = await ValidateRequiredAsync(cancellationToken).ConfigureAwait(false);
        var (tools, runtimeFolder) = GetPackageToolsDirectory();
        var library = Path.GetFullPath(Path.Combine(tools, "native", contract.Platform, "libz3.so"));
        await using var verifiedNative = await NativePayloadCache.OpenVerifiedNativeLibraryAsync(
            library,
            contract.Z3LibraryBytes,
            contract.Z3LibrarySha256,
            missingMessage: "The SharpProof FreeBSD Z3 native payload is missing.",
            digestMismatchMessage: "The SharpProof FreeBSD Z3 native payload does not match its pinned digest.",
            cancellationToken: cancellationToken).ConfigureAwait(false);
        using var catalog = await ReadToolchainAsync(cancellationToken).ConfigureAwait(false);
        var managedPin = ReadPin(catalog.RootElement.GetProperty("z3"), "managedAssemblyBytes", "managedAssemblySha256");
        await ValidatePayloadAsync(PackageAssemblyResolver.ResolveManagedZ3Path(tools, runtimeFolder), managedPin, "managed", cancellationToken).ConfigureAwait(false);
        return verifiedNative.Name;
    }

    internal async Task<string> GetZ3LibrarySha256RequiredAsync(CancellationToken cancellationToken = default)
    {
        _ = await ResolveZ3LibraryRequiredAsync(cancellationToken).ConfigureAwait(false);
        return (await ValidateRequiredAsync(cancellationToken).ConfigureAwait(false)).Z3LibrarySha256;
    }

    internal async Task<IntPtr> LoadZ3LibraryRequiredAsync(CancellationToken cancellationToken = default)
    {
        var library = await ResolveZ3LibraryRequiredAsync(cancellationToken).ConfigureAwait(false);
        var contract = await ValidateRequiredAsync(cancellationToken).ConfigureAwait(false);
        var directory = NativeStagingDirectory.CreateSubdirectory();
        var snapshot = Path.Combine(directory.FullName, "libz3.so");
        try
        {
            await using (var source = new FileStream(library, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.Asynchronous | FileOptions.SequentialScan))
            await using (var destination = new FileStream(snapshot, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, FileOptions.Asynchronous))
            {
                await source.CopyToAsync(destination, cancellationToken).ConfigureAwait(false);
                await destination.FlushAsync(cancellationToken).ConfigureAwait(false);
                destination.Flush(flushToDisk: true);
            }
            await ValidatePayloadAsync(snapshot, (contract.Z3LibraryBytes, contract.Z3LibrarySha256), "native", cancellationToken).ConfigureAwait(false);
#if NET7_0_OR_GREATER
            if (!OperatingSystem.IsWindows())
            { File.SetUnixFileMode(snapshot, UnixFileMode.UserRead | UnixFileMode.UserExecute); }
#endif
            return loadLibrary(snapshot);
        }
        finally
        {
            File.Delete(snapshot);
            directory.Delete();
        }
    }

    private string RequireRuntimeIdentifier()
    {
        if (!isFreeBsd || hostArchitecture != processArchitecture)
        {
            throw new PlatformNotSupportedException(
                "SharpProof native FreeBSD verification requires matching host and process architecture.");
        }
        return processArchitecture switch
        {
            Architecture.X64 => "freebsd-x64",
            Architecture.Arm64 => "freebsd-arm64",
            _ => throw new PlatformNotSupportedException(
                "SharpProof native FreeBSD verification requires ARM64 or x64.")
        };
    }

    private (string ToolsDirectory, string RuntimeFolder) GetPackageToolsDirectory()
    {
        var assemblyDirectory = Path.GetDirectoryName(assemblyLocation) ??
            throw new InvalidDataException("The SharpProof FreeBSD host assembly has no package path.");
        var runtimeFolder = Path.GetFileName(assemblyDirectory);
        if (runtimeFolder is not ("net6" or "net8" or "net10") ||
            Path.GetFileName(Path.GetDirectoryName(assemblyDirectory)) != "tools")
        {
            throw new InvalidDataException("The SharpProof FreeBSD host assembly is outside its package runtime closure.");
        }
        return (Path.GetDirectoryName(assemblyDirectory)!, runtimeFolder);
    }

    private static (long Bytes, string Sha256) ReadPin(JsonElement element, string sizeProperty, string digestProperty)
    {
        var bytes = element.GetProperty(sizeProperty).GetInt64();
        var digest = element.GetProperty(digestProperty).GetString();
        if (bytes <= 0 || digest == null || digest.Length != 64 ||
            digest.Any(static character => character is not (>= '0' and <= '9') and not (>= 'a' and <= 'f')))
        {
            throw new InvalidDataException("The SharpProof FreeBSD payload pin must contain a positive size and lowercase SHA-256 digest.");
        }
        return (bytes, digest);
    }

    private static async Task ValidatePayloadAsync(string path, (long Bytes, string Sha256) pin, string kind, CancellationToken cancellationToken)
    {
        try
        {
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.Asynchronous | FileOptions.SequentialScan);
            var digest = await NativePayloadCache.ComputeSha256HexAsync(stream, cancellationToken).ConfigureAwait(false);
            if (stream.Length != pin.Bytes ||
                !string.Equals(digest, pin.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException("The SharpProof FreeBSD Z3 " + kind + " payload does not match its pinned digest.");
            }
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            throw new InvalidDataException("The SharpProof FreeBSD Z3 " + kind + " payload is missing.", exception);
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
        return typeof(FreeBsdHostContract).Assembly.GetManifestResourceStream(EmbeddedToolchainName);
    }
}
