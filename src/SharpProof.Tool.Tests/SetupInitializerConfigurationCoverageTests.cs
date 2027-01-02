using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using NUnit.Framework;
using SharpProof.Tool;

namespace SharpProof.Tool.Test;

[TestFixture]
[Parallelizable(ParallelScope.Children)]
public sealed class SetupInitializerConfigurationCoverageTests
{
    [Test]
    public async Task CaseDistinctNugetFilesRequireAnExplicitConfigurationChoice()
    {
        if (!OperatingSystem.IsLinux())
        {
            Assert.Ignore("Case-distinct NuGet files require the canonical Linux filesystem.");
            return;
        }

        using var fixture = await ConfigurationFixture.CreateAsync();
        await fixture.WriteAsync("nuget.config", "<configuration />");
        await AssertRejectedAsync<InvalidOperationException>(fixture, "Multiple NuGet configuration files");
    }

    [TestCase(true, "/repo/NuGet.Config", "/repo/app.csproj")]
    [TestCase(true, "/repo/nuget.config")]
    [TestCase(false, "/repo/NuGet.Config", "/repo/nuget.config")]
    public void OneFileUnderSeveralSpellingsIsNotAmbiguous(bool expected, params string[] entries)
    {
        Assert.That(SetupInitializerConfiguration.IsOneFile(entries), Is.EqualTo(expected));
    }

    [Test]
    public async Task ExplicitlyDisabledPreviewSourceIsNotSilentlyEnabled()
    {
        using var fixture = await ConfigurationFixture.CreateAsync();
        await fixture.WriteAsync(
            "NuGet.Config",
            """
            <configuration>
              <packageSources><add key="nuget.org" value="https://api.nuget.org/v3/index.json" /></packageSources>
              <disabledPackageSources><add key="nuget.org" value="TRUE" /></disabledPackageSources>
            </configuration>
            """
        );
        await AssertRejectedAsync<InvalidOperationException>(fixture, "explicitly disabled");
    }

    [Test]
    public async Task CompetingRootAndConfigToolManifestsLeaveTheWholePlanUnwritten()
    {
        using var fixture = await ConfigurationFixture.CreateAsync();
        await fixture.WriteAsync("dotnet-tools.json", ConfigurationFixture.EmptyManifest);
        await AssertRejectedAsync<InvalidOperationException>(fixture, "Multiple tool manifests");
    }

    [Test]
    public async Task RootToolManifestIsUpdatedInPlaceWithoutCreatingALocalManifest()
    {
        using var fixture = await ConfigurationFixture.CreateAsync();
        File.Delete(Path.Combine(fixture.Root, ".config", "dotnet-tools.json"));
        await fixture.WriteAsync(
            "dotnet-tools.json",
            """
            {"version":1,"isRoot":false,"tools":{"company.tool":{"version":"2.0.0","commands":["company"]}}}
            """
        );
        _ = await fixture.InitializeAsync();
        using var manifest = JsonDocument.Parse(
            await File.ReadAllTextAsync(Path.Combine(fixture.Root, "dotnet-tools.json"), TestContext.CurrentContext.CancellationToken)
        );

        Assert.That(manifest.RootElement.GetProperty("isRoot").GetBoolean(), Is.False);
        Assert.That(
            manifest.RootElement.GetProperty("tools").GetProperty("company.tool").GetProperty("version").GetString(),
            Is.EqualTo("2.0.0")
        );
        Assert.That(
            manifest.RootElement.GetProperty("tools").GetProperty("sharpproof.tool").GetProperty("version").GetString(),
            Is.EqualTo(SetupInitializer.PackageVersion)
        );
        Assert.That(File.Exists(Path.Combine(fixture.Root, ".config", "dotnet-tools.json")), Is.False);
    }

    [Test]
    public async Task MalformedManifestIsReportedAsInvalidEvidenceBeforeAnyWrites()
    {
        using var fixture = await ConfigurationFixture.CreateAsync();
        await fixture.WriteAsync(".config/dotnet-tools.json", "{ invalid JSON");
        await AssertRejectedAsync<InvalidDataException>(fixture, "well-formed JSON");
    }

    [TestCase("""{"version":2,"isRoot":true,"tools":{}}""")]
    [TestCase("""{"version":1,"tools":{}}""")]
    [TestCase("""{"version":1,"isRoot":true,"tools":[]}""")]
    public async Task UnsupportedManifestSchemasAreNotReplaced(string manifest)
    {
        ArgumentException.ThrowIfNullOrEmpty(manifest);

        using var fixture = await ConfigurationFixture.CreateAsync();
        await fixture.WriteAsync(".config/dotnet-tools.json", manifest);
        await AssertRejectedAsync<InvalidOperationException>(fixture, "version-1 .NET tool manifest");
    }

    [Test]
    public async Task CaseDuplicateSharpProofToolEntriesRequireManualResolution()
    {
        using var fixture = await ConfigurationFixture.CreateAsync();
        var entry = new { version = SetupInitializer.PackageVersion, commands = ImmutableArray.Create("dotnet-sharpproof") };
        var tools = new Dictionary<string, object>(StringComparer.Ordinal) { ["sharpproof.tool"] = entry, ["SharpProof.Tool"] = entry };
        await fixture.WriteAsync(
            ".config/dotnet-tools.json",
            JsonSerializer.Serialize(
                new
                {
                    version = 1,
                    isRoot = true,
                    tools,
                }
            )
        );
        await AssertRejectedAsync<InvalidOperationException>(fixture, "duplicate SharpProof tool entries");
    }

    [TestCase("packageSources")]
    [TestCase("packageSourceMapping")]
    public async Task RepeatedNugetSectionsArePreservedForManualReview(string section)
    {
        ArgumentException.ThrowIfNullOrEmpty(section);

        using var fixture = await ConfigurationFixture.CreateAsync();
        var config = new XDocument(new XElement("configuration", new XElement(section), new XElement(section)));
        await fixture.WriteAsync("NuGet.Config", config.ToString());
        await AssertRejectedAsync<InvalidOperationException>(fixture, "Repeated NuGet configuration sections");
    }

