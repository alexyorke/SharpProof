using System.Runtime.InteropServices;
using System.Text.Json;

namespace SharpProof.Host;

internal sealed class LinuxHostContract : PosixHostContract
{
    private const string PlatformName = "Linux";
    private readonly string runtimeIdentifier;

    internal static LinuxHostContract Current { get; } = new();

    internal LinuxHostContract(bool? isLinux = null, Architecture? hostArchitecture = null,
        Architecture? processArchitecture = null, string? assemblyLocation = null,
        Func<Stream?>? openToolchain = null, string? runtimeIdentifier = null,
        Func<FileStream, IntPtr>? loadVerifiedLibrary = null)
        : base(PlatformName, "libz3.so", isLinux, OperatingSystem.IsLinux,
            hostArchitecture, processArchitecture, assemblyLocation, openToolchain,
            static (root, rid) => SelectNativeElement(root, rid),
            "linux-x64", "linux-arm64",
            (stream, _, _) => Task.FromResult((loadVerifiedLibrary ?? DefaultLoadVerifiedLibrary)(stream)))
    {
        this.runtimeIdentifier = runtimeIdentifier ?? RuntimeInformation.RuntimeIdentifier;
    }

    private static IntPtr DefaultLoadVerifiedLibrary(FileStream stream)
    {
        return ContainerContract.LoadVerifiedZ3Library(stream, isWindows: false);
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

    protected override string RequireRuntimeIdentifier()
    {
        if (!IsOperatingSystem || HostArchitecture != ProcessArchitecture)
        {
            throw new PlatformNotSupportedException(
                "SharpProof native Linux verification requires matching host and process architecture.");
        }
        var isMusl = runtimeIdentifier.Contains("musl", StringComparison.Ordinal) ||
            runtimeIdentifier.StartsWith("alpine", StringComparison.Ordinal);
        var (glibcRid, muslRid, suffix) = ProcessArchitecture switch
        {
            Architecture.X64 => ("linux-x64", "linux-musl-x64", "-x64"),
            Architecture.Arm64 => ("linux-arm64", "linux-musl-arm64", "-arm64"),
            _ => throw new PlatformNotSupportedException("SharpProof native Linux verification requires ARM64 or x64.")
        };
        if (runtimeIdentifier.EndsWith(suffix, StringComparison.Ordinal))
        {
            if (isMusl)
            {
                return muslRid;
            }
            if (runtimeIdentifier.Count(static character => character == '-') == 1 &&
                (runtimeIdentifier.StartsWith("linux-", StringComparison.Ordinal) || runtimeIdentifier.Contains('.')))
            {
                return glibcRid;
            }
        }
        throw new PlatformNotSupportedException(
            "SharpProof native Linux verification requires the glibc or musl linux-x64/linux-arm64 runtime.");
    }
}
