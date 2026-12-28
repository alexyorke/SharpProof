using System.Collections.Immutable;
using System.Runtime.InteropServices;
using NUnit.Framework;
using SharpProof.Host;

namespace SharpProof.Worker.Test;

[TestFixture]
[Platform("Linux")]
public sealed class WindowsHostPolicyTests
{
    [TestCase(Architecture.X64, "win-x64")]
    [TestCase(Architecture.Arm64, "win-arm64")]
    [TestCase(Architecture.X86, "win-x86")]
    public async Task NativeHostUsesRuntimeArchitectureAndEmbeddedContract(Architecture architecture, string rid)
    {
        ArgumentNullException.ThrowIfNull(rid);

        Assert.That(
            (await ContainerContract.ValidateHostRequiredAsync(true, false, architecture, architecture, TestContext.CurrentContext.CancellationToken)).Platform,
            Is.EqualTo(rid)
        );
        await Assert.ThatAsync(
            async () => await ContainerContract.ValidateHostRequiredAsync(false, false, architecture, architecture, TestContext.CurrentContext.CancellationToken),
            Throws.TypeOf<PlatformNotSupportedException>()
        );
    }

    [TestCase(Architecture.Arm64, Architecture.X64)]
    [TestCase(Architecture.X64, Architecture.Arm64)]
    [TestCase(Architecture.Arm, Architecture.Arm)]
    public async Task WindowsRejectsTranslatedOrUnsupportedHosts(Architecture host, Architecture process)
    {
        await Assert.ThatAsync(
            async () => await ContainerContract.ValidateHostRequiredAsync(true, false, host, process, TestContext.CurrentContext.CancellationToken),
            Throws.TypeOf<PlatformNotSupportedException>()
        );
    }

    [TestCase(Architecture.X64, "win-x64")]
    [TestCase(Architecture.Arm64, "win-arm64")]
    [TestCase(Architecture.X86, "win-x86")]
    public async Task WindowsDllPathBelongsToPackageAndIgnoresNativeRoot(Architecture architecture, string rid)
    {
        ArgumentNullException.ThrowIfNull(rid);

        using var temporary = new TempDirectory("SharpProof.WindowsPath.");
        var tools = Path.Combine(temporary.FullName, "tools");
        var assembly = Path.Combine(tools, "net10", "SharpProof.Host.dll");
        var contract = await ContainerContract.ValidateWindowsRequiredAsync(architecture, TestContext.CurrentContext.CancellationToken);

        Assert.That(
            ContainerContract.ResolveZ3LibraryPath(contract, true, assembly, "/untrusted/native"),
            Is.EqualTo(Path.Combine(tools, "native", rid, "libz3.dll"))
        );
        Assert.Throws<ArgumentException>(() => PublicationLease.CanonicalMember(temporary.FullName, true));
        Assert.Throws<ArgumentException>(
            () => PublicationLease.CanonicalMember(Path.Combine(temporary.FullName, "ambiguous. ", "result.json"), true)
        );
    }

    [TestCase("../outside")]
    [TestCase("win-x64/../../outside")]
    [TestCase("/absolute/outside")]
    [TestCase("linux-arm64")]
    [TestCase("WIN-ARM64")]
    public async Task WindowsNativePathRejectsUnvalidatedRuntimeIdentifiers(string platform)
    {
        ArgumentNullException.ThrowIfNull(platform);

        using var temporary = new TempDirectory("SharpProof.WindowsPath.Invalid.");
        var assembly = Path.Combine(temporary.FullName, "tools", "net10", "SharpProof.Host.dll");
        var contract = (await ContainerContract.ValidateWindowsRequiredAsync(Architecture.X64, TestContext.CurrentContext.CancellationToken)) with { Platform = platform };

        Assert.Throws<InvalidDataException>(
            () => ContainerContract.ResolveZ3LibraryPath(contract, true, assembly, "/untrusted/native")
        );
    }

