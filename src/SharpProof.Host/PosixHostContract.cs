using System.Runtime.InteropServices;
using System.Text.Json;

namespace SharpProof.Host;

internal class PosixHostContract
{
    private readonly string platformName;
    private readonly string nativeLibraryName;
    private readonly string assemblyLocation;
    private readonly Func<Stream?> openToolchain;
    private readonly Func<JsonElement, string, JsonElement> selectNativeElement;
    private readonly string x64Rid;
    private readonly string arm64Rid;
    private readonly Func<FileStream, ContainerContractInfo, CancellationToken, Task<IntPtr>> loadLibrary;

    protected PosixHostContract(
        string platformName,
        string nativeLibraryName,
        bool? isOperatingSystem,
        Func<bool> detectOperatingSystem,
        Architecture? hostArchitecture,
        Architecture? processArchitecture,
        string? assemblyLocation,
        Func<Stream?>? openToolchain,
        Func<JsonElement, string, JsonElement> selectNativeElement,
        string x64Rid,
        string arm64Rid,
        Func<FileStream, ContainerContractInfo, CancellationToken, Task<IntPtr>> loadLibrary)
    {
        this.platformName = platformName;
        this.nativeLibraryName = nativeLibraryName;
        IsOperatingSystem = isOperatingSystem ?? detectOperatingSystem();
        HostArchitecture = hostArchitecture ?? RuntimeInformation.OSArchitecture;
        ProcessArchitecture = processArchitecture ?? RuntimeInformation.ProcessArchitecture;
        this.assemblyLocation = assemblyLocation ?? typeof(PosixHostContract).Assembly.Location;
        this.openToolchain = openToolchain ?? ContainerContract.OpenEmbeddedToolchain;
        this.selectNativeElement = selectNativeElement;
        this.x64Rid = x64Rid;
        this.arm64Rid = arm64Rid;
        this.loadLibrary = loadLibrary;
    }

    protected bool IsOperatingSystem { get; }
    protected Architecture HostArchitecture { get; }
    protected Architecture ProcessArchitecture { get; }

    internal Task<ContainerContractInfo> ValidateRequiredAsync(CancellationToken cancellationToken)
    {
        var rid = RequireRuntimeIdentifier();
        return ContainerContract.ValidatePosixHostContractAsync(
            rid, platformName, openToolchain, root => selectNativeElement(root, rid), cancellationToken);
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
            return await loadLibrary(stream, contract, cancellationToken).ConfigureAwait(false);
        }
    }

    private Task<(FileStream Stream, ContainerContractInfo Contract)> OpenZ3LibraryRequiredAsync(CancellationToken cancellationToken)
    {
        var rid = RequireRuntimeIdentifier();
        return ContainerContract.OpenVerifiedPosixZ3LibraryAsync(
            rid, platformName, nativeLibraryName, assemblyLocation, openToolchain,
            root => selectNativeElement(root, rid), cancellationToken);
    }

    protected virtual string RequireRuntimeIdentifier()
    {
        if (!IsOperatingSystem || HostArchitecture != ProcessArchitecture)
        {
            throw new PlatformNotSupportedException(
                $"SharpProof native {platformName} verification requires matching host and process architecture.");
        }
        return ProcessArchitecture switch
        {
            Architecture.X64 => x64Rid,
            Architecture.Arm64 => arm64Rid,
            _ => throw new PlatformNotSupportedException(
                $"SharpProof native {platformName} verification requires ARM64 or x64.")
        };
    }
}
