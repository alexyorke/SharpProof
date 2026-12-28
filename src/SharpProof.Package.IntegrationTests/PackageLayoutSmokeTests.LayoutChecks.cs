using System.Collections.Immutable;
using System.IO.Compression;
using System.Reflection;
using System.Reflection.Metadata;
using System.Runtime.Loader;
using System.Security;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using NUnit.Framework;
using SharpProof.CompilerArtifact;
using SharpProof.CompilerProbe.TestAsset;
using SharpProof.Worker;

namespace SharpProof.Package.Test;

public sealed partial class PackageLayoutSmokeTests
{
    private static async Task VerifyPackageGraphAsync(PackagedProductFeed feed)
    {
        System.ArgumentNullException.ThrowIfNull(feed);
        var expectedDependencyBuilder = ImmutableDictionary.CreateBuilder<string, ImmutableArray<(string Id, string Version)>>(StringComparer.Ordinal);
        expectedDependencyBuilder[PackagedProductFeed.AttributesPackageId] = [];
        expectedDependencyBuilder[PackagedProductFeed.MainPackageId] =
        [
            (PackagedProductFeed.VerifierPackageId, "[" + feed.Version + "]")
        ];
        expectedDependencyBuilder[PackagedProductFeed.VerifierPackageId] =
        [
            (PackagedProductFeed.AttributesPackageId, "[" + feed.Version + "]")
        ];
        var expectedDependencies = expectedDependencyBuilder.ToImmutable();
        foreach (var package in feed.Packages)
        {
            await using var archive = await ZipFile.OpenReadAsync(package.Path, TestContext.CurrentContext.CancellationToken);
            var nuspec = archive.Entries.Single(entry =>
                entry.FullName.EndsWith(
                    ".nuspec",
                    StringComparison.OrdinalIgnoreCase));
            await using var stream = await nuspec.OpenAsync(TestContext.CurrentContext.CancellationToken);
            var document = await XDocument.LoadAsync(stream, LoadOptions.None, TestContext.CurrentContext.CancellationToken);
            var metadata = document.Descendants().Single(element =>
                element.Name.LocalName == "metadata");
            Assert.That(
                metadata.Elements().Single(element =>
                    element.Name.LocalName == "id").Value,
                Is.EqualTo(package.Id));
            Assert.That(
                metadata.Elements().Single(element =>
                    element.Name.LocalName == "version").Value,
                Is.EqualTo(feed.Version));
            Assert.That(
                metadata.Elements().Single(element =>
                    element.Name.LocalName == "icon").Value,
                Is.EqualTo("icon.png"));
            await using (var icon = await archive.GetEntry("icon.png")!.OpenAsync(TestContext.CurrentContext.CancellationToken))
            {
                var header = new byte[24];
                await icon.ReadExactlyAsync(header, TestContext.CurrentContext.CancellationToken);
                Assert.That(header[..8], Is.EqualTo(PngSignature));
                Assert.That(System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(16, 4)), Is.EqualTo(128));
                Assert.That(System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(20, 4)), Is.EqualTo(128));
            }
            var authors = metadata.Elements().Single(element =>
                element.Name.LocalName == "authors").Value;
            if (package.Id is PackagedProductFeed.MainPackageId or
                PackagedProductFeed.VerifierPackageId)
            {
                Assert.That(
                    metadata.Elements().Single(element =>
                        element.Name.LocalName == "copyright").Value,
                    Is.EqualTo("Copyright (c) " + authors),
                    package.Id);
            }
            if (package.Id == PackagedProductFeed.MainPackageId)
            {
                var description = metadata.Elements().Single(element =>
                    element.Name.LocalName == "description").Value;
                var releaseNotes = metadata.Elements().Single(element =>
                    element.Name.LocalName == "releaseNotes").Value;
                Assert.That(description, Does.Contain("Alpine/musl").And.Contain("FreeBSD"));
                Assert.That(releaseNotes, Does.Contain("8.0.400+").And.Not.Contain("using the .NET 10 SDK"));
            }
            var dependencies = metadata.Descendants()
                .Where(element =>
                    element.Name.LocalName == "dependency")
                .ToImmutableArray();
            Assert.That(
                dependencies.Select(static dependency => (
                    Id: dependency.Attribute("id")?.Value,
                    Version: dependency.Attribute("version")?.Value)),
                Is.EqualTo(expectedDependencies[package.Id]),
                package.Id);
            // The main package hands the verifier's build files to its direct
            // consumer only: include="All" widens that one edge, and no
            // dependency filters assets.
            var main = package.Id == PackagedProductFeed.MainPackageId;
            foreach (var dependency in dependencies)
            {
                Assert.That(
                    dependency.Attributes()
                        .Select(static attribute =>
                            attribute.Name.LocalName),
                    Is.EquivalentTo(main ? [.. ExpectedDependencyAttributes, "include"] : ExpectedDependencyAttributes),
                    package.Id +
                    " dependency metadata must not filter assets.");
                Assert.That(dependency.Attribute("include")?.Value, Is.EqualTo(main ? "All" : null), package.Id);
            }
        }
    }

    private static async Task VerifyPackageLayoutsAsync(PackagedProductFeed feed)
    {
        System.ArgumentNullException.ThrowIfNull(feed);
        var attributes = feed.GetPackage(
            PackagedProductFeed.AttributesPackageId);
        await AssertArchiveLayoutAsync(
            attributes.Path,
            [
                "_rels/.rels",
                "[Content_Types].xml",
                "lib/net35/SharpProof.Attributes.dll",
                "lib/net35/SharpProof.Attributes.xml",
                "lib/net40/SharpProof.Attributes.dll",
                "lib/net40/SharpProof.Attributes.xml",
                "lib/net45/SharpProof.Attributes.dll",
                "lib/net45/SharpProof.Attributes.xml",
                "lib/netstandard2.0/SharpProof.Attributes.dll",
                "lib/netstandard2.0/SharpProof.Attributes.xml",
                "lib/net8.0/SharpProof.Attributes.dll",
                "lib/net8.0/SharpProof.Attributes.xml",
                "LICENSE",
                "icon.png",
                "package/services/metadata/core-properties/" +
                    "<generated>.psmdcp",
                "README.md",
                "SharpProof.Attributes.nuspec"
            ]);

        var portable = feed.GetPackage(
            PackagedProductFeed.MainPackageId);
        await AssertArchiveLayoutAsync(
            portable.Path,
            [
                "_rels/.rels",
                "[Content_Types].xml",
                "LICENSE",
                "icon.png",
                "package/services/metadata/core-properties/" +
                    "<generated>.psmdcp",
                "README.md",
                "SharpProof.nuspec",
                "THIRD-PARTY-NOTICES.txt"
            ]);

        var verifier = feed.GetPackage(
            PackagedProductFeed.VerifierPackageId);
        await AssertArchiveLayoutAsync(
            verifier.Path,
            [
                "_rels/.rels",
                "[Content_Types].xml",
                "build/SharpProof.ConsumerContract.props",
                "build/SharpProof.props",
                "build/SharpProof.targets",
                "build/SharpProof.Verifier.props",
                "build/SharpProof.Verifier.defaults.props",
                "build/SharpProof.Verifier.targets",
                "LICENSE",
                "icon.png",
                "package/services/metadata/core-properties/" +
                    "<generated>.psmdcp",
                "README.md",
                "SharpProof.Verifier.nuspec",
                "THIRD-PARTY-NOTICES.txt",
                .. ExpectedConditionalAnalyzerEntries,
                .. ExpectedSharedWorkerEntries,
                "tools/net472/SharpProof.BuildTasks.dll",
                .. ExpectedLocalizedCultures.Select(static culture => "tools/net472/" + culture + "/SharpProof.BuildTasks.resources.dll"),
                .. ExpectedToolEntries.Select(static entry => entry.Replace("tools/net10/", "tools/net6/", StringComparison.Ordinal)),
                .. ExpectedToolEntries.Select(static entry => entry.Replace("tools/net10/", "tools/net8/", StringComparison.Ordinal)),
                .. ExpectedToolEntries,
                .. ExpectedNativeZ3Entries
            ]);
        await VerifyVerifierLayoutAsync(verifier.Path);
        await VerifyPortableLayoutAsync(verifier.Path);

        var allEntries = ImmutableArray.CreateBuilder<(string Id, string FullName)>();
        foreach (var package in feed.Packages)
        {
            System.ArgumentNullException.ThrowIfNull(package);
            await using var archive = await ZipFile.OpenReadAsync(package.Path, TestContext.CurrentContext.CancellationToken);
            allEntries.AddRange(archive.Entries.Select(entry => (package.Id, entry.FullName)));
        }
        Assert.That(
            allEntries.Where(static entry =>
                entry.FullName.EndsWith(
                    "/SharpProof.Attributes.dll",
                    StringComparison.OrdinalIgnoreCase)),
            Is.EquivalentTo([
                (PackagedProductFeed.AttributesPackageId, "lib/net35/SharpProof.Attributes.dll"),
                (PackagedProductFeed.AttributesPackageId, "lib/net40/SharpProof.Attributes.dll"),
                (PackagedProductFeed.AttributesPackageId, "lib/net45/SharpProof.Attributes.dll"),
                (PackagedProductFeed.AttributesPackageId, "lib/netstandard2.0/SharpProof.Attributes.dll"),
                (PackagedProductFeed.AttributesPackageId, "lib/net8.0/SharpProof.Attributes.dll")
            ]));
        Assert.That(
            allEntries.Where(static entry =>
                IsNativeZ3(entry.FullName)),
            Is.EquivalentTo(ExpectedNativeZ3Entries.Select(static entry =>
                (PackagedProductFeed.VerifierPackageId, entry))));
    }

    private static async Task AssertArchiveLayoutAsync(
        string packagePath,
        ImmutableArray<string> expectedEntries)
    {
        if (expectedEntries.IsDefault)
        { throw new ArgumentException("Array must be initialized.", nameof(expectedEntries)); }
        System.ArgumentNullException.ThrowIfNull(packagePath);
        await using var archive = await ZipFile.OpenReadAsync(packagePath, TestContext.CurrentContext.CancellationToken);
        var entries = archive.Entries
            .Select(static entry =>
                NormalizeGeneratedPackageEntry(entry.FullName))
            .ToImmutableArray();
        Assert.That(
            entries,
            Is.EquivalentTo(expectedEntries),
            Path.GetFileName(packagePath));
    }

    private static async Task VerifySymbolPackagePairAsync(
        string packagePath,
        string symbolPackagePath,
        string nuspecName,
        string commit)
    {
        System.ArgumentNullException.ThrowIfNull(commit);
        System.ArgumentNullException.ThrowIfNull(nuspecName);
        System.ArgumentNullException.ThrowIfNull(packagePath);
        System.ArgumentNullException.ThrowIfNull(symbolPackagePath);
        await using var package = await ZipFile.OpenReadAsync(packagePath, TestContext.CurrentContext.CancellationToken);
        var packageEntries = package.Entries
            .Select(static entry => entry.FullName)
            .ToImmutableArray();
        Assert.That(
            packageEntries,
            Has.None.EndsWith(".pdb"),
            Path.GetFileName(packagePath));
        var expectedPdbEntries = packageEntries
            .Where(static entry =>
                entry.EndsWith(".dll", StringComparison.Ordinal) &&
                !entry.EndsWith(".resources.dll", StringComparison.Ordinal) &&
                Path.GetFileName(entry).StartsWith(
                    "SharpProof.",
                    StringComparison.Ordinal))
            .Select(static entry => entry[..^".dll".Length] + ".pdb")
            .Order(StringComparer.Ordinal)
            .ToImmutableArray();
        Assert.That(
            expectedPdbEntries,
            Is.Not.Empty,
            Path.GetFileName(packagePath));
        await AssertArchiveLayoutAsync(
            symbolPackagePath,
            [
                "_rels/.rels",
                "[Content_Types].xml",
                "package/services/metadata/core-properties/" +
                    "<generated>.psmdcp",
                nuspecName,
                .. expectedPdbEntries
            ]);

        await using var symbols = await ZipFile.OpenReadAsync(symbolPackagePath, TestContext.CurrentContext.CancellationToken);
        foreach (var pdbEntry in expectedPdbEntries)
        {
            var entry = symbols.GetEntry(pdbEntry) ??
                throw new InvalidDataException(
                    "Symbol package entry was not found: " + pdbEntry);
            await VerifyPortablePdbSourceLinkAsync(entry, commit);
        }
    }

    private static async Task VerifyPortablePdbSourceLinkAsync(
        ZipArchiveEntry entry,
        string commit)
    {
        System.ArgumentNullException.ThrowIfNull(commit);
        System.ArgumentNullException.ThrowIfNull(entry);
        using var image = new MemoryStream();
        await using (var stream = await entry.OpenAsync(TestContext.CurrentContext.CancellationToken))
        {
            await stream.CopyToAsync(image, TestContext.CurrentContext.CancellationToken);
        }

        image.Position = 0;
        using var provider =
            MetadataReaderProvider.FromPortablePdbStream(
                image,
                MetadataStreamOptions.LeaveOpen);
        var reader = provider.GetMetadataReader();
        var embeddedSourceKind = new Guid(
            "0E8A571B-6926-466E-B4AD-8AB04611F5FE");
        Assert.That(reader.Documents.Count, Is.GreaterThan(0), entry.FullName);
        foreach (var handle in reader.Documents)
        {
            var embeddedSources = reader.GetCustomDebugInformation(handle)
                .Select(reader.GetCustomDebugInformation)
                .Count(information =>
                    reader.GetGuid(information.Kind) == embeddedSourceKind);
            Assert.That(
                embeddedSources,
                Is.EqualTo(1),
                entry.FullName + ": " +
                    reader.GetString(reader.GetDocument(handle).Name));
        }

        var sourceLinks = reader.CustomDebugInformation
            .Select(reader.GetCustomDebugInformation)
            .Where(information =>
                reader.GetGuid(information.Kind) == SourceLinkKind)
            .ToImmutableArray();
        Assert.That(
            sourceLinks,
            Has.Length.EqualTo(1),
            entry.FullName);
        var json = Encoding.UTF8.GetString(
            reader.GetBlobBytes(sourceLinks[0].Value));
        using var document = JsonDocument.Parse(json);
        Assert.That(
            document.RootElement.ValueKind,
            Is.EqualTo(JsonValueKind.Object),
            entry.FullName);
        var documents = document.RootElement
            .GetProperty("documents");
        Assert.That(
            documents.ValueKind,
            Is.EqualTo(JsonValueKind.Object),
            entry.FullName);
        var mappings = documents
            .EnumerateObject()
            .ToImmutableArray();
        Assert.That(mappings, Is.Not.Empty, entry.FullName);
        var expectedUrl =
            "https://raw.githubusercontent.com/alexyorke/" +
            "SharpProof/" + commit + "/*";
        Assert.That(
            mappings.Select(static mapping =>
                ((mapping.Value.ValueKind == System.Text.Json.JsonValueKind.Undefined) ? throw new System.ArgumentException("Value must be initialized.", nameof(mapping)) : (mapping.Name.Replace('\\', '/')))),
            Has.All.EndsWith("/*"),
            entry.FullName);
        Assert.That(
            mappings.Select(static mapping =>
                ((mapping.Value.ValueKind == System.Text.Json.JsonValueKind.Undefined) ? throw new System.ArgumentException("Value must be initialized.", nameof(mapping)) : (mapping.Value.GetString()))),
            Is.All.EqualTo(expectedUrl),
            entry.FullName);
    }

    private static async Task VerifyRepositoryMetadataAsync(
        string packagePath,
        string commit)
    {
        System.ArgumentNullException.ThrowIfNull(commit);
        System.ArgumentNullException.ThrowIfNull(packagePath);
        var document = await PackageNuspecReader.ReadAsync(packagePath, TestContext.CurrentContext.CancellationToken);
        var repository = document.Descendants().Single(element =>
            element.Name.LocalName == "repository");
        Assert.That(
            repository.Attribute("type")?.Value,
            Is.EqualTo("git"),
            Path.GetFileName(packagePath));
        Assert.That(
            repository.Attribute("url")?.Value,
            Is.EqualTo(
                "https://github.com/alexyorke/SharpProof"),
            Path.GetFileName(packagePath));
        Assert.That(
            repository.Attribute("commit")?.Value,
            Is.EqualTo(commit),
            Path.GetFileName(packagePath));
    }

    private static string NormalizeGeneratedPackageEntry(string entry)
    {
        const string coreProperties =
            "package/services/metadata/core-properties/";
        if (entry.StartsWith(coreProperties, StringComparison.Ordinal) &&
            entry.EndsWith(".psmdcp", StringComparison.Ordinal))
        {
            return coreProperties + "<generated>.psmdcp";
        }

        return entry;
    }

    private static bool IsNativeZ3(string entry)
    {
        System.ArgumentNullException.ThrowIfNull(entry);
        var fileName = Path.GetFileName(entry);
        if (fileName.EndsWith(".br", StringComparison.OrdinalIgnoreCase))
        {
            fileName = fileName[..^".br".Length];
        }
        return string.Equals(
                fileName,
                "libz3.dll",
                StringComparison.OrdinalIgnoreCase) ||
            string.Equals(
                fileName,
                "libz3.so",
                StringComparison.OrdinalIgnoreCase) ||
            string.Equals(
                fileName,
                "libz3.dylib",
                StringComparison.OrdinalIgnoreCase);
    }

    private static async Task VerifyPortableLayoutAsync(string packagePath)
    {
        System.ArgumentNullException.ThrowIfNull(packagePath);
        await using var archive = await ZipFile.OpenReadAsync(packagePath, TestContext.CurrentContext.CancellationToken);
        var entries = archive.Entries
            .Select(static entry => entry.FullName)
            .ToImmutableArray();
        var analyzerEntries = entries
            .Where(entry => entry.StartsWith(
                "analyzers/dotnet/cs/",
                StringComparison.Ordinal))
            .ToImmutableArray();
        var conditionalAnalyzerEntries = entries
            .Where(entry => entry.StartsWith(
                "tools/analyzers/dotnet/cs/",
                StringComparison.Ordinal))
            .ToImmutableArray();
        var collectorEntries = entries
            .Where(entry => entry.StartsWith(
                "tools/collector/",
                StringComparison.Ordinal))
            .ToImmutableArray();
        var sharedEntries = entries
            .Where(entry => entry.StartsWith(
                "tools/shared/netstandard2.0/",
                StringComparison.Ordinal))
            .ToImmutableArray();
        Assert.That(analyzerEntries, Is.Empty);
        Assert.That(
            conditionalAnalyzerEntries,
            Is.EquivalentTo(
                ExpectedConditionalAnalyzerEntries.Where(static entry =>
                    entry.StartsWith(
                        "tools/analyzers/dotnet/cs/",
                        StringComparison.Ordinal))));
        Assert.That(
            collectorEntries,
            Is.EquivalentTo(
                ExpectedConditionalAnalyzerEntries.Where(static entry =>
                    entry.StartsWith(
                        "tools/collector/",
                        StringComparison.Ordinal))));
        Assert.That(
            sharedEntries,
            Is.EquivalentTo(
                ExpectedConditionalAnalyzerEntries.Where(static entry =>
                    entry.StartsWith(
                        "tools/shared/netstandard2.0/",
                        StringComparison.Ordinal))));
        Assert.That(
            conditionalAnalyzerEntries
                .Concat(collectorEntries)
                .Concat(sharedEntries),
            Has.None.Matches<string>(
                entry =>
                    entry.Contains("Microsoft.Z3", StringComparison.Ordinal) ||
                    entry.Contains("libz3", StringComparison.OrdinalIgnoreCase) ||
                    entry.Contains("NativeSmtLocator", StringComparison.Ordinal)));

        Assert.That(
            entries,
            Does.Contain("build/SharpProof.ConsumerContract.props"));
        Assert.That(
            entries,
            Does.Contain("build/SharpProof.props"));
        Assert.That(
            entries,
            Does.Contain("build/SharpProof.targets"));
        Assert.That(
            await ReadArchiveTextAsync(
                archive,
                "build/SharpProof.props"),
            Does.Contain(
                    "$(MSBuildThisFileDirectory)../tools/analyzers/dotnet/cs")
                .And.Contain(
                    "$(MSBuildThisFileDirectory)../tools/collector")
                .And.Contain(
                    "$(MSBuildThisFileDirectory)../tools/shared/netstandard2.0")
                .And.Not.Contain(@"..\tools\analyzers"));
        Assert.That(
            await ReadArchiveTextAsync(
                archive,
                "build/SharpProof.targets"),
            Does.Not.Contain("*.dll")
                .And.Contain(
                    "<SharpProofAnalyzerRole>EntryPoint</SharpProofAnalyzerRole>")
                .And.Contain(
                    "<SharpProofAnalyzerRole>Dependency</SharpProofAnalyzerRole>")
                .And.Contain(
                    "<SharpProofAnalyzerRole>Collector</SharpProofAnalyzerRole>")
                .And.Contain(
                    "<SharpProofAnalyzerRole>CollectorDependency</SharpProofAnalyzerRole>"));
        Assert.That(
            entries,
            Has.None.StartsWith("lib/"));
    }

    private static async Task VerifyVerifierLayoutAsync(string packagePath)
    {
        System.ArgumentNullException.ThrowIfNull(packagePath);
        await using var archive = await ZipFile.OpenReadAsync(packagePath, TestContext.CurrentContext.CancellationToken);
        var entries = archive.Entries
            .Select(static entry => entry.FullName)
            .ToImmutableArray();
        var toolEntries = entries
            .Where(entry => entry.StartsWith(
                "tools/net10/",
                StringComparison.Ordinal))
            .ToImmutableArray();
        Assert.That(
            toolEntries,
            Is.EquivalentTo(ExpectedToolEntries));
        var sharedWorkerEntries = entries
            .Where(entry => entry.StartsWith(
                "tools/shared/worker/",
                StringComparison.Ordinal))
            .ToImmutableArray();
        Assert.That(
            sharedWorkerEntries,
            Is.EquivalentTo(ExpectedSharedWorkerEntries));
        var net8ToolEntries = entries
            .Where(entry => entry.StartsWith(
                "tools/net8/",
                StringComparison.Ordinal))
            .ToImmutableArray();
        Assert.That(
            net8ToolEntries,
            Is.EquivalentTo(ExpectedToolEntries.Select(static entry => entry.Replace("tools/net10/", "tools/net8/", StringComparison.Ordinal))));
        Assert.That(
            toolEntries,
            Does.Not.Contain(
                "tools/net10/Microsoft.CodeAnalysis.AnalyzerUtilities.dll"));
        Assert.That(
            toolEntries.Where(static entry =>
                entry.StartsWith(
                    "tools/net10/Microsoft.CodeAnalysis",
                    StringComparison.Ordinal) ||
                entry is
                    "tools/net10/SharpProof.Attributes.dll" or
                    "tools/net10/SharpProof.Compiler.Semantics.dll" or
                    "tools/net10/SharpProof.Frontend.dll"),
            Is.Empty);
        Assert.That(
            entries,
            Does.Contain(
                "build/SharpProof.Verifier.defaults.props"));
        Assert.That(
            await ReadArchiveTextAsync(
                archive,
                "build/SharpProof.Verifier.defaults.props"),
            Does.Contain(
                "<SharpProofVerifyQueryRlimit")
                .And.Contain(
                    "<SharpProofVerifyCacheMaximumBytes"));
        Assert.That(
            await ReadArchiveTextAsync(
                archive,
                "build/SharpProof.Verifier.props"),
            Does.Contain(
                "$(MSBuildThisFileDirectory)SharpProof.Verifier.defaults.props"));
        using var dependencies = JsonDocument.Parse(
            await ReadArchiveTextAsync(archive, "tools/net10/SharpProof.Worker.deps.json"));
        Assert.That(FindForbiddenWorkerDependencies(dependencies.RootElement), Is.Empty,
            "The worker dependency manifest must not reference compiler or application API assemblies.");

        Assert.That(
            entries.Where(static entry =>
                IsNativeZ3(entry)),
            Is.EquivalentTo(ExpectedNativeZ3Entries));
        await VerifyPinnedZ3PayloadAsync(archive);
    }

    [TestCase("Microsoft.CodeAnalysis/4.14.0", true)]
    [TestCase("Microsoft.CodeAnalysis.Common/4.14.0", true)]
    [TestCase("Microsoft.CodeAnalysis.CSharp/4.14.0", true)]
    [TestCase("SharpProof.Attributes/1.0.0-preview.2", true)]
    [TestCase("SharpProof.Compiler.Semantics/1.0.0-preview.2", true)]
    [TestCase("SharpProof.Frontend/1.0.0-preview.2", true)]
    [TestCase("Microsoft.Z3/4.12.2", false)]
    [TestCase("SharpProof.CompilerArtifact/1.0.0-preview.2", false)]
    public void WorkerDependencyGuardChecksVersionedLibraryAndTargetKeys(string dependency, bool forbidden)
    {
        ArgumentNullException.ThrowIfNull(dependency);
        foreach (var section in ImmutableArray.Create("libraries", "targets"))
        {
            var library = JsonSerializer.Serialize(dependency) + ": {}";
            var json = section == "libraries"
                ? "{\"libraries\": {" + library + "}, \"targets\": {}}"
                : "{\"libraries\": {}, \"targets\": {\".NETCoreApp,Version=v10.0\": {" + library + "}}}";
            using var document = JsonDocument.Parse(json);
            Assert.That(FindForbiddenWorkerDependencies(document.RootElement),
                forbidden ? Is.EqualTo(new[] { dependency }) : Is.Empty, section);
        }
    }

    private static ImmutableArray<string> FindForbiddenWorkerDependencies(JsonElement document)
    {
        if (document.ValueKind != JsonValueKind.Object)
        { throw new ArgumentException("Dependency document must be an object.", nameof(document)); }
        var keys = ImmutableArray.CreateBuilder<string>();
        foreach (var library in document.GetProperty("libraries").EnumerateObject())
        {
            keys.Add(library.Name);
        }
        foreach (var target in document.GetProperty("targets").EnumerateObject())
        {
            foreach (var library in target.Value.EnumerateObject())
            {
                keys.Add(library.Name);
            }
        }
        var forbidden = ImmutableArray.CreateBuilder<string>();
        foreach (var key in keys)
        {
            var id = key.Split('/')[0];
            if (id == "Microsoft.CodeAnalysis" || id.StartsWith("Microsoft.CodeAnalysis.", StringComparison.Ordinal) ||
                id is "SharpProof.Attributes" or "SharpProof.Compiler.Semantics" or "SharpProof.Frontend")
            {
                forbidden.Add(key);
            }
        }
        return forbidden.Distinct(StringComparer.Ordinal).ToImmutableArray();
    }

    private static async Task VerifyPinnedZ3PayloadAsync(ZipArchive archive)
    {
        System.ArgumentNullException.ThrowIfNull(archive);
        using var catalog = JsonDocument.Parse(await File.ReadAllTextAsync(
            Path.Combine(
                TestRepository.FindRoot(),
                "src",
                "SharpProof.Host",
                "toolchain.json"), TestContext.CurrentContext.CancellationToken));
        var z3 = catalog.RootElement.GetProperty("z3");
        await VerifyCompressedPackagePayloadAsync(
            archive,
            "tools/native/linux-x64/libz3.so.br",
            z3.GetProperty("libraryBytes").GetInt64(),
            z3.GetProperty("librarySha256").GetString()!);
        var linuxArm64 = z3.GetProperty("linuxArm64");
        await VerifyCompressedPackagePayloadAsync(
            archive,
            "tools/native/linux-arm64/libz3.so.br",
            linuxArm64.GetProperty("libraryBytes").GetInt64(),
            linuxArm64.GetProperty("librarySha256").GetString()!);
        var linuxMuslX64 = z3.GetProperty("linuxMuslX64");
        await VerifyCompressedPackagePayloadAsync(
            archive,
            "tools/native/linux-musl-x64/libz3.so.br",
            linuxMuslX64.GetProperty("libraryBytes").GetInt64(),
            linuxMuslX64.GetProperty("librarySha256").GetString()!);
        var linuxMuslArm64 = z3.GetProperty("linuxMuslArm64");
        await VerifyCompressedPackagePayloadAsync(
            archive,
            "tools/native/linux-musl-arm64/libz3.so.br",
            linuxMuslArm64.GetProperty("libraryBytes").GetInt64(),
            linuxMuslArm64.GetProperty("librarySha256").GetString()!);
        var freebsdX64 = z3.GetProperty("freebsdX64");
        await VerifyCompressedPackagePayloadAsync(
            archive,
            "tools/native/freebsd-x64/libz3.so.br",
            freebsdX64.GetProperty("libraryBytes").GetInt64(),
            freebsdX64.GetProperty("librarySha256").GetString()!);
        var freebsdArm64 = z3.GetProperty("freebsdArm64");
        await VerifyCompressedPackagePayloadAsync(
            archive,
            "tools/native/freebsd-arm64/libz3.so.br",
            freebsdArm64.GetProperty("libraryBytes").GetInt64(),
            freebsdArm64.GetProperty("librarySha256").GetString()!);
        var windows = z3.GetProperty("windows");
        await VerifyCompressedPackagePayloadAsync(
            archive,
            "tools/native/win-x64/libz3.dll.br",
            windows.GetProperty("libraryBytes").GetInt64(),
            windows.GetProperty("librarySha256").GetString()!);
        var windowsArm64 = z3.GetProperty("windowsArm64");
        await VerifyCompressedPackagePayloadAsync(
            archive,
            "tools/native/win-arm64/libz3.dll.br",
            windowsArm64.GetProperty("libraryBytes").GetInt64(),
            windowsArm64.GetProperty("librarySha256").GetString()!);
        var windowsX86 = z3.GetProperty("windowsX86");
        await VerifyCompressedPackagePayloadAsync(
            archive,
            "tools/native/win-x86/libz3.dll.br",
            windowsX86.GetProperty("libraryBytes").GetInt64(),
            windowsX86.GetProperty("librarySha256").GetString()!);
        await VerifyPackagePayloadAsync(
            archive,
            "tools/shared/worker/Microsoft.Z3.dll",
            z3.GetProperty("managedAssemblyBytes").GetInt64(),
            z3.GetProperty("managedAssemblySha256").GetString()!);
        foreach (var architecture in ImmutableArray.Create("arm64", "x64"))
        {
            var mac = catalog.RootElement.GetProperty("macos").GetProperty(architecture);
            await VerifyCompressedPackagePayloadAsync(
                archive,
                $"tools/native/osx-{architecture}/libz3.dylib.br",
                mac.GetProperty("libraryBytes").GetInt64(),
                mac.GetProperty("librarySha256").GetString()!);
        }
    }

    private static async Task VerifyCompressedPackagePayloadAsync(
        ZipArchive archive,
        string path,
        long expectedBytes,
        string expectedSha256)
    {
        System.ArgumentNullException.ThrowIfNull(expectedSha256);
        var entry = archive.GetEntry(path) ??
            throw new InvalidOperationException(
                "Package entry was not found: " + path);
        Assert.That(entry.Length, Is.GreaterThan(0), path);
        Assert.That(
            entry.CompressedLength,
            Is.EqualTo(entry.Length),
            "Pre-compressed Brotli entries must be stored without redundant outer DEFLATE: " + path);
        await using var entryStream = await entry.OpenAsync(TestContext.CurrentContext.CancellationToken);
        await using var brotli = new BrotliStream(entryStream, CompressionMode.Decompress);
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[81920];
        var totalBytes = 0L;
        int read;
        while ((read = await brotli.ReadAsync(buffer, TestContext.CurrentContext.CancellationToken)) != 0)
        {
            totalBytes += read;
            hasher.AppendData(buffer, 0, read);
        }
        Assert.That(totalBytes, Is.EqualTo(expectedBytes), path);
        var actualSha256 = Convert.ToHexStringLower(hasher.GetHashAndReset());
        Assert.That(actualSha256, Is.EqualTo(expectedSha256), path);
    }

    private static async Task VerifyPackagePayloadAsync(
        ZipArchive archive,
        string path,
        long expectedBytes,
        string expectedSha256)
    {
        System.ArgumentNullException.ThrowIfNull(expectedSha256);
        var entry = archive.GetEntry(path) ??
            throw new InvalidOperationException(
                "Package entry was not found: " + path);
        Assert.That(entry.Length, Is.EqualTo(expectedBytes), path);
        await using var stream = await entry.OpenAsync(TestContext.CurrentContext.CancellationToken);
        var actualSha256 = Convert.ToHexStringLower(
            await SHA256.HashDataAsync(stream, TestContext.CurrentContext.CancellationToken));
        Assert.That(actualSha256, Is.EqualTo(expectedSha256), path);
    }

    private static async Task<string> ReadArchiveTextAsync(
        ZipArchive archive,
        string entryPath)
    {
        var entry = archive.GetEntry(entryPath) ??
            throw new InvalidOperationException(
                "Package entry was not found: " + entryPath);
        await using var stream = await entry.OpenAsync(TestContext.CurrentContext.CancellationToken);
        using var reader = new StreamReader(stream);
        return await reader.ReadToEndAsync(TestContext.CurrentContext.CancellationToken);
    }
}
