using System.Collections.Immutable;
using System.IO.Compression;
using System.Security.Cryptography;

namespace SharpProof.Host;

// Opens pinned native Z3 payloads directly when uncompressed, or decompresses
// Brotli-compressed (.br) package payloads on demand into a SHA-256-keyed
// user cache with bounded decompression, atomic publish, and full digest checks.
internal static class NativePayloadCache
{
    internal const string CompressedExtension = ".br";
    private const int BufferSize = 81920;

    internal static async Task<FileStream> OpenVerifiedNativeLibraryAsync(
        string uncompressedPath,
        long expectedBytes,
        string expectedSha256,
        string missingMessage,
        string digestMismatchMessage,
        Func<string, string?>? readEnvironmentVariable = null,
        Func<string>? getTempPath = null,
        bool? isWindows = null,
        Action<string, string>? moveFile = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(uncompressedPath);
        ArgumentNullException.ThrowIfNull(expectedSha256);
        ArgumentNullException.ThrowIfNull(missingMessage);
        ArgumentNullException.ThrowIfNull(digestMismatchMessage);
        if (expectedBytes <= 0 || !IsLowercaseSha256(expectedSha256))
        {
            throw new InvalidDataException(digestMismatchMessage);
        }

        if (File.Exists(uncompressedPath))
        {
            return await OpenVerifiedFileAsync(uncompressedPath, expectedBytes, expectedSha256, missingMessage, digestMismatchMessage, cancellationToken).ConfigureAwait(false);
        }

        var compressedPath = uncompressedPath + CompressedExtension;
        if (!File.Exists(compressedPath))
        {
            var parent = Path.GetDirectoryName(uncompressedPath);
            Exception inner = string.IsNullOrEmpty(parent) || !Directory.Exists(parent)
                ? new DirectoryNotFoundException(missingMessage)
                : new FileNotFoundException(missingMessage, uncompressedPath);
            throw new InvalidDataException(missingMessage, inner);
        }

        var readEnv = readEnvironmentVariable ?? Environment.GetEnvironmentVariable;
        var tempPathProvider = getTempPath ?? Path.GetTempPath;
        var windows = isWindows ?? OperatingSystem.IsWindows();
        var mover = moveFile ?? MoveOverwrite;
        var fileName = Path.GetFileName(uncompressedPath);
        var cacheRoots = ResolveCacheRoots(windows, readEnv, tempPathProvider);
        Exception? lastCacheError = null;
        foreach (var root in cacheRoots)
        {
            var targetDirectory = Path.Combine(root, expectedSha256);
            var cachedPath = Path.Combine(targetDirectory, fileName);
            var cached = await TryOpenVerifiedAsync(cachedPath, expectedBytes, expectedSha256, cancellationToken).ConfigureAwait(false);
            if (cached is not null)
            {
                return cached;
            }

            try
            {
                return await ExtractAndOpenVerifiedAsync(
                    compressedPath,
                    targetDirectory,
                    cachedPath,
                    expectedBytes,
                    expectedSha256,
                    digestMismatchMessage,
                    windows,
                    mover,
                    cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException && exception is not InvalidDataException)
            {
                lastCacheError = exception;
            }
        }

        throw new InvalidDataException(missingMessage, lastCacheError);
    }

    internal static ImmutableArray<string> ResolveCacheRoots(
        bool isWindows,
        Func<string, string?> readEnvironmentVariable,
        Func<string> getTempPath)
    {
        ArgumentNullException.ThrowIfNull(readEnvironmentVariable);
        ArgumentNullException.ThrowIfNull(getTempPath);
        var builder = ImmutableArray.CreateBuilder<string>(2);
        var overrideRoot = readEnvironmentVariable(HostEnvironmentVariables.NativeCacheDir);
        string? primary = null;
        if (!string.IsNullOrWhiteSpace(overrideRoot))
        {
            primary = Path.GetFullPath(overrideRoot);
        }
        else if (isWindows)
        {
            var localAppData = readEnvironmentVariable(HostEnvironmentVariables.LocalAppData);
            if (!string.IsNullOrWhiteSpace(localAppData))
            {
                primary = Path.Combine(localAppData, "SharpProof", "native");
            }
            else
            {
                var userProfile = readEnvironmentVariable("USERPROFILE");
                if (!string.IsNullOrWhiteSpace(userProfile))
                {
                    primary = Path.Combine(userProfile, ".cache", "sharpproof", "native");
                }
            }
        }
        else
        {
            var xdg = readEnvironmentVariable(HostEnvironmentVariables.XdgCacheHome);
            if (!string.IsNullOrWhiteSpace(xdg) && Path.IsPathFullyQualified(xdg))
            {
                primary = Path.Combine(xdg, "sharpproof", "native");
            }
            else
            {
                var home = readEnvironmentVariable("HOME");
                if (!string.IsNullOrWhiteSpace(home) && Path.IsPathFullyQualified(home))
                {
                    primary = Path.Combine(home, ".cache", "sharpproof", "native");
                }
            }
        }

        var fallback = Path.Combine(getTempPath(), "sharpproof-native");
        if (primary is not null)
        {
            builder.Add(primary);
        }
        if (primary is null || !string.Equals(primary, fallback, isWindows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
        {
            builder.Add(fallback);
        }
        return builder.ToImmutable();
    }

    internal static bool IsLowercaseSha256(string digest)
    {
        ArgumentNullException.ThrowIfNull(digest);
        if (digest.Length != 64)
        {
            return false;
        }
        foreach (var character in digest)
        {
            if (character is not (>= '0' and <= '9') and not (>= 'a' and <= 'f'))
            {
                return false;
            }
        }
        return true;
    }

    private static async Task<FileStream> ExtractAndOpenVerifiedAsync(
        string compressedPath,
        string targetDirectory,
        string cachedPath,
        long expectedBytes,
        string expectedSha256,
        string digestMismatchMessage,
        bool isWindows,
        Action<string, string> moveFile,
        CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(targetDirectory);
        var temporaryPath = Path.Combine(targetDirectory, ".sharpproof-extract-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            await DecompressAndVerifyAsync(compressedPath, temporaryPath, expectedBytes, expectedSha256, digestMismatchMessage, cancellationToken).ConfigureAwait(false);
#if NET7_0_OR_GREATER
            if (!isWindows && !OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(temporaryPath, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            }
#else
            _ = isWindows;
#endif
            try
            {
                moveFile(temporaryPath, cachedPath);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // Another parallel build may have won the race and opened the cached binary read-only.
                var existing = await TryOpenVerifiedAsync(cachedPath, expectedBytes, expectedSha256, cancellationToken).ConfigureAwait(false);
                if (existing is not null)
                {
                    return existing;
                }
                throw;
            }

            return await OpenVerifiedFileAsync(cachedPath, expectedBytes, expectedSha256, digestMismatchMessage, digestMismatchMessage, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            if (File.Exists(temporaryPath))
            {
                File.Delete(temporaryPath);
            }
        }
    }

    private static async Task DecompressAndVerifyAsync(
        string compressedPath,
        string temporaryPath,
        long expectedBytes,
        string expectedSha256,
        string digestMismatchMessage,
        CancellationToken cancellationToken)
    {
        await using var compressed = new FileStream(
            compressedPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: BufferSize,
            options: FileOptions.SequentialScan | FileOptions.Asynchronous);
        await using var brotli = new BrotliStream(compressed, CompressionMode.Decompress);
        await using var output = new FileStream(
            temporaryPath,
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.None,
            bufferSize: BufferSize,
            options: FileOptions.Asynchronous);
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[BufferSize];
        var totalBytes = 0L;
        try
        {
            int read;
            while ((read = await brotli.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) != 0)
            {
                totalBytes += read;
                if (totalBytes > expectedBytes)
                {
                    throw new InvalidDataException(digestMismatchMessage);
                }
                await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                hasher.AppendData(buffer, 0, read);
            }
        }
        catch (InvalidOperationException exception)
        {
            throw new InvalidDataException(digestMismatchMessage, exception);
        }
        var digest = Convert.ToHexString(hasher.GetHashAndReset());
        if (totalBytes != expectedBytes || !string.Equals(digest, expectedSha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException(digestMismatchMessage);
        }
        await output.FlushAsync(cancellationToken).ConfigureAwait(false);
        output.Flush(flushToDisk: true);
    }

    internal static async Task<string> ComputeSha256HexAsync(Stream stream, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
#if NET7_0_OR_GREATER
        var hash = await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false);
        return Convert.ToHexString(hash);
#else
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[BufferSize];
        int read;
        while ((read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) != 0)
        {
            hasher.AppendData(buffer, 0, read);
        }
        return Convert.ToHexString(hasher.GetHashAndReset());
#endif
    }

    private static async Task<FileStream?> TryOpenVerifiedAsync(string path, long expectedBytes, string expectedSha256, CancellationToken cancellationToken)
    {
        if (!File.Exists(path))
        {
            return null;
        }
        FileStream? stream = null;
        try
        {
            stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                bufferSize: BufferSize,
                options: FileOptions.SequentialScan | FileOptions.Asynchronous);
            if (stream.Length != expectedBytes)
            {
                return null;
            }
            var digest = await ComputeSha256HexAsync(stream, cancellationToken).ConfigureAwait(false);
            if (!string.Equals(digest, expectedSha256, StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }
            stream.Position = 0;
            var verified = stream;
            stream = null;
            return verified;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
        finally
        {
            if (stream is not null)
            {
                await stream.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    internal static async Task<FileStream> OpenVerifiedFileAsync(
        string path,
        long expectedBytes,
        string expectedSha256,
        string missingMessage,
        string digestMismatchMessage,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(expectedSha256);
        ArgumentNullException.ThrowIfNull(missingMessage);
        ArgumentNullException.ThrowIfNull(digestMismatchMessage);
        FileStream? stream = null;
        try
        {
            stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                bufferSize: 4096,
                options: FileOptions.SequentialScan | FileOptions.Asynchronous);
            if (stream.Length != expectedBytes)
            {
                throw new InvalidDataException(digestMismatchMessage);
            }
            var digest = await ComputeSha256HexAsync(stream, cancellationToken).ConfigureAwait(false);
            if (!string.Equals(
                    digest,
                    expectedSha256,
                    StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException(digestMismatchMessage);
            }
            stream.Position = 0;
            var verified = stream;
            stream = null;
            return verified;
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            throw new InvalidDataException(missingMessage, exception);
        }
        finally
        {
            if (stream is not null)
            {
                await stream.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private static void MoveOverwrite(string source, string destination)
    {
        File.Move(source, destination, overwrite: true);
    }
}
