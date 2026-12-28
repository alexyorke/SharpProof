using System.Collections.Immutable;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace SharpProof.Host;

internal sealed record ContainerContractInfo(
    int ContractVersion,
    string Platform,
    string DotNetSdkVersion,
    string Z3Version,
    long Z3LibraryBytes,
    string Z3LibrarySha256,
    string VerifierPackageId)
{
    public string Platform { get; init; } = Platform ?? throw new ArgumentNullException(nameof(Platform));
    public string DotNetSdkVersion { get; init; } = DotNetSdkVersion ?? throw new ArgumentNullException(nameof(DotNetSdkVersion));
    public string Z3Version { get; init; } = Z3Version ?? throw new ArgumentNullException(nameof(Z3Version));
    public string Z3LibrarySha256 { get; init; } = Z3LibrarySha256 ?? throw new ArgumentNullException(nameof(Z3LibrarySha256));
    public string VerifierPackageId { get; init; } = VerifierPackageId ?? throw new ArgumentNullException(nameof(VerifierPackageId));
}

internal static class ContainerContract
{
    private const int MaximumContractBytes = 16 * 1024;
    private const string DefaultContractPath =
        "/etc/sharpproof/container-contract.json";
    private const string EmbeddedToolchainName =
        "SharpProof.Host.toolchain.json";

    public static Task<ContainerContractInfo> ValidateRequiredAsync(CancellationToken cancellationToken = default)
    {
        return SelectHost(OperatingSystem.IsMacOS(), () => MacOsHostContract.Current.ValidateRequiredAsync(cancellationToken),
            () => ValidateHostRequiredAsync(OperatingSystem.IsWindows(), OperatingSystem.IsLinux(), OperatingSystem.IsFreeBSD(),
                RuntimeInformation.OSArchitecture, RuntimeInformation.ProcessArchitecture, cancellationToken))();
    }

    internal static Func<T> SelectHost<T>(bool isMacOs, Func<T> macOs, Func<T> container)
    {
        System.ArgumentNullException.ThrowIfNull(container);
        System.ArgumentNullException.ThrowIfNull(macOs);
        return isMacOs ? macOs : container;
    }

    internal static Task<ContainerContractInfo> ValidateHostRequiredAsync(
        bool isWindows, bool isLinux, Architecture osArchitecture, Architecture processArchitecture, CancellationToken cancellationToken = default)
    {
        return ValidateHostRequiredAsync(isWindows, isLinux, isFreeBsd: false, osArchitecture, processArchitecture, cancellationToken);
    }

    internal static Task<ContainerContractInfo> ValidateHostRequiredAsync(
        bool isWindows, bool isLinux, bool isFreeBsd, Architecture osArchitecture, Architecture processArchitecture, CancellationToken cancellationToken = default)
    {
        if (isWindows)
        {
            var matchingArch = osArchitecture == processArchitecture &&
                osArchitecture is Architecture.X64 or Architecture.Arm64 or Architecture.X86;
            var wow64X86 = osArchitecture == Architecture.X64 && processArchitecture == Architecture.X86;
            if (!matchingArch && !wow64X86)
            {
                throw new PlatformNotSupportedException(
                    "SharpProof native Windows verification requires matching x64, ARM64, or x86 host and process architecture (or x86 on x64).");
            }
            return ValidateWindowsRequiredAsync(processArchitecture, cancellationToken);
        }
        if (isFreeBsd)
        {
            return new FreeBsdHostContract(isFreeBsd, osArchitecture, processArchitecture).ValidateRequiredAsync(cancellationToken);
        }
        if (isLinux && IsNativeLinuxHost())
        {
            return new LinuxHostContract(isLinux, osArchitecture, processArchitecture).ValidateRequiredAsync(cancellationToken);
        }
        RequireCanonicalPlatform(isLinux, processArchitecture);
        return ValidateCanonicalContainerRequiredAsync(cancellationToken);
    }

