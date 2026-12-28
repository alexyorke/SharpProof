using System.Collections.Immutable;
using System.IO.Compression;
using System.Xml.Linq;
using NUnit.Framework;

namespace SharpProof.Package.Test;

[SetUpFixture]
public sealed class PackagedProductFeedLifecycle
{
    [OneTimeTearDown]
    public void RemoveFeed()
    {
        PackageLayoutSmokeTests.DisposeSharedPackageCache();
        FinalCompilationProbeTests.DisposeSharedPackageCache();
    }
}

internal sealed class PackagedProductFeed
{
    internal const string AttributesPackageId = "SharpProof.Attributes";
    internal const string MainPackageId = "SharpProof";
    internal const string VerifierPackageId =
        "SharpProof.Verifier";
    internal const string PackageSourceEnvironmentVariable =
        "SHARPPROOF_PACKAGE_SOURCE";

    private static readonly ImmutableArray<string> s_expectedPackageIds = [
        AttributesPackageId,
        MainPackageId,
        VerifierPackageId
    ];
    private static readonly Lazy<Task<PackagedProductFeed>> s_shared = new(CreateAsync);

    private PackagedProductFeed(
        string source,
        ImmutableArray<PackagedPackage> packages,
        ImmutableArray<PackagedPackage> symbolPackages)
    {
        ArgumentOutOfRangeException.ThrowIfEqual(packages.IsDefault, true);
        System.ArgumentNullException.ThrowIfNull(source);
        ArgumentOutOfRangeException.ThrowIfEqual(symbolPackages.IsDefault, true);
        Source = source;
        Packages = packages;
        SymbolPackages = symbolPackages;
    }

    internal string Source
    {
        get;
    }
    internal ImmutableArray<PackagedPackage> Packages
    {
        get;
    }
    internal ImmutableArray<PackagedPackage> SymbolPackages
    {
        get;
    }
    internal string Version => Packages[0].Version;

    internal static Task<PackagedProductFeed> GetAsync()
    {
        return s_shared.Value.WaitAsync(TestContext.CurrentContext.CancellationToken);
    }

    internal PackagedPackage GetPackage(string id)
    {
        System.ArgumentNullException.ThrowIfNull(id);
        return Packages.Single(package =>
            string.Equals(package.Id, id, StringComparison.Ordinal));
    }

    internal string GetPackagePath(string id)
    {
        System.ArgumentNullException.ThrowIfNull(id);
        return GetPackage(id).Path;
    }

    internal string GetSymbolPackagePath(string id)
    {
        System.ArgumentNullException.ThrowIfNull(id);
        return SymbolPackages.Single(package =>
            string.Equals(package.Id, id, StringComparison.Ordinal)).Path;
    }

    private static async Task<PackagedProductFeed> CreateAsync()
    {
        var suppliedSource = Environment.GetEnvironmentVariable(PackageSourceEnvironmentVariable);
        if (string.IsNullOrWhiteSpace(suppliedSource))
        {
            Assert.Ignore($"Set {PackageSourceEnvironmentVariable} to a directory of SharpProof packages and symbols.");
        }

        var source = Path.GetFullPath(suppliedSource);
        var packages = await ReadPackagesAsync(source, ".nupkg");
        var symbolPackages = await ReadPackagesAsync(source, ".snupkg");
        ValidatePackages(packages, "package", s_expectedPackageIds);
        ValidatePackages(symbolPackages, "symbol package", [AttributesPackageId, VerifierPackageId]);
        if (!string.Equals(
                packages[0].Version,
                symbolPackages[0].Version,
                StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                "All SharpProof packages and symbol packages must have " +
                "the same version.");
        }

        return new PackagedProductFeed(
            source,
            packages,
            symbolPackages);
    }

    private static async Task<ImmutableArray<PackagedPackage>> ReadPackagesAsync(
        string source,
        string extension)
    {
        System.ArgumentNullException.ThrowIfNull(extension);
        System.ArgumentNullException.ThrowIfNull(source);
        var packages = ImmutableArray.CreateBuilder<PackagedPackage>();
        foreach (var path in Directory.EnumerateFiles(source))
        {
            if (string.Equals(Path.GetExtension(path), extension, StringComparison.OrdinalIgnoreCase))
            {
                packages.Add(await ReadPackageAsync(path));
            }
        }
        return [.. packages.OrderBy(package => s_expectedPackageIds.IndexOf(package.Id))];
    }

    private static void ValidatePackages(
        ImmutableArray<PackagedPackage> packages,
        string kind,
        ImmutableArray<string> expectedIds)
    {
        ArgumentOutOfRangeException.ThrowIfEqual(expectedIds.IsDefault, true);
        System.ArgumentNullException.ThrowIfNull(kind);
        if (!packages.Select(static package => package.Id)
                .SequenceEqual(expectedIds, StringComparer.Ordinal))
        {
            throw new InvalidOperationException(
                "The package source must contain exactly one " + kind +
                " for " +
                string.Join(", ", expectedIds) + ". Found: " +
                string.Join(
                    ", ",
                    packages.Select(static package =>
                        package.Id + " " + package.Version)));
        }

        if (packages.Select(static package => package.Version)
                .Distinct(StringComparer.Ordinal).Count() != 1)
        {
            throw new InvalidOperationException(
                "All SharpProof " + kind + "s must have the same version.");
        }
    }

    private static async Task<PackagedPackage> ReadPackageAsync(string path)
    {
        System.ArgumentNullException.ThrowIfNull(path);
        // A single canceled test must not cancel the feed shared by the rest of the suite.
        var document = await PackageNuspecReader.ReadAsync(path, CancellationToken.None);
        var metadata = document.Root?.Elements()
            .Single(element =>
                element.Name.LocalName == "metadata") ??
            throw new InvalidDataException(
                "Package nuspec metadata was not found: " + path);
        var id = metadata.Elements()
            .Single(element => element.Name.LocalName == "id").Value;
        var version = metadata.Elements()
            .Single(element => element.Name.LocalName == "version").Value;
        return new PackagedPackage(id, version, path);
    }
}

internal sealed record PackagedPackage(
    string Id,
    string Version,
    string Path)
{
    public string Id { get; init; } = Id ?? throw new System.ArgumentNullException(nameof(Id));
    public string Version { get; init; } = Version ?? throw new System.ArgumentNullException(nameof(Version));
    public string Path { get; init; } = Path ?? throw new System.ArgumentNullException(nameof(Path));
}

internal static class PackageNuspecReader
{
    internal static async Task<XDocument> ReadAsync(string packagePath, CancellationToken cancellationToken)
    {
        System.ArgumentNullException.ThrowIfNull(packagePath);
        await using var archive = await ZipFile.OpenReadAsync(packagePath, cancellationToken);
        var nuspec = archive.Entries.Single(entry =>
            entry.FullName.EndsWith(
                ".nuspec",
                StringComparison.OrdinalIgnoreCase));
        await using var stream = await nuspec.OpenAsync(cancellationToken);
        return await XDocument.LoadAsync(stream, LoadOptions.None, cancellationToken);
    }
}
