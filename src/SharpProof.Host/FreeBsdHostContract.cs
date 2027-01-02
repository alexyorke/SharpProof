using System.Runtime.InteropServices;

namespace SharpProof.Host;

internal sealed class FreeBsdHostContract : PosixHostContract
{
    internal static FreeBsdHostContract Current { get; } = new();

    internal FreeBsdHostContract(
        bool? isFreeBsd = null,
        Architecture? hostArchitecture = null,
        Architecture? processArchitecture = null,
        string? assemblyLocation = null,
        Func<Stream?>? openToolchain = null,
        Func<string, IntPtr>? loadLibrary = null)
        : base("FreeBSD", "libz3.so", isFreeBsd, OperatingSystem.IsFreeBSD,
            hostArchitecture, processArchitecture, assemblyLocation, openToolchain,
            static (root, rid) => root.GetProperty("z3").GetProperty(rid == "freebsd-arm64" ? "freebsdArm64" : "freebsdX64"),
            "freebsd-x64", "freebsd-arm64",
            (stream, contract, cancellationToken) => ContainerContract.LoadPosixSnapshotAsync(
                stream, contract, "libz3.so", "FreeBSD", loadLibrary ?? NativeLibrary.Load, cancellationToken))
    {
    }
}