    [Test]
    public async Task VerifiedAbsolutePathLoaderLoadsTheExplicitLibrary()
    {
        // Unix ignores Windows DLL search flags; the native Windows consumer
        // exercises the same API with the pinned DLL and real dependencies.
        await using var stream = File.OpenRead(await ContainerContract.ResolveZ3LibraryRequiredAsync(TestContext.CurrentContext.CancellationToken));
        var handle = ContainerContract.LoadVerifiedZ3Library(stream, true);
        try
        {
            Assert.That(NativeLibrary.GetExport(handle, "Z3_get_version"), Is.Not.EqualTo(IntPtr.Zero));
        }
        finally
        {
            NativeLibrary.Free(handle);
        }
    }

    [TestCase(@"\\server\share\result.json")]
    [TestCase("C")]
    [TestCase(@"C:/result.json")]
    [TestCase(@"C:\folder\result.json:stream")]
    [TestCase(@"C:\folder\ALIAS~1.JSO")]
    [TestCase(@"C:\folder\trailing.")]
    [TestCase("C:\\folder\\trailing ")]
    [TestCase(@"C:\folder\CON.json")]
    [TestCase(@"C:\folder\PRN.json")]
    [TestCase(@"C:\folder\AUX.json")]
    [TestCase(@"C:\folder\NUL.json")]
    [TestCase(@"C:\folder\COM1.json")]
    [TestCase(@"C:\folder\LPT9.json")]
    [TestCase("C:\\folder\\COM\u00b9.json")]
    [TestCase("C:\\folder\\COM\u00b2.json")]
    [TestCase("C:\\folder\\COM\u00b3.json")]
    [TestCase("C:\\folder\\LPT\u00b9.json")]
    [TestCase("C:\\folder\\LPT\u00b2.json")]
    [TestCase("C:\\folder\\LPT\u00b3.json")]
    [TestCase("C:\\COM\u00b9\\result.json")]
    [TestCase("C:\\folder\\lpt\u00b2.txt")]
    public void WindowsPathAliasesAndDevicesAreRejected(string path)
    {
        ArgumentNullException.ThrowIfNull(path);

        Assert.Throws<ArgumentException>(() => PublicationLease.ValidateWindowsMember(path, _ => true, _ => false));
    }

    [TestCase(@"C:\PROGRA~1\result.json")]
    [TestCase(@"C:\folder\RESULT~1.JSO")]
    [TestCase(@"C:\folder\A~12")]
    [TestCase(@"C:\folder\MYB3F2~1.TXT")]
    public void WindowsShortNameAliasesAreRejected(string path)
    {
        ArgumentNullException.ThrowIfNull(path);

        Assert.Throws<ArgumentException>(() => PublicationLease.ValidateWindowsMember(path, _ => true, _ => false));
    }

    // A tilde in an ordinary long name is not an 8.3 alias.
    [TestCase(@"C:\Users\me\~work\result.json")]
    [TestCase(@"C:\folder\backup~\result.json")]
    [TestCase(@"C:\folder\my~project~files\result.json")]
    [TestCase(@"C:\folder\report~1.final.json")]
    [TestCase(@"C:\folder\averylongname~1\result.json")]
    [TestCase(@"C:\folder\name~x1\result.json")]
    public void WindowsLongNamesMayContainATilde(string path)
    {
        ArgumentNullException.ThrowIfNull(path);

        Assert.DoesNotThrow(() => PublicationLease.ValidateWindowsMember(path, _ => true, _ => false));
    }

