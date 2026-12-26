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

    internal ContainerContractInfo ValidateRequired()
    {
        var rid = RequireRuntimeIdentifier();
        using var catalog = ReadToolchain();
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

    internal string ResolveZ3LibraryRequired()
    {
        var contract = ValidateRequired();
        var (tools, runtimeFolder) = GetPackageToolsDirectory();
        var library = Path.GetFullPath(Path.Combine(tools, "native", contract.Platform, "libz3.so"));
        using var verifiedNative = NativePayloadCache.OpenVerifiedNativeLibrary(
            library,
            contract.Z3LibraryBytes,
            contract.Z3LibrarySha256,
            missingMessage: "The SharpProof FreeBSD Z3 native payload is missing.",
            digestMismatchMessage: "The SharpProof FreeBSD Z3 native payload does not match its pinned digest.");
        using var catalog = ReadToolchain();
        var managedPin = ReadPin(catalog.RootElement.GetProperty("z3"), "managedAssemblyBytes", "managedAssemblySha256");
        ValidatePayload(PackageAssemblyResolver.ResolveManagedZ3Path(tools, runtimeFolder), managedPin, "managed");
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
#if NET7_0_OR_GREATER
        var directory = Directory.CreateTempSubdirectory("sharpproof-native-");
#else
        var directory = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "sharpproof-native-" + Guid.NewGuid().ToString("N")));
#endif
        var snapshot = Path.Combine(directory.FullName, "libz3.so");
        try
        {
            using (var source = new FileStream(library, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var destination = new FileStream(snapshot, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                source.CopyTo(destination);
                destination.Flush(flushToDisk: true);
            }
            ValidatePayload(snapshot, (contract.Z3LibraryBytes, contract.Z3LibrarySha256), "native");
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

    private static void ValidatePayload(string path, (long Bytes, string Sha256) pin, string kind)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var sha = SHA256.Create();
            if (stream.Length != pin.Bytes ||
                !string.Equals(Convert.ToHexString(sha.ComputeHash(stream)), pin.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException("The SharpProof FreeBSD Z3 " + kind + " payload does not match its pinned digest.");
            }
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            throw new InvalidDataException("The SharpProof FreeBSD Z3 " + kind + " payload is missing.", exception);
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
        return typeof(FreeBsdHostContract).Assembly.GetManifestResourceStream(EmbeddedToolchainName);
    }
}
