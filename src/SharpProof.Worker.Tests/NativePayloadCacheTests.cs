using System.Collections.Immutable;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using NUnit.Framework;
using SharpProof.Host;

namespace SharpProof.Worker.Test;

[TestFixture]
[NonParallelizable]
[Platform("Linux")]
[SupportedOSPlatform("linux")]
public sealed class NativePayloadCacheTests
{
    [Test]
    public void ResolveCacheRootsFollowsPlatformAndOverridePrecedence()
    {
        const string temp = "/tmp/test-temp";

        var overrideRoots = NativePayloadCache.ResolveCacheRoots(
            isWindows: false,
            name => name == HostEnvironmentVariables.NativeCacheDir ? "/custom/cache" : null,
            static () => temp
        );

        Assert.That(overrideRoots, Is.EqualTo(ImmutableArray.Create("/custom/cache", Path.Combine(temp, "sharpproof-native"))));

        var deduplicatedRoots = NativePayloadCache.ResolveCacheRoots(
            isWindows: false,
            name => name == HostEnvironmentVariables.NativeCacheDir ? Path.Combine(temp, "sharpproof-native") : null,
            static () => temp
        );

        Assert.That(deduplicatedRoots, Is.EqualTo(ImmutableArray.Create(Path.Combine(temp, "sharpproof-native"))));

        var winLocalAppData = NativePayloadCache.ResolveCacheRoots(
            isWindows: true,
            name => name == HostEnvironmentVariables.LocalAppData ? "/win/local" : null,
            static () => temp
        );

        Assert.That(winLocalAppData[0], Is.EqualTo(Path.Combine("/win/local", "SharpProof", "native")));

        var winUserProfile = NativePayloadCache.ResolveCacheRoots(
            isWindows: true,
            name => name == "USERPROFILE" ? "/win/user" : null,
            static () => temp
        );

        Assert.That(winUserProfile[0], Is.EqualTo(Path.Combine("/win/user", ".cache", "sharpproof", "native")));

        var winTempOnly = NativePayloadCache.ResolveCacheRoots(isWindows: true, static _ => null, static () => temp);

        Assert.That(winTempOnly, Is.EqualTo(ImmutableArray.Create(Path.Combine(temp, "sharpproof-native"))));

        var unixXdg = NativePayloadCache.ResolveCacheRoots(
            isWindows: false,
            name =>
                name switch
                {
                    HostEnvironmentVariables.XdgCacheHome => "/xdg/cache",
                    "HOME" => "/home/ignored",
                    _ => null,
                },
            static () => temp
        );

        Assert.That(unixXdg[0], Is.EqualTo(Path.Combine("/xdg/cache", "sharpproof", "native")));

        var unixRelativeXdgFallsBackToHome = NativePayloadCache.ResolveCacheRoots(
            isWindows: false,
            name =>
                name switch
                {
                    HostEnvironmentVariables.XdgCacheHome => "relative/xdg",
                    "HOME" => "/home/user",
                    _ => null,
                },
            static () => temp
        );

        Assert.That(unixRelativeXdgFallsBackToHome[0], Is.EqualTo(Path.Combine("/home/user", ".cache", "sharpproof", "native")));

        var unixTempOnly = NativePayloadCache.ResolveCacheRoots(
            isWindows: false,
            name => name == "HOME" ? "relative/home" : null,
            static () => temp
        );

        Assert.That(unixTempOnly, Is.EqualTo(ImmutableArray.Create(Path.Combine(temp, "sharpproof-native"))));
    }