    [TestCase("sources")]
    [TestCase("mapping")]
    public async Task CaseDuplicatePreviewSourceEntriesAreNotMerged(string kind)
    {
        ArgumentException.ThrowIfNullOrEmpty(kind);

        using var fixture = await ConfigurationFixture.CreateAsync();
        var entries =
            kind == "sources"
                ? new XElement(
                    "packageSources",
                    new XElement("add", new XAttribute("key", "nuget.org"), new XAttribute("value", "https://api.nuget.org/v3/index.json")),
                    new XElement("add", new XAttribute("key", "NuGet.Org"), new XAttribute("value", "https://api.nuget.org/v3/index.json"))
                )
                : new XElement(
                    "packageSourceMapping",
                    new XElement("packageSource", new XAttribute("key", "nuget.org")),
                    new XElement("packageSource", new XAttribute("key", "NUGET.ORG"))
                );
        await fixture.WriteAsync("NuGet.Config", new XDocument(new XElement("configuration", entries)).ToString());
        await AssertRejectedAsync<InvalidOperationException>(fixture, "Repeated setup entries");
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task CentralManagementActivationMustBeAnExplicitBoolean(bool inCentralFile)
    {
        using var fixture = await ConfigurationFixture.CreateAsync();
        const string property =
            "<PropertyGroup><ManagePackageVersionsCentrally>$(UseCentralVersions)</ManagePackageVersionsCentrally></PropertyGroup>";
        await fixture.WriteAsync(
            inCentralFile ? "Directory.Packages.props" : "Consumer.csproj",
            inCentralFile ? "<Project>" + property + "</Project>" : "<Project Sdk=\"Microsoft.NET.Sdk\">" + property + "</Project>"
        );
        await AssertRejectedAsync<InvalidOperationException>(fixture, "literal true or false");
    }

    [Test]
    public async Task CentralVersionFileWithoutActivationInitializesUnmanaged()
    {
        using var fixture = await ConfigurationFixture.CreateAsync();
        await fixture.WriteAsync(
            "Directory.Packages.props",
            "<Project><ItemGroup><PackageVersion Include=\"Company.Library\" Version=\"2.0.0\" /></ItemGroup></Project>"
        );
        _ = await fixture.InitializeAsync();
        var updated = XDocument.Parse(await File.ReadAllTextAsync(fixture.ProjectPath, TestContext.CurrentContext.CancellationToken));

        Assert.That(
            updated
                .Descendants("PackageReference")
                .Where(static reference => (reference.Attribute("Include")?.Value ?? "") is "SharpProof" or "SharpProof.CodeFixes")
                .All(static reference => reference.Attribute("Version") != null),
            Is.True
        );
        var central = await File.ReadAllTextAsync(
            Path.Combine(fixture.Root, "Directory.Packages.props"),
            TestContext.CurrentContext.CancellationToken
        );
        Assert.That(central, Does.Not.Contain("SharpProof"));
        Assert.That(central, Does.Not.Contain("ManagePackageVersionsCentrally"));
    }

    [Test]
    public async Task ExplicitProjectCentralManagementCreatesPinnedCentralVersions()
    {
        using var fixture = await ConfigurationFixture.CreateAsync();
        var project = new XDocument(
            new XElement(
                "Project",
                new XAttribute("Sdk", "Microsoft.NET.Sdk"),
                new XElement(
                    "PropertyGroup",
                    new XElement("TargetFramework", "net10.0"),
                    new XElement("ManagePackageVersionsCentrally", "true")
                ),
                new XElement(
                    "ItemGroup",
                    new XElement(
                        "PackageReference",
                        new XAttribute("Include", "SharpProof"),
                        new XElement("Version", SetupInitializer.PackageVersion)
                    ),
                    new XElement(
                        "PackageReference",
                        new XAttribute("Include", "SharpProof.CodeFixes"),
                        new XElement("Version", SetupInitializer.PackageVersion),
                        new XElement("PrivateAssets", "all")
                    )
                )
            )
        );
        await fixture.WriteAsync("Consumer.csproj", project.ToString());
        _ = await fixture.InitializeAsync();
        var updated = XDocument.Parse(await File.ReadAllTextAsync(fixture.ProjectPath, TestContext.CurrentContext.CancellationToken));

        Assert.That(
            updated
                .Descendants("PackageReference")
                .All(static reference =>
                {
                    ArgumentNullException.ThrowIfNull(reference);
                    return reference.Attribute("Version") == null && reference.Element("Version") == null;
                }),
            Is.True
        );

        var central = XDocument.Parse(
            await File.ReadAllTextAsync(
                Path.Combine(fixture.Root, "Directory.Packages.props"),
                TestContext.CurrentContext.CancellationToken
            )
        );

        Assert.That(central.Descendants("ManagePackageVersionsCentrally").Single().Value, Is.EqualTo("true"));
        Assert.That(
            central
                .Descendants("PackageVersion")
                .Select(static item => (item ?? throw new ArgumentNullException(nameof(item))).Attribute("Include")!.Value),
            Is.EquivalentTo(ImmutableArray.Create("SharpProof", "SharpProof.CodeFixes"))
        );
        Assert.That(
            central
                .Descendants("PackageVersion")
                .All(static item =>
                    (item ?? throw new ArgumentNullException(nameof(item))).Attribute("Version")!.Value == SetupInitializer.PackageVersion
                ),
            Is.True
        );
    }

    [TestCase("attribute-and-element")]
    [TestCase("duplicate-elements")]
    [TestCase("conditional-element")]
    public async Task AmbiguousPackageVersionMetadataIsNotNormalizedSilently(string kind)
    {
        ArgumentException.ThrowIfNullOrEmpty(kind);

        using var fixture = await ConfigurationFixture.CreateAsync();
        var reference = new XElement(
            "PackageReference",
            new XAttribute("Include", "SharpProof"),
            new XElement("Version", SetupInitializer.PackageVersion)
        );
        switch (kind)
        {
            case "attribute-and-element":
                reference.Add(new XAttribute("Version", SetupInitializer.PackageVersion));
                break;
            case "duplicate-elements":
                reference.Add(new XElement("Version", SetupInitializer.PackageVersion));
                break;
            case "conditional-element":
                reference.Element("Version")!.Add(new XAttribute("Condition", "'$(Configuration)' == 'Debug'"));
                break;
        }

        await fixture.WriteAsync(
            "Consumer.csproj",
            new XDocument(
                new XElement("Project", new XAttribute("Sdk", "Microsoft.NET.Sdk"), new XElement("ItemGroup", reference))
            ).ToString()
        );
        await AssertRejectedAsync<InvalidOperationException>(fixture, "Ambiguous package metadata");
    }

    [Test]
    public async Task ExistingEditorAssetPolicyIsNotOverwrittenToMakeInitializationPass()
    {
        using var fixture = await ConfigurationFixture.CreateAsync();
        var project = new XDocument(
            new XElement(
                "Project",
                new XAttribute("Sdk", "Microsoft.NET.Sdk"),
                new XElement(
                    "ItemGroup",
                    new XElement(
                        "PackageReference",
                        new XAttribute("Include", "SharpProof.CodeFixes"),
                        new XAttribute("Version", SetupInitializer.PackageVersion),
                        new XAttribute("PrivateAssets", "none")
                    )
                )
            )
        );
        await fixture.WriteAsync("Consumer.csproj", project.ToString());
        await AssertRejectedAsync<InvalidOperationException>(fixture, "Existing package metadata conflicts");
    }

    [Test]
    public async Task ExistingCentralFacadeVersionIsNotOverwritten()
    {
        using var fixture = await ConfigurationFixture.CreateAsync();
        await fixture.WriteAsync(
            "Directory.Packages.props",
            "<Project><PropertyGroup><ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally></PropertyGroup><ItemGroup><PackageVersion Include=\"SharpProof\" Version=\"0.0.0-conflict\" /></ItemGroup></Project>"
        );
        await AssertRejectedAsync<InvalidOperationException>(fixture, "Existing package metadata conflicts");
    }

    [TestCase("privateassets", "all", "public dependency", false)]
    [TestCase("PRIVATEASSETS", "all", "public dependency", true)]
    [TestCase("version", "0.0.0-conflict", "package versions conflict", false)]
    [TestCase("VERSION", "0.0.0-conflict", "package versions conflict", true)]
    [TestCase("versionoverride", "0.0.0-conflict", "package versions conflict", false)]
    [TestCase("VERSIONOVERRIDE", "0.0.0-conflict", "package versions conflict", true)]
    public async Task MetadataCasingCannotBypassPackageConflictChecks(string name, string value, string message, bool asElement)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentNullException.ThrowIfNull(value);
        ArgumentException.ThrowIfNullOrEmpty(message);

        using var fixture = await ConfigurationFixture.CreateAsync();
        var reference = new XElement("PackageReference", new XAttribute("Include", "SharpProof"));
        reference.Add(asElement ? (object)new XElement(name, value) : new XAttribute(name, value));
        await fixture.WriteAsync(
            "Consumer.csproj",
            new XDocument(
                new XElement("Project", new XAttribute("Sdk", "Microsoft.NET.Sdk"), new XElement("ItemGroup", reference))
            ).ToString()
        );
        await AssertRejectedAsync<InvalidOperationException>(fixture, message);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task CaseDuplicateVersionMetadataRequiresManualResolution(bool secondAsElement)
    {
        using var fixture = await ConfigurationFixture.CreateAsync();
        var reference = new XElement(
            "PackageReference",
            new XAttribute("Include", "SharpProof"),
            new XAttribute("Version", SetupInitializer.PackageVersion)
        );
        reference.Add(secondAsElement ? (object)new XElement("version", "0.0.0-conflict") : new XAttribute("version", "0.0.0-conflict"));
        await fixture.WriteAsync(
            "Consumer.csproj",
            new XDocument(
                new XElement("Project", new XAttribute("Sdk", "Microsoft.NET.Sdk"), new XElement("ItemGroup", reference))
            ).ToString()
        );
        await AssertRejectedAsync<InvalidOperationException>(fixture, "Ambiguous package metadata");
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task CentralManagementRemovesCompatibleVersionMetadataRegardlessOfCasing(bool asElement)
    {
        using var fixture = await ConfigurationFixture.CreateAsync();
        var reference = new XElement("PackageReference", new XAttribute("Include", "SharpProof"));
        reference.Add(
            asElement
                ? (object)new XElement("version", SetupInitializer.PackageVersion)
                : new XAttribute("version", SetupInitializer.PackageVersion)
        );
        await fixture.WriteAsync(
            "Consumer.csproj",
            new XDocument(
                new XElement(
                    "Project",
                    new XAttribute("Sdk", "Microsoft.NET.Sdk"),
                    new XElement("PropertyGroup", new XElement("ManagePackageVersionsCentrally", "true")),
                    new XElement("ItemGroup", reference)
                )
            ).ToString()
        );
        _ = await fixture.InitializeAsync();
        var updated = XDocument.Parse(await File.ReadAllTextAsync(fixture.ProjectPath, TestContext.CurrentContext.CancellationToken));
        var facade = updated
            .Descendants("PackageReference")
            .Single(static item => (item ?? throw new ArgumentNullException(nameof(item))).Attribute("Include")?.Value == "SharpProof");

        Assert.That(
            facade
                .Attributes()
                .Any(static attribute =>
                    (attribute ?? throw new ArgumentNullException(nameof(attribute))).Name.LocalName.Equals(
                        "Version",
                        StringComparison.OrdinalIgnoreCase
                    )
                ),
            Is.False
        );
        Assert.That(
            facade
                .Elements()
                .Any(static element =>
                    (element ?? throw new ArgumentNullException(nameof(element))).Name.LocalName.Equals(
                        "Version",
                        StringComparison.OrdinalIgnoreCase
                    )
                ),
            Is.False
        );

        var before = await fixture.SnapshotAsync();
        _ = await fixture.InitializeAsync();

        Assert.That(await fixture.SnapshotAsync(), Is.EqualTo(before));
    }

    [TestCase("packagereference")]
    [TestCase("PACKAGEREFERENCE")]
    public async Task CaseVariantPackageReferencesAreUpdatedInPlace(string itemName)
    {
        ArgumentException.ThrowIfNullOrEmpty(itemName);

        using var fixture = await ConfigurationFixture.CreateAsync();
        var reference = new XElement(
            itemName,
            new XAttribute("Include", "SharpProof"),
            new XAttribute("Version", SetupInitializer.PackageVersion)
        );
        await fixture.WriteAsync(
            "Consumer.csproj",
            new XDocument(
                new XElement("Project", new XAttribute("Sdk", "Microsoft.NET.Sdk"), new XElement("ItemGroup", reference))
            ).ToString()
        );
        _ = await fixture.InitializeAsync();
        var updated = XDocument.Parse(await File.ReadAllTextAsync(fixture.ProjectPath, TestContext.CurrentContext.CancellationToken));
        var references = updated
            .Descendants()
            .Where(static item =>
                (item ?? throw new ArgumentNullException(nameof(item))).Name.LocalName.Equals(
                    "PackageReference",
                    StringComparison.OrdinalIgnoreCase
                )
                && item.Attribute("Include")?.Value == "SharpProof"
            )
            .ToArray();

        Assert.That(references, Has.Length.EqualTo(1));
        Assert.That(references[0].Name.LocalName, Is.EqualTo(itemName));
    }

    [TestCase("SharpProof")]
    [TestCase("SharpProof.Attributes")]
    [TestCase("SharpProof.Verifier")]
    public async Task CaseVariantPackageReferencesCannotHideConflictingVersions(string package)
    {
        ArgumentException.ThrowIfNullOrEmpty(package);

        using var fixture = await ConfigurationFixture.CreateAsync();
        await fixture.WriteAsync(
            "Consumer.csproj",
            new XDocument(
                new XElement(
                    "Project",
                    new XAttribute("Sdk", "Microsoft.NET.Sdk"),
                    new XElement(
                        "ItemGroup",
                        new XElement("packagereference", new XAttribute("Include", package), new XAttribute("Version", "0.0.0-conflict"))
                    )
                )
            ).ToString()
        );
        await AssertRejectedAsync<InvalidOperationException>(fixture, "conflict");
    }

    [TestCase("SharpProof")]
    [TestCase("SharpProof.CodeFixes")]
    [TestCase("SharpProof.Attributes")]
    [TestCase("SharpProof.Verifier")]
    public async Task CaseVariantCentralPackageVersionsCannotHideConflicts(string package)
    {
        ArgumentException.ThrowIfNullOrEmpty(package);

        using var fixture = await ConfigurationFixture.CreateAsync();
        await fixture.WriteAsync(
            "Directory.Packages.props",
            new XDocument(
                new XElement(
                    "Project",
                    new XElement("PropertyGroup", new XElement("ManagePackageVersionsCentrally", "true")),
                    new XElement(
                        "ItemGroup",
                        new XElement("packageversion", new XAttribute("Include", package), new XAttribute("Version", "0.0.0-conflict"))
                    )
                )
            ).ToString()
        );
        await AssertRejectedAsync<InvalidOperationException>(fixture, "conflict");
    }

    [TestCase("packagereference")]
    [TestCase("packageversion")]
    public async Task InheritedCaseVariantPackageItemsRequireManualInitialization(string itemName)
    {
        ArgumentException.ThrowIfNullOrEmpty(itemName);

        using var fixture = await ConfigurationFixture.CreateAsync();
        await fixture.WriteAsync(
            "Directory.Build.props",
            new XDocument(
                new XElement(
                    "Project",
                    new XElement(
                        "ItemGroup",
                        new XElement(
                            itemName,
                            new XAttribute("Include", "SharpProof"),
                            new XAttribute("Version", SetupInitializer.PackageVersion)
                        )
                    )
                )
            ).ToString()
        );
        await AssertRejectedAsync<InvalidOperationException>(fixture, "Inherited SharpProof configuration");
    }

    [TestCase("PackageReference", "Update", "SharpProof")]
    [TestCase("PackageReference", "Remove", "SharpProof")]
    [TestCase("packageversion", "Update", "SharpProof.CodeFixes")]
    [TestCase("PACKAGEVERSION", "Remove", "SharpProof.Verifier")]
    [TestCase("PackageReference", "Update", "Other; SharpProof")]
    [TestCase("PackageReference", "Remove", "SharpProof*")]
    [TestCase("PackageReference", "Update", "$(InheritedPackages)")]
    public async Task InheritedPackageMutationsAreRejectedBeforeWrites(string itemName, string operation, string packages)
    {
        ArgumentException.ThrowIfNullOrEmpty(itemName);
        ArgumentException.ThrowIfNullOrEmpty(operation);
        ArgumentException.ThrowIfNullOrEmpty(packages);

        using var fixture = await ConfigurationFixture.CreateAsync();
        await fixture.WriteAsync(
            "Directory.Build.targets",
            new XDocument(
                new XElement(
                    "Project",
                    new XElement(
                        "ItemGroup",
                        new XElement(itemName, new XAttribute(operation, packages), new XAttribute("Version", "0.0.0-conflict"))
                    )
                )
            ).ToString()
        );
        await AssertRejectedAsync<InvalidOperationException>(fixture, "Inherited SharpProof configuration");
    }

    [TestCase("Update")]
    [TestCase("Remove")]
    public async Task UnrelatedInheritedPackageMutationsRemainSupported(string operation)
    {
        ArgumentException.ThrowIfNullOrEmpty(operation);

        using var fixture = await ConfigurationFixture.CreateAsync();
        await fixture.WriteAsync(
            "Directory.Build.targets",
            new XDocument(
                new XElement(
                    "Project",
                    new XElement("ItemGroup", new XElement("PackageReference", new XAttribute(operation, "Company.Other")))
                )
            ).ToString()
        );
        var result = await fixture.InitializeAsync();

        Assert.That(result.Files.Any(static file => (file ?? throw new ArgumentNullException(nameof(file))).Written), Is.True);
    }

    [TestCase("managepackageversionscentrally")]
    [TestCase("MANAGEPACKAGEVERSIONSCENTRALLY")]
    public async Task InheritedCentralActivationCasingCannotBypassTheGuard(string propertyName)
    {
        ArgumentException.ThrowIfNullOrEmpty(propertyName);

        using var fixture = await ConfigurationFixture.CreateAsync();
        await fixture.WriteAsync(
            "Directory.Build.props",
            new XDocument(new XElement("Project", new XElement("PropertyGroup", new XElement(propertyName, "true")))).ToString()
        );
        await AssertRejectedAsync<InvalidOperationException>(fixture, "Inherited SharpProof configuration");
    }

    private static async Task AssertRejectedAsync<TException>(ConfigurationFixture fixture, string message)
        where TException : Exception
    {
        ArgumentNullException.ThrowIfNull(fixture);
        ArgumentException.ThrowIfNullOrEmpty(message);
        var before = await fixture.SnapshotAsync();
        await Assert.ThatAsync(async () => _ = await fixture.InitializeAsync(), Throws.TypeOf<TException>().With.Message.Contains(message));
        Assert.That(await fixture.SnapshotAsync(), Is.EqualTo(before));
        Assert.That(Directory.Exists(Path.Combine(fixture.Root, "obj")), Is.False);
        Assert.That(Directory.GetFiles(fixture.Root, ".sharpproof-init-*", SearchOption.AllDirectories), Is.Empty);
    }

    [TestCase(false)]
    [TestCase(true)]
    [Platform("Linux")]
    public async Task InitializationPreservesColdRestoreFromAnInheritedFeed(bool userLevel)
    {
        using var fixture = await ConfigurationFixture.CreateAsync();
        var feed = Path.Combine(fixture.Root, "feed");
        var package = Path.Combine(fixture.Root, "package");
        Directory.CreateDirectory(feed);
        Directory.CreateDirectory(package);
        await fixture.WriteAsync(
            "package/Company.Demo.nuspec",
            "<package><metadata><id>Company.Demo</id><version>1.0.0</version><authors>Test</authors><description>Local restore fixture</description></metadata></package>"
        );
        await System.IO.Compression.ZipFile.CreateFromDirectoryAsync(
            package,
            Path.Combine(feed, "Company.Demo.1.0.0.nupkg"),
            TestContext.CurrentContext.CancellationToken
        );
        await fixture.WriteAsync(
            userLevel ? "home/.nuget/NuGet/NuGet.Config" : "NuGet.Config",
            new XDocument(
                new XElement(
                    "configuration",
                    new XElement(
                        "packageSources",
                        new XElement("clear"),
                        new XElement("add", new XAttribute("key", "Company"), new XAttribute("value", feed))
                    )
                )
            ).ToString()
        );
        await fixture.WriteAsync(
            "app/NuGet.Config",
            "<configuration><packageSources><add key=\"nuget.org\" value=\"https://api.nuget.org/v3/index.json\" /></packageSources></configuration>"
        );
        const string project =
            "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup><ItemGroup><PackageReference Include=\"Company.Demo\" Version=\"1.0.0\" /></ItemGroup></Project>";
        await fixture.WriteAsync("app/Consumer.csproj", project);
        await fixture.WriteAsync("app/Control.csproj", project);
        var app = Path.Combine(fixture.Root, "app");
        async Task<(int ExitCode, string Output)> RunDotnetAsync(params string[] arguments)
        {
            ArgumentNullException.ThrowIfNull(arguments);
            return userLevel
                ? await ToolProcess.RunAsync(
                    "/usr/bin/env",
                    app,
                    TestContext.CurrentContext.CancellationToken,
                    [
                        "HOME=" + Path.Combine(fixture.Root, "home"),
                        "DOTNET_CLI_HOME=" + Path.Combine(fixture.Root, "home"),
                        "dotnet",
                        .. arguments,
                    ]
                )
                : await ToolProcess.RunAsync("dotnet", app, TestContext.CurrentContext.CancellationToken, arguments);
        }
        var before = await RunDotnetAsync("restore", "Control.csproj", "--packages", Path.Combine(fixture.Root, "before"), "--nologo");

        Assert.That(before.ExitCode, Is.Zero, before.Output);
        if (userLevel)
        {
            var runtimeConfig = Path.ChangeExtension(
                typeof(SetupInitializerConfigurationCoverageTests).Assembly.Location,
                ".runtimeconfig.json"
            );
            var initialized = await RunDotnetAsync(
                "exec",
                "--runtimeconfig",
                runtimeConfig,
                typeof(SetupInitializer).Assembly.Location,
                "init",
                "--project",
                Path.Combine(app, "Consumer.csproj"),
                "--apply"
            );
            Assert.That(initialized.ExitCode, Is.Zero, initialized.Output);
        }
        else
        {
            _ = await SetupInitializer.InitializeAsync(
                Path.Combine(app, "Consumer.csproj"),
                "portable",
                true,
                null,
                TestContext.CurrentContext.CancellationToken
            );
        }
        var after = await RunDotnetAsync("restore", "Control.csproj", "--packages", Path.Combine(fixture.Root, "after"), "--nologo");

        Assert.That(after.ExitCode, Is.Zero, after.Output);
    }

    [Test]
    public async Task InitializationDoesNotBroadenInheritedPackageMappings()
    {
        using var fixture = await ConfigurationFixture.CreateAsync();
        await fixture.WriteAsync(
            "NuGet.Config",
            "<configuration><packageSources><clear/><add key=\"Company\" value=\"https://packages.example.test/v3/index.json\" /></packageSources><packageSourceMapping><packageSource key=\"Company\"><package pattern=\"Company.*\" /></packageSource></packageSourceMapping></configuration>"
        );
        await fixture.WriteAsync("app/NuGet.Config", "<configuration />");
        await fixture.WriteAsync("app/Consumer.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />");
        var parent = await File.ReadAllTextAsync(Path.Combine(fixture.Root, "NuGet.Config"), TestContext.CurrentContext.CancellationToken);
        _ = await SetupInitializer.InitializeAsync(
            Path.Combine(fixture.Root, "app/Consumer.csproj"),
            "portable",
            true,
            null,
            TestContext.CurrentContext.CancellationToken
        );
        var child = XDocument.Parse(
            await File.ReadAllTextAsync(Path.Combine(fixture.Root, "app/NuGet.Config"), TestContext.CurrentContext.CancellationToken)
        );

        Assert.That(
            child
                .Descendants("package")
                .Select(static element =>
                {
                    ArgumentNullException.ThrowIfNull(element);
                    return (string?)element.Attribute("pattern");
                }),
            Is.EqualTo(ImmutableArray.Create("SharpProof*"))
        );
        Assert.That(
            await File.ReadAllTextAsync(Path.Combine(fixture.Root, "NuGet.Config"), TestContext.CurrentContext.CancellationToken),
            Is.EqualTo(parent)
        );
    }

    [TestCase("SharpProof.Attributes", false)]
    [TestCase("SharpProof.Verifier", false)]
    [TestCase("SharpProof.Attributes", true)]
    [TestCase("SharpProof.Verifier", true)]
    [TestCase("Company.Other; SharpProof.Verifier", false)]
    [TestCase("SharpProof.Attributes;Company.Other", true)]
    [TestCase("SharpProof;SharpProof.CodeFixes", false)]
    [TestCase("$(ProofPackage)", false)]
    [TestCase("Company.Other; SharpProof", true)]
    public async Task IncompatibleCorePackagePinsAreRejectedBeforeAnyWrites(string package, bool central)
    {
        ArgumentException.ThrowIfNullOrEmpty(package);

        using var fixture = await ConfigurationFixture.CreateAsync();
        if (central)
        {
            await fixture.WriteAsync(
                "Directory.Packages.props",
                "<Project><PropertyGroup><ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally></PropertyGroup><ItemGroup><PackageVersion Include=\""
                    + package
                    + "\" Version=\"0.9.0\" /></ItemGroup></Project>"
            );
        }
        else
        {
            await fixture.WriteAsync(
                "Consumer.csproj",
                "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><ProofPackage>SharpProof</ProofPackage></PropertyGroup><ItemGroup><PackageReference Include=\""
                    + package
                    + "\" Version=\"0.9.0\" /></ItemGroup></Project>"
            );
        }
        await AssertRejectedAsync<InvalidOperationException>(fixture, "package versions conflict");
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task InheritedMappingsForClearedOrDisabledSourcesDoNotConflict(bool disabled)
    {
        using var fixture = await ConfigurationFixture.CreateAsync();
        const string parent =
            "<configuration><packageSources><add key=\"Company\" value=\"https://packages.example.test/v3/index.json\" /></packageSources><packageSourceMapping><packageSource key=\"Company\"><package pattern=\"SharpProof.*\" /></packageSource></packageSourceMapping></configuration>";
        await fixture.WriteAsync("NuGet.Config", parent);
        var sources = disabled
            ? "<disabledPackageSources><add key=\"Company\" value=\"true\" /></disabledPackageSources><packageSources>"
            : "<packageSources><clear/>";
        await fixture.WriteAsync(
            "app/NuGet.Config",
            "<configuration>"
                + sources
                + "<add key=\"nuget.org\" value=\"https://api.nuget.org/v3/index.json\" /></packageSources><packageSourceMapping><packageSource key=\"nuget.org\"><package pattern=\"SharpProof*\" /></packageSource></packageSourceMapping></configuration>"
        );
        await fixture.WriteAsync("app/Consumer.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />");
        _ = await SetupInitializer.InitializeAsync(
            Path.Combine(fixture.Root, "app/Consumer.csproj"),
            "portable",
            true,
            null,
            TestContext.CurrentContext.CancellationToken
        );

        Assert.That(
            await File.ReadAllTextAsync(Path.Combine(fixture.Root, "NuGet.Config"), TestContext.CurrentContext.CancellationToken),
            Is.EqualTo(parent)
        );
    }

    [Test]
    public async Task WildcardMappingStillGetsAnExplicitSharpProofEntry()
    {
        using var fixture = await ConfigurationFixture.CreateAsync();
        await fixture.WriteAsync(
            "app/NuGet.Config",
            "<configuration><packageSources><clear/><add key=\"nuget.org\" value=\"https://api.nuget.org/v3/index.json\" />"
                + "<add key=\"Company\" value=\"https://packages.example.test/v3/index.json\" /></packageSources><packageSourceMapping>"
                + "<packageSource key=\"nuget.org\"><package pattern=\"*\" /></packageSource><packageSource key=\"Company\"><package pattern=\"Sharp*\" /></packageSource>"
                + "</packageSourceMapping></configuration>"
        );
        await fixture.WriteAsync("app/Consumer.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />");
        _ = await SetupInitializer.InitializeAsync(
            Path.Combine(fixture.Root, "app/Consumer.csproj"),
            "portable",
            true,
            null,
            TestContext.CurrentContext.CancellationToken
        );
        var mapped = XDocument
            .Parse(
                await File.ReadAllTextAsync(Path.Combine(fixture.Root, "app/NuGet.Config"), TestContext.CurrentContext.CancellationToken)
            )
            .Descendants("packageSource")
            .Single(static source => (string?)source.Attribute("key") == "nuget.org")
            .Elements("package")
            .Select(static package => (string?)package.Attribute("pattern"));

        Assert.That(mapped, Is.EquivalentTo(ImmutableArray.Create("*", "SharpProof*")));
    }

    [Test]
    public async Task LocalFeedMappingSurvivesRepeatedPreviewAndApply()
    {
        using var fixture = await ConfigurationFixture.CreateAsync();
        var feed = Directory.CreateDirectory(Path.Combine(fixture.Root, "feed")).FullName;
        await fixture.WriteAsync(
            "NuGet.Config",
            """
            <configuration>
              <packageSources><clear/><add key="nuget.org" value="https://api.nuget.org/v3/index.json" /></packageSources>
              <packageSourceMapping><packageSource key="nuget.org"><package pattern="*" /></packageSource></packageSourceMapping>
            </configuration>
            """
        );
        var token = TestContext.CurrentContext.CancellationToken;
        _ = await SetupInitializer.InitializeAsync(fixture.ProjectPath, "portable", true, null, feed, token);
        var applied = await fixture.SnapshotAsync();
        var mapping = XDocument
            .Parse(await File.ReadAllTextAsync(Path.Combine(fixture.Root, "NuGet.Config"), TestContext.CurrentContext.CancellationToken))
            .Descendants("packageSource")
            .Single(static source => (string?)source.Attribute("key") == "SharpProofLocal");

        Assert.That((string?)mapping.Elements("package").Single().Attribute("pattern"), Is.EqualTo("SharpProof*"));

        var preview = await SetupInitializer.InitializeAsync(fixture.ProjectPath, "portable", false, null, feed, token);
        var repeated = await SetupInitializer.InitializeAsync(fixture.ProjectPath, "portable", true, null, feed, token);
        foreach (var file in preview.Files.Concat(repeated.Files))
        {
            Assert.That(file.Changed, Is.False, file.Path);
            Assert.That(file.Written, Is.False, file.Path);
        }

        Assert.That(await fixture.SnapshotAsync(), Is.EqualTo(applied));
        await AssertRejectedAsync<InvalidOperationException>(fixture, "already mapped");
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task ConflictingInheritedLocalFeedsAreRejectedBeforeWrites(bool disabled)
    {
        using var fixture = await ConfigurationFixture.CreateAsync();
        var feed = Directory.CreateDirectory(Path.Combine(fixture.Root, "feed")).FullName;
        var source = disabled ? feed : Directory.CreateDirectory(Path.Combine(fixture.Root, "other")).FullName;
        var config = new XElement(
            "configuration",
            new XElement("packageSources", new XElement("add", new XAttribute("key", "SharpProofLocal"), new XAttribute("value", source))),
            new XElement(
                "disabledPackageSources",
                new XElement("add", new XAttribute("key", "SharpProofLocal"), new XAttribute("value", disabled))
            )
        );
        await fixture.WriteAsync("NuGet.Config", config.ToString());
        await fixture.WriteAsync("app/NuGet.Config", "<configuration />");
        await fixture.WriteAsync("app/Consumer.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />");
        var project = Path.Combine(fixture.Root, "app/Consumer.csproj");
        var before = await fixture.SnapshotAsync();

        await Assert.ThatAsync(
            async () =>
                _ = await SetupInitializer.InitializeAsync(
                    project,
                    "portable",
                    true,
                    null,
                    feed,
                    TestContext.CurrentContext.CancellationToken
                ),
            Throws.TypeOf<InvalidOperationException>().With.Message.Contains(disabled ? "explicitly disabled" : "different location")
        );
        Assert.That(await fixture.SnapshotAsync(), Is.EqualTo(before));
    }

    [Test]
    public async Task ActiveInheritedSharpProofMappingsStillRejectBeforeWrites()
    {
        using var fixture = await ConfigurationFixture.CreateAsync();
        await fixture.WriteAsync(
            "NuGet.Config",
            "<configuration><packageSources><add key=\"Company\" value=\"https://packages.example.test/v3/index.json\" /></packageSources><packageSourceMapping><packageSource key=\"Company\"><package pattern=\"SharpProof.*\" /></packageSource></packageSourceMapping></configuration>"
        );
        await fixture.WriteAsync("app/NuGet.Config", "<configuration />");
        var project = Path.Combine(fixture.Root, "app/Consumer.csproj");
        await fixture.WriteAsync("app/Consumer.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />");
        var before = await fixture.SnapshotAsync();

        await Assert.ThatAsync(
            async () =>
                _ = await SetupInitializer.InitializeAsync(project, "portable", true, null, TestContext.CurrentContext.CancellationToken),
            Throws.TypeOf<InvalidOperationException>().With.Message.Contains("already mapped")
        );
        Assert.That(await fixture.SnapshotAsync(), Is.EqualTo(before));
    }

    [Test]
    public async Task InheritedAuthenticationConfigurationIsNotCopiedOrRewritten()
    {
        using var fixture = await ConfigurationFixture.CreateAsync();
        const string inherited =
            "<configuration><packageSources><add key=\"nuget.org\" value=\"https://api.nuget.org/v3/index.json\" /></packageSources><packageSourceCredentials><nuget.org><add key=\"Username\" value=\"fixture\" /><add key=\"ClearTextPassword\" value=\"%SHARPPROOF_TEST_PASSWORD_REFERENCE%\" /></nuget.org></packageSourceCredentials></configuration>";
        await fixture.WriteAsync("NuGet.Config", inherited);
        await fixture.WriteAsync("app/NuGet.Config", "<configuration />");
        await fixture.WriteAsync("app/Consumer.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />");
        _ = await SetupInitializer.InitializeAsync(
            Path.Combine(fixture.Root, "app/Consumer.csproj"),
            "portable",
            true,
            null,
            TestContext.CurrentContext.CancellationToken
        );

        Assert.That(
            await File.ReadAllTextAsync(Path.Combine(fixture.Root, "NuGet.Config"), TestContext.CurrentContext.CancellationToken),
            Is.EqualTo(inherited)
        );

        var generated = XDocument.Parse(
            await File.ReadAllTextAsync(Path.Combine(fixture.Root, "app/NuGet.Config"), TestContext.CurrentContext.CancellationToken)
        );

        Assert.That(generated.Root!.Element("packageSourceCredentials"), Is.Null);
    }

    [TestCase("SharpProof.Attributes", false)]
    [TestCase("SharpProof.Verifier", false)]
    [TestCase("SharpProof.Attributes", true)]
    [TestCase("SharpProof.Verifier", true)]
    public async Task MatchingExplicitCorePackagePinsRemainSupported(string package, bool central)
    {
        ArgumentException.ThrowIfNullOrEmpty(package);

        using var fixture = await ConfigurationFixture.CreateAsync();
        if (central)
        {
            await fixture.WriteAsync(
                "Directory.Packages.props",
                "<Project><PropertyGroup><ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally></PropertyGroup><ItemGroup><PackageVersion Include=\""
                    + package
                    + "\" Version=\""
                    + SetupInitializer.PackageVersion
                    + "\" /></ItemGroup></Project>"
            );
        }
        var version = central ? string.Empty : " Version=\"" + SetupInitializer.PackageVersion + "\"";
        await fixture.WriteAsync(
            "Consumer.csproj",
            "<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup><PackageReference Include=\""
                + package
                + "\""
                + version
                + " /></ItemGroup></Project>"
        );
        _ = await fixture.InitializeAsync();
        var project = XDocument.Parse(await File.ReadAllTextAsync(fixture.ProjectPath, TestContext.CurrentContext.CancellationToken));
        var reference = project
            .Descendants("PackageReference")
            .Single(element =>
            {
                ArgumentNullException.ThrowIfNull(element);
                return (string?)element.Attribute("Include") == package;
            });

        Assert.That((string?)reference.Attribute("Version"), Is.EqualTo(central ? null : SetupInitializer.PackageVersion));
        if (central)
        {
            var versions = XDocument.Parse(
                await File.ReadAllTextAsync(
                    Path.Combine(fixture.Root, "Directory.Packages.props"),
                    TestContext.CurrentContext.CancellationToken
                )
            );
            Assert.That(
                versions
                    .Descendants("PackageVersion")
                    .Single(element =>
                    {
                        ArgumentNullException.ThrowIfNull(element);
                        return (string?)element.Attribute("Include") == package;
                    })
                    .Attribute("Version")!
                    .Value,
                Is.EqualTo(SetupInitializer.PackageVersion)
            );
        }
    }

    [TestCase("SharpProof.Attributes")]
    [TestCase("SharpProof.Verifier")]
    public async Task MissingCentralCorePackageVersionsRejectBeforeWrites(string package)
    {
        ArgumentException.ThrowIfNullOrEmpty(package);

        using var fixture = await ConfigurationFixture.CreateAsync();
        await fixture.WriteAsync(
            "Directory.Packages.props",
            "<Project><PropertyGroup><ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally></PropertyGroup></Project>"
        );
        await fixture.WriteAsync(
            "Consumer.csproj",
            "<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup><PackageReference Include=\"" + package + "\" /></ItemGroup></Project>"
        );
        await AssertRejectedAsync<InvalidOperationException>(fixture, "explicit matching central version");
    }

    [Test]
    public async Task AdditionalUserSettingsAreMergedWithoutReadingUnrelatedFiles()
    {
        using var fixture = await ConfigurationFixture.CreateAsync();
        await fixture.WriteAsync("user/NuGet.Config", "<configuration />");
        await fixture.WriteAsync(
            "user/config/company.config",
            "<configuration><packageSources><add key=\"Company\" value=\"https://packages.example.test/v3/index.json\" /></packageSources></configuration>"
        );
        await fixture.WriteAsync("user/config/ignored.txt", "not configuration");
        await fixture.WriteAsync("user/config/NuGet.Config", "not configuration");
        var before = await fixture.SnapshotAsync();
        using var context = new NuGet.Configuration.SettingsLoadingContext();
        var files = new SetupInitializerFiles(TestContext.CurrentContext.CancellationToken);
        var settings = await SetupInitializerConfiguration.LoadFeedSettingsAsync(
            files,
            fixture.Root,
            Path.Combine(fixture.Root, "user"),
            context
, TestContext.CurrentContext.CancellationToken        );
        var company = new NuGet.Configuration.PackageSourceProvider(settings)
            .LoadPackageSources()
            .Single(source =>
            {
                ArgumentNullException.ThrowIfNull(source);
                return source.Name == "Company";
            });

        Assert.That(company.Source, Is.EqualTo("https://packages.example.test/v3/index.json"));
        Assert.That(await fixture.SnapshotAsync(), Is.EqualTo(before));
    }

    [Test]
    public async Task AmbiguousAncestorNugetFilesRejectBeforeWrites()
    {
        if (!OperatingSystem.IsLinux())
        {
            Assert.Ignore("Case-distinct NuGet files require the canonical Linux filesystem.");
            return;
        }
        using var fixture = await ConfigurationFixture.CreateAsync();
        await fixture.WriteAsync("nuget.config", "<configuration />");
        await fixture.WriteAsync("app/NuGet.Config", "<configuration />");
        await fixture.WriteAsync("app/Consumer.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />");
        var before = await fixture.SnapshotAsync();

        await Assert.ThatAsync(
            async () =>
                _ = await SetupInitializer.InitializeAsync(
                    Path.Combine(fixture.Root, "app/Consumer.csproj"),
                    "portable",
                    true,
                    null,
                    TestContext.CurrentContext.CancellationToken
                ),
            Throws.TypeOf<InvalidOperationException>().With.Message.Contains("Multiple NuGet configuration files")
        );
        Assert.That(await fixture.SnapshotAsync(), Is.EqualTo(before));
    }

    [Test]
    public async Task InvalidInheritedNugetSettingsRejectBeforeWrites()
    {
        using var fixture = await ConfigurationFixture.CreateAsync();
        await fixture.WriteAsync("NuGet.Config", "<configuration><packageSources><add key=\"Company\" /></packageSources></configuration>");
        await fixture.WriteAsync("app/NuGet.Config", "<configuration />");
        await fixture.WriteAsync("app/Consumer.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />");
        var before = await fixture.SnapshotAsync();

        await Assert.ThatAsync(
            async () =>
                _ = await SetupInitializer.InitializeAsync(
                    Path.Combine(fixture.Root, "app/Consumer.csproj"),
                    "portable",
                    true,
                    null,
                    TestContext.CurrentContext.CancellationToken
                ),
            Throws.TypeOf<InvalidDataException>().With.Message.Contains("Inherited NuGet configuration is invalid")
        );
        Assert.That(await fixture.SnapshotAsync(), Is.EqualTo(before));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task ConflictingInheritedPreviewSourcesRejectBeforeWrites(bool disabled)
    {
        using var fixture = await ConfigurationFixture.CreateAsync();
        var address = disabled ? "https://api.nuget.org/v3/index.json" : "https://other.example.test/v3/index.json";
        var disabledSettings = disabled
            ? "<disabledPackageSources><add key=\"nuget.org\" value=\"true\" /></disabledPackageSources>"
            : string.Empty;
        await fixture.WriteAsync(
            "NuGet.Config",
            "<configuration><packageSources><add key=\"nuget.org\" value=\""
                + address
                + "\" /></packageSources>"
                + disabledSettings
                + "</configuration>"
        );
        await fixture.WriteAsync("app/NuGet.Config", "<configuration />");
        await fixture.WriteAsync("app/Consumer.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />");
        var before = await fixture.SnapshotAsync();

        await Assert.ThatAsync(
            async () =>
                _ = await SetupInitializer.InitializeAsync(
                    Path.Combine(fixture.Root, "app/Consumer.csproj"),
                    "portable",
                    true,
                    null,
                    TestContext.CurrentContext.CancellationToken
                ),
            Throws.TypeOf<InvalidOperationException>().With.Message.Contains(disabled ? "explicitly disabled" : "different location")
        );
        Assert.That(await fixture.SnapshotAsync(), Is.EqualTo(before));
    }

    private sealed class ConfigurationFixture : IDisposable
    {
        internal const string EmptyManifest = """{"version":1,"isRoot":true,"tools":{}}""";
        internal string Root { get; } = Path.Combine(Path.GetTempPath(), "sharpproof-init-configuration-" + Guid.NewGuid().ToString("N"));
        internal string ProjectPath => Path.Combine(Root, "Consumer.csproj");

        private ConfigurationFixture()
        {
            Directory.CreateDirectory(Path.Combine(Root, ".config"));
        }

        internal static async Task<ConfigurationFixture> CreateAsync()
        {
            var fixture = new ConfigurationFixture();
            try
            {
                var token = TestContext.CurrentContext.CancellationToken;
                await File.WriteAllTextAsync(
                    fixture.ProjectPath,
                    "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup><Target Name=\"MustNotRun\" BeforeTargets=\"Restore;Build\"><Error Text=\"must-not-run\" /></Target></Project>",
                    token
                );
                await File.WriteAllTextAsync(Path.Combine(fixture.Root, "NuGet.Config"), "<configuration />", token);
                await File.WriteAllTextAsync(Path.Combine(fixture.Root, ".config", "dotnet-tools.json"), EmptyManifest, token);
                return fixture;
            }
            catch
            {
                fixture.Dispose();
                throw;
            }
        }

        internal Task<SetupInitializationResult> InitializeAsync()
        {
            return SetupInitializer.InitializeAsync(ProjectPath, "portable", true, null, TestContext.CurrentContext.CancellationToken);
        }

        internal async Task WriteAsync(string relativePath, string content)
        {
            ArgumentException.ThrowIfNullOrEmpty(relativePath);
            ArgumentNullException.ThrowIfNull(content);
            var path = Path.Combine(Root, relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllTextAsync(path, content, new UTF8Encoding(false), TestContext.CurrentContext.CancellationToken);
        }

        internal async Task<Dictionary<string, string>> SnapshotAsync()
        {
            var token = TestContext.CurrentContext.CancellationToken;
            var entries = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var path in Directory.EnumerateFileSystemEntries(Root, "*", SearchOption.AllDirectories))
            {
                entries.Add(path, Directory.Exists(path) ? "directory" : Convert.ToBase64String(await File.ReadAllBytesAsync(path, token)));
            }
            return entries;
        }

        public void Dispose()
        {
            Directory.Delete(Root, recursive: true);
        }
    }
}
