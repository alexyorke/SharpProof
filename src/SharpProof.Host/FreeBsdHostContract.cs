using System.Runtime.InteropServices;

namespace SharpProof.Host;

internal sealed class FreeBsdHostContract
{
    private const string PlatformName = "FreeBSD";
    private const string NativeLibraryName = "libz3.so";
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
        this.openToolchain = openToolchain ?? ContainerContract.OpenEmbeddedToolchain;
        this.loadLibrary = loadLibrary ?? NativeLibrary.Load;
    }

    internal Task<ContainerContractInfo> ValidateRequiredAsync(CancellationToken cancellationToken)
    {
        var rid = RequireRuntimeIdentifier();
        return ContainerContract.ValidatePosixHostContractAsync(
            rid, PlatformName, openToolchain,
            root => root.GetProperty("z3").GetProperty(rid == "freebsd-arm64" ? "freebsdArm64" : "freebsdX64"),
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
            root => root.GetProperty("z3").GetProperty(rid == "freebsd-arm64" ? "freebsdArm64" : "freebsdX64"),
            cancellationToken);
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
}