    [Test]
    public void IsLowercaseSha256ValidatesExactLowercaseHexLength()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(NativePayloadCache.IsLowercaseSha256(new string('a', 64)), Is.True);
            Assert.That(NativePayloadCache.IsLowercaseSha256("0123456789abcdef" + new string('0', 48)), Is.True);
            Assert.That(NativePayloadCache.IsLowercaseSha256("short"), Is.False);
            Assert.That(NativePayloadCache.IsLowercaseSha256(new string('A', 64)), Is.False);
            Assert.That(NativePayloadCache.IsLowercaseSha256(new string('g', 64)), Is.False);
        }
    }

    [Test]
    public async Task CompressedPayloadExtractsOnceCachesBySha256AndHealsCorruptCache()
    {
        using var directory = new TempDirectory("SharpProof.NativeCache.");
        var payloadBytes = Encoding.UTF8.GetBytes("verified-brotli-native-payload-content");
        var digest = Convert.ToHexStringLower(SHA256.HashData(payloadBytes));
        var nativePath = Path.Combine(directory.FullName, "pkg", "libz3.so");
        Directory.CreateDirectory(Path.GetDirectoryName(nativePath)!);
        await WriteBrotliAsync(nativePath + NativePayloadCache.CompressedExtension, payloadBytes);
        var cacheRoot = Path.Combine(directory.FullName, "cache");
        var tempRoot = Path.Combine(directory.FullName, "temp");

        string cachedPath;
        await using (
            var first = await NativePayloadCache.OpenVerifiedNativeLibraryAsync(
                nativePath,
                payloadBytes.Length,
                digest,
                "missing",
                "mismatch",
                readEnvironmentVariable: name => name == HostEnvironmentVariables.NativeCacheDir ? cacheRoot : null,
                getTempPath: () => tempRoot,
                isWindows: false,
                cancellationToken: TestContext.CurrentContext.CancellationToken
            )
        )
        {
            cachedPath = first.Name;
            Assert.That(cachedPath, Is.EqualTo(Path.Combine(cacheRoot, digest, "libz3.so")));
            var readBack = new byte[payloadBytes.Length];
            await first.ReadExactlyAsync(readBack, TestContext.CurrentContext.CancellationToken);
            Assert.That(readBack, Is.EqualTo(payloadBytes));
            Assert.That(File.GetUnixFileMode(cachedPath), Is.EqualTo(UnixFileMode.UserRead | UnixFileMode.UserExecute));
        }

        await using (
            var second = await NativePayloadCache.OpenVerifiedNativeLibraryAsync(
                nativePath,
                payloadBytes.Length,
                digest,
                "missing",
                "mismatch",
                readEnvironmentVariable: name => name == HostEnvironmentVariables.NativeCacheDir ? cacheRoot : null,
                getTempPath: () => tempRoot,
                isWindows: false,
                cancellationToken: TestContext.CurrentContext.CancellationToken
            )
        )
        {
            Assert.That(second.Name, Is.EqualTo(cachedPath));
        }

        var winCacheRoot = Path.Combine(directory.FullName, "win-cache");
        await using (
            var winStream = await NativePayloadCache.OpenVerifiedNativeLibraryAsync(
                nativePath,
                payloadBytes.Length,
                digest,
                "missing",
                "mismatch",
                readEnvironmentVariable: name => name == HostEnvironmentVariables.NativeCacheDir ? winCacheRoot : null,
                getTempPath: () => tempRoot,
                isWindows: true,
                cancellationToken: TestContext.CurrentContext.CancellationToken
            )
        )
        {
            Assert.That(winStream.Name, Is.EqualTo(Path.Combine(winCacheRoot, digest, "libz3.so")));
        }

        File.SetUnixFileMode(cachedPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        await File.WriteAllBytesAsync(cachedPath, [1, 2], TestContext.CurrentContext.CancellationToken);
        await using (
            var healedSize = await NativePayloadCache.OpenVerifiedNativeLibraryAsync(
                nativePath,
                payloadBytes.Length,
                digest,
                "missing",
                "mismatch",
                readEnvironmentVariable: name => name == HostEnvironmentVariables.NativeCacheDir ? cacheRoot : null,
                getTempPath: () => tempRoot,
                isWindows: false,
                cancellationToken: TestContext.CurrentContext.CancellationToken
            )
        )
        {
            Assert.That(healedSize.Length, Is.EqualTo(payloadBytes.Length));
        }

        File.SetUnixFileMode(cachedPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        var mutated = (byte[])payloadBytes.Clone();
        mutated[0] ^= 0xff;
        await File.WriteAllBytesAsync(cachedPath, mutated, TestContext.CurrentContext.CancellationToken);
        await using (
            var healedHash = await NativePayloadCache.OpenVerifiedNativeLibraryAsync(
                nativePath,
                payloadBytes.Length,
                digest,
                "missing",
                "mismatch",
                readEnvironmentVariable: name => name == HostEnvironmentVariables.NativeCacheDir ? cacheRoot : null,
                getTempPath: () => tempRoot,
                isWindows: false,
                cancellationToken: TestContext.CurrentContext.CancellationToken
            )
        )
        {
            Assert.That(healedHash.Length, Is.EqualTo(payloadBytes.Length));
        }

        File.SetUnixFileMode(cachedPath, UnixFileMode.None);
        try
        {
            await using var healedUnreadable = await NativePayloadCache.OpenVerifiedNativeLibraryAsync(
                nativePath,
                payloadBytes.Length,
                digest,
                "missing",
                "mismatch",
                readEnvironmentVariable: name => name == HostEnvironmentVariables.NativeCacheDir ? cacheRoot : null,
                getTempPath: () => tempRoot,
                isWindows: false,
                cancellationToken: TestContext.CurrentContext.CancellationToken
            );
            Assert.That(healedUnreadable.Length, Is.EqualTo(payloadBytes.Length));
        }
        finally
        {
            if (File.Exists(cachedPath))
            {
                File.SetUnixFileMode(cachedPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
        }
    }

    [Test]
    public async Task CorruptedOversizedTruncatedAndInvalidPinPayloadsAreRejected()
    {
        using var directory = new TempDirectory("SharpProof.NativeCache.Invalid.");
        var payloadBytes = Encoding.UTF8.GetBytes("expected-payload-bytes");
        var digest = Convert.ToHexStringLower(SHA256.HashData(payloadBytes));
        var cacheRoot = Path.Combine(directory.FullName, "cache");
        var tempRoot = Path.Combine(directory.FullName, "temp");

        await Assert.ThatAsync(
            async () => await NativePayloadCache.OpenVerifiedNativeLibraryAsync("/unused", 0, digest, "missing", "mismatch", cancellationToken: TestContext.CurrentContext.CancellationToken),
            Throws.TypeOf<InvalidDataException>()
        );
        await Assert.ThatAsync(
            async () => await NativePayloadCache.OpenVerifiedNativeLibraryAsync("/unused", payloadBytes.Length, "not-a-sha", "missing", "mismatch", cancellationToken: TestContext.CurrentContext.CancellationToken),
            Throws.TypeOf<InvalidDataException>()
        );

        await Assert.ThatAsync(
            async () =>
                await NativePayloadCache.OpenVerifiedFileAsync(
                    Path.Combine(directory.FullName, "absent.so"),
                    payloadBytes.Length,
                    digest,
                    "missing",
                    "mismatch",
                    TestContext.CurrentContext.CancellationToken
                ),
            Throws.TypeOf<InvalidDataException>().With.InnerException.TypeOf<FileNotFoundException>()
        );

        var oversizedPath = Path.Combine(directory.FullName, "oversized", "libz3.so");
        Directory.CreateDirectory(Path.GetDirectoryName(oversizedPath)!);
        await WriteBrotliAsync(oversizedPath + ".br", [.. payloadBytes, 1, 2, 3]);

        await Assert.ThatAsync(
            async () =>
                await NativePayloadCache.OpenVerifiedNativeLibraryAsync(
                    oversizedPath,
                    payloadBytes.Length,
                    digest,
                    "missing",
                    "mismatch",
                    readEnvironmentVariable: name => name == HostEnvironmentVariables.NativeCacheDir ? cacheRoot : null,
                    getTempPath: () => tempRoot,
                    isWindows: false,
                    cancellationToken: TestContext.CurrentContext.CancellationToken
                ),
            Throws.TypeOf<InvalidDataException>()
        );
        Assert.That(Directory.EnumerateFiles(Path.Combine(cacheRoot, digest), "*.tmp"), Is.Empty);

        var truncatedPath = Path.Combine(directory.FullName, "truncated", "libz3.so");
        Directory.CreateDirectory(Path.GetDirectoryName(truncatedPath)!);
        await WriteBrotliAsync(truncatedPath + ".br", payloadBytes[..5]);

        await Assert.ThatAsync(
            async () =>
                await NativePayloadCache.OpenVerifiedNativeLibraryAsync(
                    truncatedPath,
                    payloadBytes.Length,
                    digest,
                    "missing",
                    "mismatch",
                    readEnvironmentVariable: name => name == HostEnvironmentVariables.NativeCacheDir ? cacheRoot : null,
                    getTempPath: () => tempRoot,
                    isWindows: false,
                    cancellationToken: TestContext.CurrentContext.CancellationToken
                ),
            Throws.TypeOf<InvalidDataException>()
        );

        var wrongDigestPath = Path.Combine(directory.FullName, "wrong-digest", "libz3.so");
        Directory.CreateDirectory(Path.GetDirectoryName(wrongDigestPath)!);
        var altered = (byte[])payloadBytes.Clone();
        altered[0] ^= 1;
        await WriteBrotliAsync(wrongDigestPath + ".br", altered);

        await Assert.ThatAsync(
            async () =>
                await NativePayloadCache.OpenVerifiedNativeLibraryAsync(
                    wrongDigestPath,
                    payloadBytes.Length,
                    digest,
                    "missing",
                    "mismatch",
                    readEnvironmentVariable: name => name == HostEnvironmentVariables.NativeCacheDir ? cacheRoot : null,
                    getTempPath: () => tempRoot,
                    isWindows: false,
                    cancellationToken: TestContext.CurrentContext.CancellationToken
                ),
            Throws.TypeOf<InvalidDataException>()
        );

        var corruptPath = Path.Combine(directory.FullName, "corrupt", "libz3.so");
        Directory.CreateDirectory(Path.GetDirectoryName(corruptPath)!);
        await File.WriteAllBytesAsync(corruptPath + ".br", [0xff, 0xff, 0xff, 0xff], TestContext.CurrentContext.CancellationToken);

        await Assert.ThatAsync(
            async () =>
                await NativePayloadCache.OpenVerifiedNativeLibraryAsync(
                    corruptPath,
                    payloadBytes.Length,
                    digest,
                    "missing",
                    "mismatch",
                    readEnvironmentVariable: name => name == HostEnvironmentVariables.NativeCacheDir ? cacheRoot : null,
                    getTempPath: () => tempRoot,
                    isWindows: false,
                    cancellationToken: TestContext.CurrentContext.CancellationToken
                ),
            Throws.TypeOf<InvalidDataException>()
        );
    }

    [Test]
    public async Task ConcurrentExtractionMoveRaceAndReadOnlyFallbackSucceed()
    {
        using var directory = new TempDirectory("SharpProof.NativeCache.Concurrency.");
        var payloadBytes = Encoding.UTF8.GetBytes("concurrent-z3-payload-bytes");
        var digest = Convert.ToHexStringLower(SHA256.HashData(payloadBytes));
        var nativePath = Path.Combine(directory.FullName, "pkg", "libz3.so");
        Directory.CreateDirectory(Path.GetDirectoryName(nativePath)!);
        await WriteBrotliAsync(nativePath + ".br", payloadBytes);

        var parallelCache = Path.Combine(directory.FullName, "parallel-cache");
        var parallelTemp = Path.Combine(directory.FullName, "parallel-temp");
        var token = TestContext.CurrentContext.CancellationToken;
        var tasks = Enumerable
            .Range(0, 8)
            .Select(_ =>
                Task.Run(async () =>
                {
                    await using var stream = await NativePayloadCache.OpenVerifiedNativeLibraryAsync(
                        nativePath,
                        payloadBytes.Length,
                        digest,
                        "missing",
                        "mismatch",
                        readEnvironmentVariable: name => name == HostEnvironmentVariables.NativeCacheDir ? parallelCache : null,
                        getTempPath: () => parallelTemp,
                        isWindows: false,
                        cancellationToken: token
                    );
                    var actual = new byte[payloadBytes.Length];
                    await stream.ReadExactlyAsync(actual, token);
                    return actual;
                })
            )
            .ToArray();
        var results = await Task.WhenAll(tasks);

        Assert.That(results, Is.All.EqualTo(payloadBytes));

        var raceCache = Path.Combine(directory.FullName, "race-cache");
        await using (
            var recovered = await NativePayloadCache.OpenVerifiedNativeLibraryAsync(
                nativePath,
                payloadBytes.Length,
                digest,
                "missing",
                "mismatch",
                readEnvironmentVariable: name => name == HostEnvironmentVariables.NativeCacheDir ? raceCache : null,
                getTempPath: () => parallelTemp,
                isWindows: false,
                moveFile: (source, destination) =>
                {
                    File.Copy(source, destination, overwrite: true);
                    throw new IOException("Simulated sharing violation after winner populated cache.");
                },
                cancellationToken: token
            )
        )
        {
            Assert.That(recovered.Name, Is.EqualTo(Path.Combine(raceCache, digest, "libz3.so")));
        }

        var failedMovePrimary = Path.Combine(directory.FullName, "failed-move-primary");
        var failedMoveFallback = Path.Combine(directory.FullName, "failed-move-temp");
        var moveAttempts = 0;
        await using (
            var movedToFallback = await NativePayloadCache.OpenVerifiedNativeLibraryAsync(
                nativePath,
                payloadBytes.Length,
                digest,
                "missing",
                "mismatch",
                readEnvironmentVariable: name => name == HostEnvironmentVariables.NativeCacheDir ? failedMovePrimary : null,
                getTempPath: () => failedMoveFallback,
                isWindows: false,
                moveFile: (source, destination) =>
                {
                    moveAttempts++;
                    if (moveAttempts == 1)
                    {
                        throw new IOException("Simulated move failure in primary cache.");
                    }
                    File.Move(source, destination, overwrite: true);
                },
                cancellationToken: token
            )
        )
        {
            Assert.That(movedToFallback.Name, Is.EqualTo(Path.Combine(failedMoveFallback, "sharpproof-native", digest, "libz3.so")));
        }

        var readOnlyPrimary = Path.Combine(directory.FullName, "readonly-primary");
        var readOnlyTemp = Path.Combine(directory.FullName, "readonly-temp");
        Directory.CreateDirectory(readOnlyPrimary);
        Directory.CreateDirectory(readOnlyTemp);
        File.SetUnixFileMode(readOnlyPrimary, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            await using (
                var fallbackStream = await NativePayloadCache.OpenVerifiedNativeLibraryAsync(
                    nativePath,
                    payloadBytes.Length,
                    digest,
                    "missing",
                    "mismatch",
                    readEnvironmentVariable: name => name == HostEnvironmentVariables.NativeCacheDir ? readOnlyPrimary : null,
                    getTempPath: () => parallelTemp,
                    isWindows: false,
                    cancellationToken: token
                )
            )
            {
                Assert.That(fallbackStream.Name, Is.EqualTo(Path.Combine(parallelTemp, "sharpproof-native", digest, "libz3.so")));
            }

            File.SetUnixFileMode(readOnlyTemp, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            await Assert.ThatAsync(
                async () =>
                    await NativePayloadCache.OpenVerifiedNativeLibraryAsync(
                        nativePath,
                        payloadBytes.Length,
                        digest,
                        "missing",
                        "mismatch",
                        readEnvironmentVariable: name => name == HostEnvironmentVariables.NativeCacheDir ? readOnlyPrimary : null,
                        getTempPath: () => readOnlyTemp,
                        isWindows: false,
                        cancellationToken: token
                    ),
                Throws.TypeOf<InvalidDataException>()
            );
        }
        finally
        {
            File.SetUnixFileMode(readOnlyPrimary, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            File.SetUnixFileMode(readOnlyTemp, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    [Test]
    public async Task HostContractsLoadCompressedPayloadsAndSharedManagedZ3()
    {
        using var directory = new TempDirectory("SharpProof.HostContracts.Brotli.");
        var tools = Path.Combine(directory.FullName, "tools");
        var net10 = Path.Combine(tools, "net10");
        var sharedWorker = Path.Combine(tools, "shared", "worker");
        var cacheDir = Path.Combine(directory.FullName, "cache");
        Directory.CreateDirectory(net10);
        Directory.CreateDirectory(sharedWorker);

        var managedBytes = Encoding.UTF8.GetBytes("shared-managed-z3");
        var managedSha = Convert.ToHexStringLower(SHA256.HashData(managedBytes));
        await File.WriteAllBytesAsync(
            Path.Combine(sharedWorker, "Microsoft.Z3.dll"),
            managedBytes,
            TestContext.CurrentContext.CancellationToken
        );

        var nativeBytes = Encoding.UTF8.GetBytes("compressed-native-z3");
        var nativeSha = Convert.ToHexStringLower(SHA256.HashData(nativeBytes));
        foreach (
            var (rid, fileName) in ImmutableArray.Create(("linux-x64", "libz3.so"), ("osx-x64", "libz3.dylib"), ("freebsd-x64", "libz3.so"))
        )
        {
            var nativeDir = Path.Combine(tools, "native", rid);
            Directory.CreateDirectory(nativeDir);
            await WriteBrotliAsync(Path.Combine(nativeDir, fileName + ".br"), nativeBytes);
        }

        var pin = new { libraryBytes = nativeBytes.Length, librarySha256 = nativeSha };
        var catalog = JsonSerializer.SerializeToUtf8Bytes(
            new
            {
                z3 = new
                {
                    version = "5.4.2",
                    libraryBytes = pin.libraryBytes,
                    librarySha256 = pin.librarySha256,
                    managedAssemblyBytes = managedBytes.Length,
                    managedAssemblySha256 = managedSha,
                    linuxArm64 = pin,
                    linuxMuslX64 = pin,
                    linuxMuslArm64 = pin,
                    freebsdX64 = pin,
                    freebsdArm64 = pin,
                },
                macos = new { arm64 = pin, x64 = pin },
                support = new { verifierPackageId = "SharpProof.Verifier" },
            }
        );

        var previousCache = Environment.GetEnvironmentVariable(HostEnvironmentVariables.NativeCacheDir);
        Environment.SetEnvironmentVariable(HostEnvironmentVariables.NativeCacheDir, cacheDir);
        try
        {
            var hostAssembly = Path.Combine(net10, "SharpProof.Host.dll");
            var linux = new LinuxHostContract(
                true,
                Architecture.X64,
                Architecture.X64,
                hostAssembly,
                () => new MemoryStream(catalog),
                "linux-x64"
            );
            var mac = new MacOsHostContract(true, Architecture.X64, Architecture.X64, hostAssembly, () => new MemoryStream(catalog));
            var freeBsd = new FreeBsdHostContract(true, Architecture.X64, Architecture.X64, hostAssembly, () => new MemoryStream(catalog));
            var linuxPath = await linux.ResolveZ3LibraryRequiredAsync(TestContext.CurrentContext.CancellationToken);
            var macPath = await mac.ResolveZ3LibraryRequiredAsync(TestContext.CurrentContext.CancellationToken);
            var freeBsdPath = await freeBsd.ResolveZ3LibraryRequiredAsync(TestContext.CurrentContext.CancellationToken);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(linuxPath, Is.EqualTo(Path.Combine(cacheDir, nativeSha, "libz3.so")));
                Assert.That(macPath, Is.EqualTo(Path.Combine(cacheDir, nativeSha, "libz3.dylib")));
                Assert.That(freeBsdPath, Is.EqualTo(Path.Combine(cacheDir, nativeSha, "libz3.so")));
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable(HostEnvironmentVariables.NativeCacheDir, previousCache);
        }
    }

    [Test]
    public async Task PackageAssemblyResolverFindsSharedAssembliesAndLoadsIntoContext()
    {
        using var directory = new TempDirectory("SharpProof.AssemblyResolver.");
        var tools = Path.Combine(directory.FullName, "tools");
        var net10 = Path.Combine(tools, "net10");
        var sharedWorker = Path.Combine(tools, "shared", "worker");
        var sharedNetStandard = Path.Combine(tools, "shared", "netstandard2.0");
        Directory.CreateDirectory(net10);
        Directory.CreateDirectory(sharedWorker);
        Directory.CreateDirectory(sharedNetStandard);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(PackageAssemblyResolver.TryGetPackageToolsDirectory(string.Empty, out _), Is.False);
            Assert.That(PackageAssemblyResolver.TryGetPackageToolsDirectory("relative/tools/net10/a.dll", out _), Is.False);
            Assert.That(PackageAssemblyResolver.TryGetPackageToolsDirectory("/other/net10/a.dll", out _), Is.False);
            Assert.That(PackageAssemblyResolver.TryGetPackageToolsDirectory("/tools/net9/a.dll", out _), Is.False);
            Assert.That(
                PackageAssemblyResolver.TryGetPackageToolsDirectory(Path.Combine(net10, "SharpProof.Host.dll"), out var resolvedTools),
                Is.True
            );
            Assert.That(resolvedTools, Is.EqualTo(tools));

            Assert.That(PackageAssemblyResolver.ResolveSharedAssemblyPath(tools, null), Is.Null);
            Assert.That(PackageAssemblyResolver.ResolveSharedAssemblyPath(tools, "a/b"), Is.Null);
            Assert.That(PackageAssemblyResolver.ResolveSharedAssemblyPath(tools, @"a\b"), Is.Null);
            Assert.That(PackageAssemblyResolver.ResolveSharedAssemblyPath(tools, ".."), Is.Null);
            Assert.That(PackageAssemblyResolver.ResolveSharedAssemblyPath(tools, "Missing.Assembly"), Is.Null);
            Assert.That(PackageAssemblyResolver.ResolveManagedZ3Path(tools, "net10"), Is.EqualTo(Path.Combine(net10, "Microsoft.Z3.dll")));
        }

        var sharedProbe = Path.Combine(sharedNetStandard, "SharpProof.ResolverProbe.Test.dll");
        var sharedZ3 = Path.Combine(sharedWorker, "Microsoft.Z3.dll");
        var compilation = Microsoft.CodeAnalysis.CSharp.CSharpCompilation.Create(
            "SharpProof.ResolverProbe.Test",
            [Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText("public static class ResolverProbe { }")],
            [Microsoft.CodeAnalysis.MetadataReference.CreateFromFile(typeof(object).Assembly.Location)],
            new Microsoft.CodeAnalysis.CSharp.CSharpCompilationOptions(Microsoft.CodeAnalysis.OutputKind.DynamicallyLinkedLibrary)
        );
        using (var probeStream = File.Create(sharedProbe))
        {
            var emit = compilation.Emit(probeStream);
            Assert.That(emit.Success, Is.True);
        }
        await File.WriteAllBytesAsync(sharedZ3, [1, 2, 3], TestContext.CurrentContext.CancellationToken);
        if (!OperatingSystem.IsWindows())
        {
            await File.WriteAllBytesAsync(
                Path.Combine(sharedWorker, "C:Probe.dll"),
                [1, 2, 3],
                TestContext.CurrentContext.CancellationToken
            );
            await File.WriteAllBytesAsync(
                Path.Combine(sharedWorker, "Probe:stream.dll"),
                [1, 2, 3],
                TestContext.CurrentContext.CancellationToken
            );
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(PackageAssemblyResolver.ResolveSharedAssemblyPath(tools, "Microsoft.Z3"), Is.EqualTo(sharedZ3));
            Assert.That(PackageAssemblyResolver.ResolveSharedAssemblyPath(tools, "SharpProof.ResolverProbe.Test"), Is.EqualTo(sharedProbe));
            Assert.That(PackageAssemblyResolver.ResolveSharedAssemblyPath(tools, "C:Probe"), Is.Null);
            Assert.That(PackageAssemblyResolver.ResolveSharedAssemblyPath(tools, "Probe:stream"), Is.Null);
            Assert.That(PackageAssemblyResolver.ResolveManagedZ3Path(tools, "net10"), Is.EqualTo(sharedZ3));
        }

        var context = new CollectibleContext();
        try
        {
            PackageAssemblyResolver.Register(context, Path.Combine(directory.FullName, "other", "SharpProof.Host.dll"));
            var hostPath = Path.Combine(net10, "SharpProof.Host.dll");
            PackageAssemblyResolver.Register(context, hostPath);
            PackageAssemblyResolver.Register(context, hostPath);

            var loaded = context.LoadFromAssemblyName(new AssemblyName("SharpProof.ResolverProbe.Test"));
            Assert.That(loaded.Location, Is.EqualTo(sharedProbe));
            Assert.Throws<FileNotFoundException>(
                () => context.LoadFromAssemblyName(new AssemblyName("SharpProof.NonExistent.Test"))
            );
        }
        finally
        {
            context.Unload();
        }
    }

    private static async Task WriteBrotliAsync(string path, byte[] raw)
    {
        await using var output = File.Create(path);
        await using var brotli = new BrotliStream(output, CompressionLevel.Fastest, leaveOpen: false);
        await brotli.WriteAsync(raw, TestContext.CurrentContext.CancellationToken);
    }

    private sealed class CollectibleContext() : AssemblyLoadContext(isCollectible: true)
    {
        protected override Assembly? Load(AssemblyName assemblyName)
        {
            return null;
        }
    }
}