    // Repository/container callers retain an explicit strict boundary, independent
    // of consumer native-host selection. A marker never substitutes for the JSON pins.
    internal static async Task<ContainerContractInfo> ValidateCanonicalContainerRequiredAsync(CancellationToken cancellationToken = default)
    {
        RequireCanonicalPlatform(OperatingSystem.IsLinux(), RuntimeInformation.ProcessArchitecture);
        if (!string.Equals(
                Environment.GetEnvironmentVariable(HostEnvironmentVariables.Container),
                "1",
                StringComparison.Ordinal))
        {
            throw new PlatformNotSupportedException(
                "SharpProof verification requires the canonical container contract.");
        }

        var contractPath = Environment.GetEnvironmentVariable(
            HostEnvironmentVariables.ContainerContract);
        if (string.IsNullOrWhiteSpace(contractPath))
        {
            contractPath = DefaultContractPath;
        }
        contractPath = Path.GetFullPath(contractPath);
        if (!File.Exists(contractPath))
        {
            throw new InvalidDataException(
                "The SharpProof container contract marker is missing.");
        }

        using var expectedDocument = await ReadEmbeddedToolchainAsync(cancellationToken).ConfigureAwait(false);
        using var actualDocument = await ReadBoundedJsonAsync(contractPath, cancellationToken).ConfigureAwait(false);
        var expected = expectedDocument.RootElement;
        var actual = actualDocument.RootElement;
        if (actual.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidDataException(
                "The SharpProof container contract root is not a JSON object.");
        }
        var requiredNames = ImmutableHashSet.Create(StringComparer.Ordinal,
            "schemaVersion", "contractVersion", "platform", "dotnetSdkVersion",
            "dotnetMinimumSdkVersion", "dotnetMinimumSdkFrameworkVersion",
            "dotnetTestRuntimeVersion", "dotnetBaseImage", "dotnetBaseImageDigest",
            "powershellVersionLine", "powershellArchiveSha256", "z3Version",
            "z3LibraryBytes", "z3LibrarySha256", "verifierPackageId");
        var requiredOrder = requiredNames.ToImmutableArray();
        var required = requiredNames.ToBuilder();
        foreach (var property in actual.EnumerateObject())
        {
            if (!required.Remove(property.Name))
            {
                throw new InvalidDataException(
                    $"The SharpProof container contract property '{property.Name}' is unknown or duplicated.");
            }
        }
        if (required.Count != 0)
        {
            throw new InvalidDataException(
                $"The SharpProof container contract property '{requiredOrder.First(required.Contains)}' is missing.");
        }
        RequireInteger(actual, "schemaVersion", 3);
        var contractVersion = RequireInteger(
            actual,
            "contractVersion",
            RequireInteger(expected, "containerContractVersion"));
        var platform = RequireString(
            actual,
            "platform",
            RequireString(expected, "platform"));
        var dotNetSdkVersion = RequireString(
            actual,
            "dotnetSdkVersion",
            RequireString(expected.GetProperty("dotnet"), "sdkVersion"));
        RequireString(actual, "dotnetMinimumSdkVersion", RequireString(expected.GetProperty("dotnet"), "minimumSdkVersion"));
        RequireString(actual, "dotnetMinimumSdkFrameworkVersion", RequireString(expected.GetProperty("dotnet"), "minimumSdkFrameworkVersion"));
        RequireString(actual, "dotnetTestRuntimeVersion", RequireString(expected.GetProperty("dotnet"), "testRuntimeVersion"));
        RequireString(actual, "dotnetBaseImage", RequireString(expected.GetProperty("dotnet"), "baseImage"));
        RequireString(actual, "dotnetBaseImageDigest", RequireString(expected.GetProperty("dotnet"), "baseImageDigest"));
        RequireString(actual, "powershellVersionLine", RequireString(expected.GetProperty("powershell"), "versionLine"));
        RequireString(actual, "powershellArchiveSha256", RequireSha256(expected.GetProperty("powershell"), "archiveSha256"));
        var z3Version = RequireString(
            actual,
            "z3Version",
            RequireString(expected.GetProperty("z3"), "version"));
        var z3LibraryBytes = RequireInteger64(
            actual,
            "z3LibraryBytes",
            RequireInteger64(expected.GetProperty("z3"), "libraryBytes"));
        var z3LibrarySha256 = RequireString(
            actual,
            "z3LibrarySha256",
            RequireSha256(expected.GetProperty("z3"), "librarySha256"));
        var verifierPackageId = RequireString(
            actual,
            "verifierPackageId",
            RequireString(
                expected.GetProperty("support"),
                "verifierPackageId"));

        return new ContainerContractInfo(
            contractVersion,
            platform,
            dotNetSdkVersion,
            z3Version,
            z3LibraryBytes,
            z3LibrarySha256,
            verifierPackageId);
    }