    [Test]
    public void WindowsVolumeRejectionNamesTheVolume()
    {
        var rejection = Assert.Throws<ArgumentException>(
            () => PublicationLease.ValidateWindowsMember(@"Q:\folder\result.json", _ => false, _ => false)
        );
        Assert.That(rejection!.Message, Does.Contain("fixed local NTFS or ReFS volume").And.Contain(@"Q:\"));
    }

    [TestCase("NTFS", true)]
    [TestCase("ntfs", true)]
    [TestCase("ReFS", true)]
    [TestCase("refs", true)]
    [TestCase("FAT32", false)]
    [TestCase("exFAT", false)]
    [TestCase("", false)]
    [TestCase(null, false)]
    public void WindowsDriveFormatAcceptsNtfsAndRefsDevDrivesOnly(string? format, bool expected)
    {
        Assert.That(PublicationLease.IsSupportedWindowsDriveFormat(format), Is.EqualTo(expected));
    }

    [Test]
    public void NativeStagingDirectoryHonorsAllowlistedCacheRootAndRejectsRelativePaths()
    {
        using var temporary = new TempDirectory("SharpProof.NativeCache.");
        var nested = Path.Combine(temporary.FullName, "approved", "stage");
        var staged = NativeStagingDirectory.CreateSubdirectory(nested);
        try
        {
            Assert.That(staged.Exists, Is.True);
            Assert.That(staged.Parent!.FullName, Is.EqualTo(Path.GetFullPath(nested)));
        }
        finally
        {
            if (staged.Exists)
            {
                staged.Delete(recursive: true);
            }
        }

        var defaultStaged = NativeStagingDirectory.CreateSubdirectory(string.Empty);
        try
        {
            Assert.That(defaultStaged.Exists, Is.True);
        }
        finally
        {
            if (defaultStaged.Exists)
            {
                defaultStaged.Delete(recursive: true);
            }
        }

        Assert.Throws<ArgumentNullException>(() => NativeStagingDirectory.ValidateRootPath(null!));
        Assert.Throws<ArgumentException>(() => NativeStagingDirectory.ValidateRootPath("relative/cache"));
        Assert.Throws<ArgumentException>(() => NativeStagingDirectory.ValidateRootPath("   "));

        var startInfo = new System.Diagnostics.ProcessStartInfo();
        TrustedChildEnvironment.Apply(startInfo, validatedDotNetHostPath: null, name =>
            name == HostEnvironmentVariables.NativeCacheDir ? nested : null
        );

        Assert.That(startInfo.Environment[HostEnvironmentVariables.NativeCacheDir], Is.EqualTo(nested));
    }

    [TestCase("/", "/", true)]
    [TestCase("/tmp/result.json", "/", true)]
    [TestCase("/tmp/result.json", "/tmp", true)]
    [TestCase("/tmp/result.json", "/tmp/", true)]
    [TestCase("/tmp-other/result.json", "/tmp", false)]
    public void PublicationContainmentPreservesFilesystemRoots(string path, string directory, bool expected)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(directory);

        Assert.That(PublicationPaths.IsWithin(path, directory, PublicationPaths.Comparison), Is.EqualTo(expected));
    }

    [Test]
    public void WindowsPublicationRequiresLocalNtfsAndNoReparsePoints()
    {
        const string path = @"C:\folder with spaces\result.json";

        Assert.Throws<ArgumentException>(() => PublicationLease.ValidateWindowsMember(path, _ => false, _ => false));
        Assert.Throws<ArgumentException>(() => PublicationLease.ValidateWindowsMember(path, _ => true, _ => true));

        var visited = ImmutableArray.CreateBuilder<string>();

        Assert.DoesNotThrow(
            () =>
                    PublicationLease.ValidateWindowsMember(
                        path,
                        root => (root == @"C:\"),
                        member =>
                        {
                            ArgumentNullException.ThrowIfNull(member);
                            visited.Add(member);
                            return false;
                        }
                    )
        );
        Assert.That(visited.ToImmutable(), Is.EqualTo(ImmutableArray.Create(@"C:\folder with spaces", path)));
        Assert.That(PublicationLease.IsLocalNtfs("/"), Is.False);
    }

    [Test]
    public async Task FilesystemAdapterDistinguishesRegularMissingAndLinkedEntries()
    {
        using var temporary = new TempDirectory("SharpProof.WindowsFs.");
        var file = Path.Combine(temporary.FullName, "file");
        await File.WriteAllTextAsync(file, "test", TestContext.CurrentContext.CancellationToken);
        var link = Path.Combine(temporary.FullName, "link");
        File.CreateSymbolicLink(link, file);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(PublicationLease.IsReparsePoint(file), Is.False);
            Assert.That(PublicationLease.IsReparsePoint(link), Is.True);
            Assert.That(PublicationLease.IsReparsePoint(temporary.FullName), Is.False);
            Assert.That(PublicationLease.IsReparsePoint(Path.Combine(temporary.FullName, "missing")), Is.False);
            Assert.That(PublicationPaths.Comparer.Equals("path", "PATH"), Is.False);
        }
    }
}
