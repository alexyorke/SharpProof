using System.Collections.Immutable;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace SharpProof.Host;

internal sealed class PublicationLease : IAsyncDisposable
{
    internal const int TimeoutMilliseconds = 30000;
    private const int MaximumSymlinkExpansions = 40;
    private static readonly char[] PathSeparators = [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar];
    private ImmutableList<FileStream> _members = [];
    private PublicationLease() { }

    internal static async Task<PublicationLease> AcquireAsync(IEnumerable<string> paths, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(paths);
        var members = paths.Select(CanonicalMember).Distinct(PublicationPaths.Comparer).OrderBy(static member => member, PublicationPaths.Comparer).ToImmutableArray();
        if (members.Length is < 1 or > 4)
        {
            throw new ArgumentException("A verification publication contains one to four stable members.", nameof(paths));
        }
        var lease = new PublicationLease();
        var memberBuilder = ImmutableList.CreateBuilder<FileStream>();
        var elapsed = Stopwatch.StartNew();
        try
        {
            foreach (var member in members)
            {
                var directory = Path.GetDirectoryName(member) ??
                    throw new ArgumentException("A verification publication member must name a file, not a root directory.", nameof(paths));
                Directory.CreateDirectory(directory);
                var sidecar = Path.Combine(directory, LockFileName(member, PublicationPaths.Comparison));
                while (true)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    try
                    {
                        memberBuilder.Add(new FileStream(sidecar, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None));
                        break;
                    }
                    catch (IOException) when (elapsed.ElapsedMilliseconds < TimeoutMilliseconds)
                    {
                        await Task.Delay(25, cancellationToken).ConfigureAwait(false);
                    }
                }
            }
            lease._members = memberBuilder.ToImmutable();
            return lease;
        }
        catch
        {
            lease._members = memberBuilder.ToImmutable();
            await lease.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    internal static ImmutableArray<string> ValidateMembers(IEnumerable<string> paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        var members = paths.Select(CanonicalMember).ToImmutableArray();
        if (members.Length is < 1 or > 4 || members.Distinct(PublicationPaths.Comparer).Count() != members.Length)
        {
            throw new ArgumentException("Verification publication members must be distinct canonical paths.", nameof(paths));
        }
        return members;
    }

    internal static string LockFileName(string member, StringComparison comparison)
    {
        ArgumentNullException.ThrowIfNull(member);
        var identity = comparison == StringComparison.OrdinalIgnoreCase ? member.ToUpperInvariant() : member;
        return ".sharpproof-publication-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity))) + ".lock";
    }

    internal static string CanonicalMember(string path)
    {
        System.ArgumentNullException.ThrowIfNull(path);
        return CanonicalMember(path, OperatingSystem.IsWindows());
    }

    internal static string CanonicalMember(string path, bool isWindows)
    {
        System.ArgumentNullException.ThrowIfNull(path);
        var full = Path.GetFullPath(path);
        if (isWindows)
        {
            if (path.Split(['\\', '/']).Any(static segment =>
                segment is not ("." or "..") && (segment.EndsWith('.') || segment.EndsWith(' '))))
            {
                throw new ArgumentException("SharpProof Windows paths must not have ambiguous trailing dots or spaces.");
            }
            ValidateWindowsMember(full);
            var directory = Path.GetDirectoryName(full) ??
                throw new ArgumentException("A verification publication member must name a file, not a root directory.", nameof(path));
            return Path.Combine(CanonicalizeDirectory(directory), Path.GetFileName(full));
        }
        var fileName = Path.GetFileName(path);
        var rawPath = fileName is "" or "." or ".."
            ? full
            : (Path.IsPathRooted(path) ? path : Path.Combine(Environment.CurrentDirectory, path));
        var rawDirectory = Path.GetDirectoryName(rawPath) ??
            throw new ArgumentException("A verification publication member must name a file, not a root directory.", nameof(path));
        return Path.Combine(CanonicalizeDirectory(rawDirectory), Path.GetFileName(rawPath));
    }

    private static string CanonicalizeDirectory(string directory)
    {
        var root = Path.GetPathRoot(directory)!;
        var pending = new Queue<string>(
            directory[root.Length..].Split(PathSeparators, StringSplitOptions.RemoveEmptyEntries));
        var resolved = new List<string>();
        var expansions = 0;

        while (pending.Count > 0)
        {
            var segment = pending.Dequeue();
            if (segment == ".")
            {
                continue;
            }
            if (segment == "..")
            {
                if (resolved.Count > 0)
                {
                    resolved.RemoveAt(resolved.Count - 1);
                }
                continue;
            }

            var current = resolved.Count == 0 ? root : Path.Combine([root, .. resolved]);
            var candidate = Path.Combine(current, segment);
            var linkTarget = new DirectoryInfo(candidate).LinkTarget;
            if (linkTarget != null)
            {
                if (++expansions > MaximumSymlinkExpansions)
                {
                    throw new IOException($"Too many levels of symbolic links while resolving '{directory}'.");
                }
                var rest = pending.ToArray();
                pending.Clear();
                string targetPath;
                if (Path.IsPathRooted(linkTarget))
                {
                    var targetRoot = Path.GetPathRoot(linkTarget)!;
                    root = targetRoot;
                    resolved.Clear();
                    targetPath = linkTarget[targetRoot.Length..];
                }
                else
                {
                    targetPath = linkTarget;
                }
                foreach (var targetSegment in targetPath.Split(PathSeparators, StringSplitOptions.RemoveEmptyEntries))
                {
                    pending.Enqueue(targetSegment);
                }
                foreach (var remaining in rest)
                {
                    pending.Enqueue(remaining);
                }
                continue;
            }
            resolved.Add(segment);
        }

        return resolved.Count == 0 ? root : Path.Combine([root, .. resolved]);
    }

    internal static void ValidateWindowsMember(string full,
        Func<string, bool>? isLocalNtfs = null, Func<string, bool>? isReparsePoint = null)
    {
        if (full.StartsWith(@"\\", StringComparison.Ordinal) || full.Length < 3 ||
            full[1] != ':' || full[2] != '\\')
        {
            throw new ArgumentException("SharpProof Windows paths must be ordinary local NTFS or ReFS paths.");
        }
        isLocalNtfs ??= IsLocalNtfs;
        isReparsePoint ??= IsReparsePoint;
        if (!isLocalNtfs(full[..3]))
        {
            throw new ArgumentException(
                "SharpProof Windows paths require a fixed local NTFS or ReFS volume; " + DescribeVolume(full[..3]) +
                " Move the project and its output to a fixed local NTFS or ReFS drive.");
        }
        var current = full[..3];
        foreach (var segment in full[current.Length..].Split('\\', StringSplitOptions.RemoveEmptyEntries))
        {
            var stem = segment.Split('.')[0];
            if (segment.Contains(':', StringComparison.Ordinal) || IsShortNameAlias(segment) || segment.EndsWith('.') || segment.EndsWith(' ') ||
                stem.Equals("CON", StringComparison.OrdinalIgnoreCase) ||
                stem.Equals("PRN", StringComparison.OrdinalIgnoreCase) ||
                stem.Equals("AUX", StringComparison.OrdinalIgnoreCase) ||
                stem.Equals("NUL", StringComparison.OrdinalIgnoreCase) ||
                (stem.Length == 4 && (stem.StartsWith("COM", StringComparison.OrdinalIgnoreCase) ||
                    stem.StartsWith("LPT", StringComparison.OrdinalIgnoreCase)) &&
                    (char.IsDigit(stem[3]) || stem[3] is '\u00b9' or '\u00b2' or '\u00b3')))
            {
                throw new ArgumentException("SharpProof Windows paths must not use device names, alternate streams, or short-name aliases.");
            }
            current = current.TrimEnd('\\') + "\\" + segment;
            if (isReparsePoint(current))
            {
                throw new ArgumentException("SharpProof Windows paths must not traverse reparse points.");
            }
        }
    }

    internal static bool IsShortNameAlias(string segment)
    {
        System.ArgumentNullException.ThrowIfNull(segment);
        var dot = segment.IndexOf('.', StringComparison.Ordinal);
        var stem = dot < 0 ? segment : segment[..dot];
        var extension = dot < 0 ? string.Empty : segment[(dot + 1)..];
        if (stem.Length > 8 || extension.Length > 3 || extension.Contains('.', StringComparison.Ordinal))
        { return false; }
        var tilde = stem.LastIndexOf('~');
        if (tilde < 1 || tilde == stem.Length - 1)
        { return false; }
        for (var index = tilde + 1; index < stem.Length; index++)
        {
            if (stem[index] is not (>= '0' and <= '9'))
            { return false; }
        }
        return true;
    }

    internal static string DescribeVolume(string root)
    {
        System.ArgumentNullException.ThrowIfNull(root);
        try
        {
            var drive = new DriveInfo(root);
            return "'" + root + "' is a " + drive.DriveType + " " + drive.DriveFormat + " volume.";
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return "the volume of '" + root + "' could not be inspected.";
        }
    }

    internal static bool IsSupportedWindowsDriveFormat(string? driveFormat)
    {
        return string.Equals(driveFormat, "NTFS", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(driveFormat, "ReFS", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsLocalNtfs(string root)
    {
        System.ArgumentNullException.ThrowIfNull(root);
        var drive = new DriveInfo(root);
        return drive.DriveType == DriveType.Fixed && IsSupportedWindowsDriveFormat(drive.DriveFormat);
    }

    internal static bool IsReparsePoint(string path)
    {
        System.ArgumentNullException.ThrowIfNull(path);
        return (File.Exists(path) || Directory.Exists(path)) &&
            (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var member in _members)
        {
            await member.DisposeAsync().ConfigureAwait(false);
        }
        _members = [];
    }
}
