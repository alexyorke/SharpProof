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

    internal ContainerContractInfo ValidateRequired()
    {
        var rid = RequireRuntimeIdentifier();
        using var catalog = ReadToolchain();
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

    internal string ResolveZ3LibraryRequired()
    {
        var contract = ValidateRequired();
        var (tools, runtimeFolder) = GetPackageToolsDirectory();
        var library = Path.GetFullPath(Path.Combine(tools, "native", contract.Platform, "libz3.dylib"));
        using var verifiedNative = NativePayloadCache.OpenVerifiedNativeLibrary(
            library,
            contract.Z3LibraryBytes,
            contract.Z3LibrarySha256,
            missingMessage: "The SharpProof macOS Z3 native payload is missing.",
            digestMismatchMessage: "The SharpProof macOS Z3 native payload does not match its pinned digest.");
        using var catalog = ReadToolchain();
        var managed = catalog.RootElement.GetProperty("z3");
        ValidatePayload(
            PackageAssemblyResolver.ResolveManagedZ3Path(tools, runtimeFolder),
            managed.GetProperty("managedAssemblyBytes").GetInt64(),
            managed.GetProperty("managedAssemblySha256").GetString()!,
            "managed");
        return verifiedNative.Name;
    }

    internal string GetZ3LibrarySha256Required()
    {
        _ = ResolveZ3LibraryRequired();
        return ValidateRequired().Z3LibrarySha256;
    }

    internal IntPtr LoadZ3LibraryRequired()
    {
        var library = ResolveZ3LibraryRequired();
        var contract = ValidateRequired();
        // Load a private snapshot, not the package pathname that another restore
        // may replace after validation. Revalidate the copied bytes before dyld
        // sees them, then remove the name once the image has been mapped.
#if NET7_0_OR_GREATER
        var directory = Directory.CreateTempSubdirectory("sharpproof-native-");
#else
        var directory = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "sharpproof-native-" + Guid.NewGuid().ToString("N")));
#endif
        var snapshot = Path.Combine(directory.FullName, "libz3.dylib");
        try
        {
            using (var source = new FileStream(library, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var destination = new FileStream(snapshot, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                _ = source.Length == contract.Z3LibraryBytes
                    ? true : throw new InvalidDataException("The SharpProof macOS Z3 native payload does not match its pinned length.");
                var remaining = contract.Z3LibraryBytes;
                var buffer = new byte[81920];
                int count;
                while (remaining > 0 && (count = source.Read(buffer, 0, (int)Math.Min(buffer.Length, remaining))) != 0)
                {
                    destination.Write(buffer, 0, count);
                    remaining -= count;
                }
                // Neither shorter nor longer than the pinned length.
                _ = remaining == 0 && source.ReadByte() == -1
                    ? true : throw new InvalidDataException("The SharpProof macOS Z3 native payload changed during capture.");
                destination.Flush(flushToDisk: true);
            }
            ValidatePayload(snapshot, contract.Z3LibraryBytes, contract.Z3LibrarySha256, "native");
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

    private static void ValidatePayload(string path, long bytes, string sha256, string kind)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var sha = SHA256.Create();
            if (stream.Length != bytes ||
                !string.Equals(Convert.ToHexString(sha.ComputeHash(stream)), sha256,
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

    private JsonDocument ReadToolchain()
    {
        using var stream = openToolchain() ??
            throw new InvalidDataException("The SharpProof host assembly has no embedded toolchain contract.");
        return JsonDocument.Parse(stream);
    }

    private static Stream? OpenEmbeddedToolchain()
    {
        return typeof(MacOsHostContract).Assembly.GetManifestResourceStream(EmbeddedToolchainName);
    }
}
