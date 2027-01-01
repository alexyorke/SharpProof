using System.Runtime.InteropServices;

namespace SharpProof.Host;

internal sealed class MacOsHostContract
{
    private const string PlatformName = "macOS";
    private const string NativeLibraryName = "libz3.dylib";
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
        this.openToolchain = openToolchain ?? ContainerContract.OpenEmbeddedToolchain;
        this.loadLibrary = loadLibrary ?? NativeLibrary.Load;
    }

    internal Task<ContainerContractInfo> ValidateRequiredAsync(CancellationToken cancellationToken)
    {
        var rid = RequireRuntimeIdentifier();
        return ContainerContract.ValidatePosixHostContractAsync(
            rid, PlatformName, openToolchain,
            root => root.GetProperty("macos").GetProperty(rid == "osx-arm64" ? "arm64" : "x64"),
            cancellationToken);
    }

    internal async Task<string> ResolveZ3LibraryRequiredAsync(CancellationToken cancellationToken)
    {
        var (stream, _) = await OpenZ3LibraryRequiredAsync(cancellationToken).ConfigureAwait(false);
        await using (stream)
        {
            return stream.Name;
        }
    }

    internal async Task<string> GetZ3LibrarySha256RequiredAsync(CancellationToken cancellationToken)
    {
        var (stream, contract) = await OpenZ3LibraryRequiredAsync(cancellationToken).ConfigureAwait(false);
        await using (stream)
        {
            return contract.Z3LibrarySha256;
        }
    }

    internal async Task<IntPtr> LoadZ3LibraryRequiredAsync(CancellationToken cancellationToken)
    {
        var (stream, contract) = await OpenZ3LibraryRequiredAsync(cancellationToken).ConfigureAwait(false);
        await using (stream)
        {
            return await ContainerContract.LoadPosixSnapshotAsync(
                stream, contract, NativeLibraryName, PlatformName, loadLibrary, cancellationToken).ConfigureAwait(false);
        }
    }

    private Task<(FileStream Stream, ContainerContractInfo Contract)> OpenZ3LibraryRequiredAsync(CancellationToken cancellationToken)
    {
        var rid = RequireRuntimeIdentifier();
        return ContainerContract.OpenVerifiedPosixZ3LibraryAsync(
            rid, PlatformName, NativeLibraryName, assemblyLocation, openToolchain,
            root => root.GetProperty("macos").GetProperty(rid == "osx-arm64" ? "arm64" : "x64"),
            cancellationToken);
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
}