    internal static async Task<ContainerContractInfo> ValidateWindowsRequiredAsync(Architecture architecture, CancellationToken cancellationToken = default)
    {
        var (rid, propertyName) = architecture switch
        {
            Architecture.X64 => ("win-x64", "windows"),
            Architecture.Arm64 => ("win-arm64", "windowsArm64"),
            Architecture.X86 => ("win-x86", "windowsX86"),
            _ => throw new PlatformNotSupportedException("SharpProof native Windows verification requires an x64, ARM64, or x86 process.")
        };
        using var document = await ReadEmbeddedToolchainAsync(cancellationToken).ConfigureAwait(false);
        var toolchain = document.RootElement;
        var z3 = toolchain.GetProperty("z3");
        var windows = z3.GetProperty(propertyName);
        return new ContainerContractInfo(
            RequireInteger(toolchain, "containerContractVersion"),
            rid,
            RequireString(toolchain.GetProperty("dotnet"), "minimumSdkVersion"),
            RequireString(z3, "version"),
            RequireInteger64(windows, "libraryBytes"),
            RequireSha256(windows, "librarySha256"),
            RequireString(toolchain.GetProperty("support"), "verifierPackageId"));
    }

    private static bool IsNativeLinuxHost()
    {
        return OperatingSystem.IsLinux() && Environment.GetEnvironmentVariable(HostEnvironmentVariables.Container) != "1";
    }

    internal static void RequireCanonicalPlatform(bool isLinux, Architecture architecture)
    {
        if (!isLinux || architecture != Architecture.X64)
        {
            throw new PlatformNotSupportedException(
                "SharpProof verification requires the canonical Linux amd64 container.");
        }
    }

    public static Task<string> ResolveZ3LibraryRequiredAsync(CancellationToken cancellationToken = default)
    {
        if (IsNativeLinuxHost())
        {
            return LinuxHostContract.Current.ResolveZ3LibraryRequiredAsync(cancellationToken);
        }
        return SelectHost(OperatingSystem.IsMacOS(), () => MacOsHostContract.Current.ResolveZ3LibraryRequiredAsync(cancellationToken),
            SelectHost(OperatingSystem.IsFreeBSD(), () => FreeBsdHostContract.Current.ResolveZ3LibraryRequiredAsync(cancellationToken),
                () => ResolveContainerZ3LibraryRequiredAsync(cancellationToken)))();
    }

    private static async Task<string> ResolveContainerZ3LibraryRequiredAsync(CancellationToken cancellationToken)
    {
        var contract = await ValidateRequiredAsync(cancellationToken).ConfigureAwait(false);
        await using var stream = await OpenZ3LibraryRequiredAsync(contract, cancellationToken).ConfigureAwait(false);
        return stream.Name;
    }

    internal static Task<string> GetZ3LibrarySha256RequiredAsync(CancellationToken cancellationToken = default)
    {
        if (IsNativeLinuxHost())
        {
            return LinuxHostContract.Current.GetZ3LibrarySha256RequiredAsync(cancellationToken);
        }
        return SelectHost(OperatingSystem.IsMacOS(), () => MacOsHostContract.Current.GetZ3LibrarySha256RequiredAsync(cancellationToken),
            SelectHost(OperatingSystem.IsFreeBSD(), () => FreeBsdHostContract.Current.GetZ3LibrarySha256RequiredAsync(cancellationToken),
                () => GetContainerZ3LibrarySha256RequiredAsync(cancellationToken)))();
    }

    private static async Task<string> GetContainerZ3LibrarySha256RequiredAsync(CancellationToken cancellationToken)
    {
        var contract = await ValidateRequiredAsync(cancellationToken).ConfigureAwait(false);
        await using var stream = await OpenZ3LibraryRequiredAsync(contract, cancellationToken).ConfigureAwait(false);
        return contract.Z3LibrarySha256;
    }

    internal static Task<IntPtr> LoadZ3LibraryRequiredAsync(CancellationToken cancellationToken = default)
    {
        if (IsNativeLinuxHost())
        {
            return LinuxHostContract.Current.LoadZ3LibraryRequiredAsync(cancellationToken);
        }
        return SelectHost(OperatingSystem.IsMacOS(), () => MacOsHostContract.Current.LoadZ3LibraryRequiredAsync(cancellationToken),
            SelectHost(OperatingSystem.IsFreeBSD(), () => FreeBsdHostContract.Current.LoadZ3LibraryRequiredAsync(cancellationToken),
                () => LoadContainerZ3LibraryRequiredAsync(cancellationToken)))();
    }

