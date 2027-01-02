using System.Runtime.InteropServices;
using System.Text.Json;

namespace SharpProof.Host;

internal sealed class LinuxHostContract
{
    private const string PlatformName = "Linux";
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
        this.openToolchain = openToolchain ?? ContainerContract.OpenEmbeddedToolchain;
        this.loadVerifiedLibrary = loadVerifiedLibrary ?? (static stream => ContainerContract.LoadVerifiedZ3Library(stream, isWindows: false));
    }

    internal Task<ContainerContractInfo> ValidateRequiredAsync(CancellationToken cancellationToken)
    {
        var rid = RequireRuntimeIdentifier();
        return ContainerContract.ValidatePosixHostContractAsync(
            rid, PlatformName, openToolchain, root => SelectNativeElement(root, rid), cancellationToken);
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
        var (stream, _) = await OpenZ3LibraryRequiredAsync(cancellationToken).ConfigureAwait(false);
        await using (stream)
        {
            return loadVerifiedLibrary(stream);
        }
    }

    private Task<(FileStream Stream, ContainerContractInfo Contract)> OpenZ3LibraryRequiredAsync(CancellationToken cancellationToken)
    {
        var rid = RequireRuntimeIdentifier();
        return ContainerContract.OpenVerifiedPosixZ3LibraryAsync(
            rid, PlatformName, "libz3.so", assemblyLocation, openToolchain,
            root => SelectNativeElement(root, rid), cancellationToken);
    }

    private static JsonElement SelectNativeElement(JsonElement root, string rid)
    {
        var z3 = root.GetProperty("z3");
        return rid switch
        {
            "linux-arm64" => z3.GetProperty("linuxArm64"),
            "linux-musl-x64" => z3.GetProperty("linuxMuslX64"),
            "linux-musl-arm64" => z3.GetProperty("linuxMuslArm64"),
            _ => z3
        };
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
}
