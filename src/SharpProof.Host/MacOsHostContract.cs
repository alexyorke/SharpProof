using System.Runtime.InteropServices;

namespace SharpProof.Host;

internal sealed class MacOsHostContract : PosixHostContract
{
    internal static MacOsHostContract Current { get; } = new();

    internal MacOsHostContract(
        bool? isMacOs = null,
        Architecture? hostArchitecture = null,
        Architecture? processArchitecture = null,
        string? assemblyLocation = null,
        Func<Stream?>? openToolchain = null,
        Func<string, IntPtr>? loadLibrary = null)
        : base("macOS", "libz3.dylib", isMacOs, OperatingSystem.IsMacOS,
            hostArchitecture, processArchitecture, assemblyLocation, openToolchain,
            static (root, rid) => root.GetProperty("macos").GetProperty(rid == "osx-arm64" ? "arm64" : "x64"),
            "osx-x64", "osx-arm64",
            (stream, contract, cancellationToken) => ContainerContract.LoadPosixSnapshotAsync(
                stream, contract, "libz3.dylib", "macOS", loadLibrary ?? NativeLibrary.Load, cancellationToken))
    {
    }
}