    private static async Task<IntPtr> LoadContainerZ3LibraryRequiredAsync(CancellationToken cancellationToken)
    {
        var contract = await ValidateRequiredAsync(cancellationToken).ConfigureAwait(false);
        await using var stream = await OpenZ3LibraryRequiredAsync(contract, cancellationToken).ConfigureAwait(false);
        return LoadVerifiedZ3Library(stream, OperatingSystem.IsWindows());
    }

    internal static IntPtr LoadVerifiedZ3Library(FileStream stream, bool isWindows)
    {
        System.ArgumentNullException.ThrowIfNull(stream);
        if (isWindows)
        {
            // FileShare.Read keeps the verified DLL immutable through loading.
            // Search dependencies only beside that DLL and in System32.
            return NativeLibrary.Load(stream.Name, typeof(ContainerContract).Assembly,
                DllImportSearchPath.UseDllDirectoryForDependencies | DllImportSearchPath.System32);
        }
        RequireLinuxZ3Loader(OperatingSystem.IsLinux());
        var fileHandle = stream.SafeFileHandle;
        var addedReference = false;
        fileHandle.DangerousAddRef(ref addedReference);
        try
        {
            var descriptor = fileHandle.DangerousGetHandle().ToInt64();
            return NativeLibrary.Load($"/proc/self/fd/{descriptor}");
        }
        finally
        {
            if (addedReference)
            {
                fileHandle.DangerousRelease();
            }
        }
    }

    internal static void RequireLinuxZ3Loader(bool isLinux)
    {
        if (!isLinux)
        {
            throw new PlatformNotSupportedException(
                "The pinned Z3 payload loader requires Linux.");
        }
    }

    private static Task<FileStream> OpenZ3LibraryRequiredAsync(
        ContainerContractInfo contract,
        CancellationToken cancellationToken)
    {
        var nativeRoot = Environment.GetEnvironmentVariable(
            HostEnvironmentVariables.NativeRoot);
        if (string.IsNullOrWhiteSpace(nativeRoot))
        {
            nativeRoot = "/opt/sharpproof/native";
        }
        var library = ResolveZ3LibraryPath(contract, OperatingSystem.IsWindows(),
            typeof(ContainerContract).Assembly.Location, nativeRoot);
        return NativePayloadCache.OpenVerifiedNativeLibraryAsync(
            library,
            contract.Z3LibraryBytes,
            contract.Z3LibrarySha256,
            missingMessage: "The SharpProof Z3 native payload is missing or has the wrong size.",
            digestMismatchMessage: "The SharpProof Z3 native payload has the wrong SHA-256 digest.",
            cancellationToken: cancellationToken);
    }

    internal static string ResolveZ3LibraryPath(
        ContainerContractInfo contract, bool isWindows, string assemblyLocation, string nativeRoot)
    {
        System.ArgumentNullException.ThrowIfNull(nativeRoot);
        System.ArgumentNullException.ThrowIfNull(assemblyLocation);
        System.ArgumentNullException.ThrowIfNull(contract);
        if (isWindows)
        {
            if (contract.Platform is not ("win-x64" or "win-arm64" or "win-x86"))
            {
                throw new InvalidDataException("The Windows native payload requires a validated Windows x64, ARM64, or x86 runtime identifier.");
            }
            return PublicationLease.CanonicalMember(Path.Combine(Path.GetDirectoryName(assemblyLocation)!,
                "..", "native", contract.Platform, "libz3.dll"));
        }
        return Path.GetFullPath(Path.Combine(nativeRoot, "z3", contract.Z3Version, "linux-x64", "libz3.so"));
    }

    private static string RequireSha256(
        JsonElement element,
        string property)
    {
        var value = RequireString(element, property);
        if (value.Length != 64 ||
            value.Any(static character =>
                character is not (>= '0' and <= '9') and
                    not (>= 'a' and <= 'f')))
        {
            throw new InvalidDataException(
                $"The SharpProof toolchain property '{property}' is not a lowercase SHA-256 digest.");
        }
        return value;
    }

