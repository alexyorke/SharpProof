using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;

namespace SharpProof.Host;

internal sealed class MacOsHostContract
{
    private const string EmbeddedToolchainName = "SharpProof.Host.toolchain.json";
    private readonly bool isMacOs;
    private readonly Architecture hostArchitecture;
    private readonly Architecture processArchitecture;
    private readonly string assemblyLocation;
    private readonly Func<Stream?> openToolchain;
    private readonly Func<string, IntPtr> loadLibrary;

    internal static MacOsHostContract Current { get; } = new();

    internal MacOsHostContract(
        bool? isMacOs = null,
        Architecture? hostArchitecture = null,
        Architecture? processArchitecture = null,
        string? assemblyLocation = null,
        Func<Stream?>? openToolchain = null,
        Func<string, IntPtr>? loadLibrary = null)
    {
        this.isMacOs = isMacOs ?? OperatingSystem.IsMacOS();
        this.hostArchitecture = hostArchitecture ?? RuntimeInformation.OSArchitecture;
        this.processArchitecture = processArchitecture ?? RuntimeInformation.ProcessArchitecture;
        this.assemblyLocation = assemblyLocation ?? typeof(MacOsHostContract).Assembly.Location;
        this.openToolchain = openToolchain ?? OpenEmbeddedToolchain;
        this.loadLibrary = loadLibrary ?? NativeLibrary.Load;
    }

    internal async Task<ContainerContractInfo> ValidateRequiredAsync(CancellationToken cancellationToken = default)
    {
        var rid = RequireRuntimeIdentifier();
        using var catalog = await ReadToolchainAsync(cancellationToken).ConfigureAwait(false);
        var root = catalog.RootElement;
        var z3 = root.GetProperty("z3");
        var mac = root.GetProperty("macos").GetProperty(rid == "osx-arm64" ? "arm64" : "x64");
        return new ContainerContractInfo(
            1,
            rid,
            "host",
            z3.GetProperty("version").GetString()!,
            mac.GetProperty("libraryBytes").GetInt64(),
            mac.GetProperty("librarySha256").GetString()!,
            root.GetProperty("support").GetProperty("verifierPackageId").GetString()!);
    }

    internal async Task<string> ResolveZ3LibraryRequiredAsync(CancellationToken cancellationToken = default)
    {
        var contract = await ValidateRequiredAsync(cancellationToken).ConfigureAwait(false);
        var (tools, runtimeFolder) = GetPackageToolsDirectory();
        var library = Path.GetFullPath(Path.Combine(tools, "native", contract.Platform, "libz3.dylib"));
        await using var verifiedNative = await NativePayloadCache.OpenVerifiedNativeLibraryAsync(
            library,
            contract.Z3LibraryBytes,
            contract.Z3LibrarySha256,
            missingMessage: "The SharpProof macOS Z3 native payload is missing.",
            digestMismatchMessage: "The SharpProof macOS Z3 native payload does not match its pinned digest.",
            cancellationToken: cancellationToken).ConfigureAwait(false);
        using var catalog = await ReadToolchainAsync(cancellationToken).ConfigureAwait(false);
        var managed = catalog.RootElement.GetProperty("z3");
        await ValidatePayloadAsync(
            PackageAssemblyResolver.ResolveManagedZ3Path(tools, runtimeFolder),
            managed.GetProperty("managedAssemblyBytes").GetInt64(),
            managed.GetProperty("managedAssemblySha256").GetString()!,
            "managed",
            cancellationToken).ConfigureAwait(false);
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
        // Load a private snapshot, not the package pathname that another restore
        // may replace after validation. Revalidate the copied bytes before dyld
        // sees them, then remove the name once the image has been mapped.
        var directory = NativeStagingDirectory.CreateSubdirectory();
        var snapshot = Path.Combine(directory.FullName, "libz3.dylib");
        try
        {
            await using (var source = new FileStream(library, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.Asynchronous | FileOptions.SequentialScan))
            await using (var destination = new FileStream(snapshot, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, FileOptions.Asynchronous))
            {
                _ = source.Length == contract.Z3LibraryBytes
                    ? true : throw new InvalidDataException("The SharpProof macOS Z3 native payload does not match its pinned length.");
                var remaining = contract.Z3LibraryBytes;
                var buffer = new byte[81920];
                int count;
                while (remaining > 0 && (count = await source.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, remaining)), cancellationToken).ConfigureAwait(false)) != 0)
                {
                    await destination.WriteAsync(buffer.AsMemory(0, count), cancellationToken).ConfigureAwait(false);
                    remaining -= count;
                }
                // Neither shorter nor longer than the pinned length.
                var trailing = new byte[1];
                _ = remaining == 0 && await source.ReadAsync(trailing, cancellationToken).ConfigureAwait(false) == 0
                    ? true : throw new InvalidDataException("The SharpProof macOS Z3 native payload changed during capture.");
                await destination.FlushAsync(cancellationToken).ConfigureAwait(false);
                destination.Flush(flushToDisk: true);
            }
            await ValidatePayloadAsync(snapshot, contract.Z3LibraryBytes, contract.Z3LibrarySha256, "native", cancellationToken).ConfigureAwait(false);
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
        if (!isMacOs || hostArchitecture != processArchitecture)
        {
            throw new PlatformNotSupportedException(
                "SharpProof native macOS verification requires matching host and process architecture.");
        }
        return processArchitecture switch
        {
            Architecture.Arm64 => "osx-arm64",
            Architecture.X64 => "osx-x64",
            _ => throw new PlatformNotSupportedException(
                "SharpProof native macOS verification requires ARM64 or x64.")
        };
    }

    private (string ToolsDirectory, string RuntimeFolder) GetPackageToolsDirectory()
    {
        var assemblyDirectory = Path.GetDirectoryName(assemblyLocation) ??
            throw new InvalidDataException("The SharpProof host assembly has no package path.");
        var runtimeFolder = Path.GetFileName(assemblyDirectory);
        if (runtimeFolder is not ("net6" or "net8" or "net10") ||
            Path.GetFileName(Path.GetDirectoryName(assemblyDirectory)) != "tools")
        {
            throw new InvalidDataException("The SharpProof macOS host assembly is outside its package runtime closure.");
        }
        return (Path.GetDirectoryName(assemblyDirectory)!, runtimeFolder);
    }

    private static async Task ValidatePayloadAsync(string path, long bytes, string sha256, string kind, CancellationToken cancellationToken)
    {
        try
        {
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.Asynchronous | FileOptions.SequentialScan);
            var digest = await NativePayloadCache.ComputeSha256HexAsync(stream, cancellationToken).ConfigureAwait(false);
            if (stream.Length != bytes ||
                !string.Equals(digest, sha256,
                    StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException("The SharpProof macOS Z3 " + kind + " payload does not match its pinned digest.");
            }
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            throw new InvalidDataException("The SharpProof macOS Z3 " + kind + " payload is missing.", exception);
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
        return typeof(MacOsHostContract).Assembly.GetManifestResourceStream(EmbeddedToolchainName);
    }
}