    private static async Task<JsonDocument> ReadEmbeddedToolchainAsync(CancellationToken cancellationToken)
    {
        await using var stream = typeof(ContainerContract).Assembly.GetManifestResourceStream(
            EmbeddedToolchainName) ?? throw new InvalidDataException(
            "The SharpProof host assembly has no embedded toolchain contract.");
        return await JsonDocument.ParseAsync(stream, new JsonDocumentOptions
        {
            CommentHandling = JsonCommentHandling.Disallow,
            AllowTrailingCommas = false
        }, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<JsonDocument> ReadBoundedJsonAsync(string path, CancellationToken cancellationToken)
    {
        // Reject empty special files before open so a FIFO cannot block while
        // waiting for a writer. The opened stream is bounded again below
        // because this path metadata is only a preflight observation.
        System.ArgumentNullException.ThrowIfNull(path);
        var information = new FileInfo(path);
        if (information.Length <= 0 ||
            information.Length > MaximumContractBytes)
        {
            throw new InvalidDataException(
                "The SharpProof container contract has an invalid size.");
        }

        await using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: 4096,
            options: FileOptions.SequentialScan | FileOptions.Asynchronous);
        return await ReadBoundedJsonAsync(stream, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<JsonDocument> ReadBoundedJsonAsync(Stream stream, CancellationToken cancellationToken)
    {
        var bytes = new byte[MaximumContractBytes + 1];
        var length = 0;
        while (length < bytes.Length)
        {
            var read = await stream.ReadAsync(bytes.AsMemory(length, bytes.Length - length), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            length += read;
        }

        if (length <= 0 || length > MaximumContractBytes)
        {
            throw new InvalidDataException(
                "The SharpProof container contract has an invalid size.");
        }

        try
        {
            return JsonDocument.Parse(
                bytes.AsMemory(0, length),
                new JsonDocumentOptions
                {
                    CommentHandling = JsonCommentHandling.Disallow,
                    AllowTrailingCommas = false
                });
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException(
                "The SharpProof container contract JSON is invalid.",
                exception);
        }
    }

    private static int RequireInteger(JsonElement element, string name)
    {
        var property = RequireProperty(element, name, JsonValueKind.Number);
        if (!property.TryGetInt32(out var value))
        {
            throw new InvalidDataException(
                $"The SharpProof container contract property '{name}' is invalid.");
        }
        return value;
    }

    private static int RequireInteger(
        JsonElement element,
        string name,
        int expected)
    {
        return RequireMatches(element, name, expected, RequireInteger);
    }

    private static long RequireInteger64(JsonElement element, string name)
    {
        var property = RequireProperty(element, name, JsonValueKind.Number);
        if (!property.TryGetInt64(out var value))
        {
            throw new InvalidDataException(
                $"The SharpProof container contract property '{name}' is invalid.");
        }
        return value;
    }

    private static long RequireInteger64(
        JsonElement element,
        string name,
        long expected)
    {
        return RequireMatches(element, name, expected, RequireInteger64);
    }

    private static string RequireString(JsonElement element, string name)
    {
        var property = RequireProperty(element, name, JsonValueKind.String);
        var value = property.GetString();
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new InvalidDataException(
                $"The SharpProof container contract property '{name}' is invalid.");
        }
        return value;
    }

    private static string RequireString(
        JsonElement element,
        string name,
        string expected)
    {
        return RequireMatches(
            element,
            name,
            expected,
            RequireString,
            StringComparer.Ordinal);
    }

    private static JsonElement RequireProperty(
        JsonElement element,
        string name,
        JsonValueKind kind)
    {
        if (!element.TryGetProperty(name, out var property) ||
            property.ValueKind != kind)
        {
            throw new InvalidDataException(
                $"The SharpProof container contract property '{name}' is invalid.");
        }
        return property;
    }

    private static T RequireMatches<T>(
        JsonElement element,
        string name,
        T expected,
        Func<JsonElement, string, T> accessor,
        IEqualityComparer<T>? comparer = null)
    {
        if (element.ValueKind == JsonValueKind.Undefined)
        {
            throw new ArgumentException("Value must be initialized.", nameof(element));
        }
        var actual = accessor(element, name);
        if (!(comparer ?? EqualityComparer<T>.Default).Equals(actual, expected))
        {
            throw new InvalidDataException(
                $"The SharpProof container contract property '{name}' does not match the toolchain.");
        }
        return actual;
    }
}
