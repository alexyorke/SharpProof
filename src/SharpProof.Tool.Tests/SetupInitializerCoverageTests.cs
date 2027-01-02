using System.Text;
using NUnit.Framework;
using SharpProof.Tool;

namespace SharpProof.Tool.Test;

[TestFixture]
public sealed class SetupInitializerCoverageTests
{
    [TestCase(false)]
    [TestCase(true)]
    public async Task InvalidProjectTargetsDoNotWriteSetupFiles(bool existingNonProject)
    {
        using var fixture = await CoverageFixture.CreateAsync();
        var path = Path.Combine(fixture.Root, existingNonProject ? "notes.txt" : "missing.csproj");
        if (existingNonProject)
        {
            await File.WriteAllTextAsync(path, "unrelated text", TestContext.CurrentContext.CancellationToken);
        }
        var before = await fixture.SnapshotAsync();

        await Assert.ThatAsync(
            async () =>
                _ = await SetupInitializer.InitializeAsync(path, "portable", true, null, TestContext.CurrentContext.CancellationToken),
            Throws.TypeOf<ArgumentException>()
        );
        Assert.That(await fixture.SnapshotAsync(), Is.EqualTo(before));
    }

    [Test]
    public async Task MultipleComposeFilesRequireAnExplicitManualResolution()
    {
        using var fixture = await CoverageFixture.CreateAsync();
        await fixture.WriteAsync("compose.yaml", SetupInitializerContainer.Compose(Image));
        await fixture.WriteAsync("docker-compose.yml", SetupInitializerContainer.Compose(Image));
        var before = await fixture.SnapshotAsync();

        await Assert.ThatAsync(
            async () => _ = await fixture.InitializeAsync("container", Image),
            Throws.TypeOf<InvalidOperationException>()
        );
        Assert.That(await fixture.SnapshotAsync(), Is.EqualTo(before));
    }

    [Test]
    public async Task ContainerOutputIsolationDoesNotShadowInheritedBuildSettings()
    {
        using var fixture = await CoverageFixture.CreateAsync();
        await fixture.WriteAsync(
            "Directory.Build.props",
            "<Project><PropertyGroup><UnrelatedSetting>preserve-me</UnrelatedSetting></PropertyGroup></Project>"
        );
        await fixture.WriteAsync("src/app/Nested.csproj", Project);
        var before = await fixture.SnapshotAsync();

        await Assert.ThatAsync(
            async () =>
                _ = await SetupInitializer.InitializeAsync(
                    Path.Combine(fixture.Root, "src", "app", "Nested.csproj"),
                    "container",
                    true,
                    Image,
                    TestContext.CurrentContext.CancellationToken
                ),
            Throws.TypeOf<InvalidOperationException>()
        );
        Assert.That(await fixture.SnapshotAsync(), Is.EqualTo(before));
    }

    [TestCase("tab")]
    [TestCase("include")]
    [TestCase("extends")]
    [TestCase("missing-service")]
    [TestCase("missing-volumes")]
    public async Task UnsupportedComposeFeaturesCannotBeClaimedAsQualifiedIsolation(string feature)
    {
        ArgumentNullException.ThrowIfNull(feature);

        using var fixture = await CoverageFixture.CreateAsync();
        var compose = SetupInitializerContainer.Compose(Image);
        compose = feature switch
        {
            "tab" => compose.Replace("    image:", "\timage:", StringComparison.Ordinal),
            "include" => "include: extra.yaml\n" + compose,
            "extends" => compose.Replace("    platform:", "    extends: external\n    platform:", StringComparison.Ordinal),
            "missing-service" => compose.Replace("  verify:", "  unrelated:", StringComparison.Ordinal),
            "missing-volumes" => compose[..compose.IndexOf("\nvolumes:\n", StringComparison.Ordinal)],
            _ => throw new AssertionException("Unknown compose feature."),
        };
        await fixture.WriteAsync("compose.yaml", compose);
        var before = await fixture.SnapshotAsync();

        await Assert.ThatAsync(
            async () => _ = await fixture.InitializeAsync("container", null),
            Throws.TypeOf<InvalidOperationException>()
        );
        Assert.That(await fixture.SnapshotAsync(), Is.EqualTo(before));
    }

    [Test]
    public async Task ExistingOutputPathsArePreservedInsteadOfSilentlyRedirected()
    {
        using var fixture = await CoverageFixture.CreateAsync();
        await fixture.WriteAsync(
            "Directory.Build.props",
            "<Project><PropertyGroup><BaseOutputPath>custom-output/</BaseOutputPath></PropertyGroup></Project>"
        );
        var before = await fixture.SnapshotAsync();

        await Assert.ThatAsync(
            async () => _ = await fixture.InitializeAsync("container", Image),
            Throws.TypeOf<InvalidOperationException>()
        );
        Assert.That(await fixture.SnapshotAsync(), Is.EqualTo(before));
    }

    [TestCase("baseoutputpath", "custom-output/")]
    [TestCase("baseintermediateoutputpath", "custom-obj/")]
    [TestCase("sharpproofprojectoutputkey", "custom-key")]
    public async Task ExistingOutputPathsWithDifferentCaseArePreservedInsteadOfSilentlyRedirected(string propertyName, string value)
    {
        ArgumentNullException.ThrowIfNull(propertyName);
        ArgumentNullException.ThrowIfNull(value);

        using var fixture = await CoverageFixture.CreateAsync();
        await fixture.WriteAsync(
            "Directory.Build.props",
            $"<Project><PropertyGroup><{propertyName}>{value}</{propertyName}></PropertyGroup></Project>"
        );
        var before = await fixture.SnapshotAsync();

        await Assert.ThatAsync(
            async () => _ = await fixture.InitializeAsync("container", Image),
            Throws.TypeOf<InvalidOperationException>()
        );
        Assert.That(await fixture.SnapshotAsync(), Is.EqualTo(before));
    }

    [Test]
    public async Task NestedGuardedOutputPathDoesNotSatisfyContainerIsolation()
    {
        using var fixture = await CoverageFixture.CreateAsync();
        await fixture.WriteAsync(
            "Directory.Build.props",
            """
            <Project>
              <Choose>
                <When Condition="'false' == 'true'">
                  <PropertyGroup Condition="'$(SHARPPROOF_CONTAINER)' == '1'">
                    <BaseOutputPath>$(MSBuildThisFileDirectory).sharpproof-bin/$(SharpProofProjectOutputKey)/</BaseOutputPath>
                  </PropertyGroup>
                </When>
              </Choose>
            </Project>
            """
        );
        var before = await fixture.SnapshotAsync();

        await Assert.ThatAsync(
            async () => _ = await fixture.InitializeAsync("container", Image),
            Throws.TypeOf<InvalidOperationException>()
        );
        Assert.That(await fixture.SnapshotAsync(), Is.EqualTo(before));
    }

    [Test]
    public async Task MatchingTopLevelGuardedOutputPathsRemainAccepted()
    {
        using var fixture = await CoverageFixture.CreateAsync();
        await fixture.WriteAsync(
            "Directory.Build.props",
            """
            <Project>
              <PropertyGroup Condition="'$(SHARPPROOF_CONTAINER)' == '1'">
                <SharpProofProjectOutputKey>$([MSBuild]::MakeRelative('$(MSBuildThisFileDirectory)', '$(MSBuildProjectDirectory)'))/$(MSBuildProjectName)</SharpProofProjectOutputKey>
                <BaseIntermediateOutputPath>$(MSBuildThisFileDirectory).sharpproof-obj/$(SharpProofProjectOutputKey)/</BaseIntermediateOutputPath>
                <BaseOutputPath>$(MSBuildThisFileDirectory).sharpproof-bin/$(SharpProofProjectOutputKey)/</BaseOutputPath>
              </PropertyGroup>
            </Project>
            """ + "\n"
        );
        var before = await File.ReadAllTextAsync(Path.Combine(fixture.Root, "Directory.Build.props"), TestContext.CurrentContext.CancellationToken);

        var result = await fixture.InitializeAsync("container", Image);
        var after = await File.ReadAllTextAsync(Path.Combine(fixture.Root, "Directory.Build.props"), TestContext.CurrentContext.CancellationToken);

        Assert.That(result.Files.Single(static file =>
        {
            ArgumentNullException.ThrowIfNull(file);
            return Path.GetFileName(file.Path) == "Directory.Build.props";
        }).Changed, Is.False);
        Assert.That(after, Is.EqualTo(before));
    }

    [Test]
    public async Task ProjectEncodingAndCrLfConventionsSurviveApplyAndReapply()
    {
        using var fixture = await CoverageFixture.CreateAsync();
        const string project =
            "<?xml version=\"1.0\" encoding=\"utf-8\"?>\r\n<Project Sdk=\"Microsoft.NET.Sdk\">\r\n  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>\r\n</Project>\r\n";
        await File.WriteAllTextAsync(fixture.ProjectPath, project, new UTF8Encoding(true), TestContext.CurrentContext.CancellationToken);
        _ = await fixture.InitializeAsync("portable", null);
        var bytes = await File.ReadAllBytesAsync(fixture.ProjectPath, TestContext.CurrentContext.CancellationToken);

        Assert.That(bytes[0], Is.EqualTo(0xEF));
        Assert.That(bytes[1], Is.EqualTo(0xBB));
        Assert.That(bytes[2], Is.EqualTo(0xBF));

        var text = Encoding.UTF8.GetString(bytes);

        Assert.That(text, Does.Contain("\r\n"));
        Assert.That(text.Replace("\r\n", string.Empty, StringComparison.Ordinal), Does.Not.Contain("\n"));
        _ = await fixture.InitializeAsync("portable", null);

        Assert.That(await File.ReadAllBytesAsync(fixture.ProjectPath, TestContext.CurrentContext.CancellationToken), Is.EqualTo(bytes));
    }

    [Test]
    public async Task ContradictoryFilePlansCannotModifyTheOriginalTarget()
    {
        using var fixture = await CoverageFixture.CreateAsync();
        var before = await fixture.SnapshotAsync();
        var plan = new SetupInitializerFiles(TestContext.CurrentContext.CancellationToken);
        await plan.AddAsync(fixture.ProjectPath, "first planned change", TestContext.CurrentContext.CancellationToken);

        await Assert.ThatAsync(
            () => plan.AddAsync(fixture.ProjectPath, "second planned change", TestContext.CurrentContext.CancellationToken),
            Throws.TypeOf<InvalidOperationException>()
        );
        Assert.That(await fixture.SnapshotAsync(), Is.EqualTo(before));
    }

    [Test]
    public async Task LinkedConfigFilesAreNeverReplaced()
    {
        if (!OperatingSystem.IsLinux())
        {
            Assert.Ignore("Symbolic-link safety runs in the canonical Linux container.");
            return;
        }
        using var fixture = await CoverageFixture.CreateAsync();
        await fixture.WriteAsync("original.config", "<configuration />");
        var original = Path.Combine(fixture.Root, "original.config");
        var link = Path.Combine(fixture.Root, "NuGet.Config");
        File.CreateSymbolicLink(link, original);

        await Assert.ThatAsync(async () => _ = await fixture.InitializeAsync("portable", null), Throws.TypeOf<InvalidOperationException>());
        Assert.That(new FileInfo(link).LinkTarget, Is.EqualTo(original));
        Assert.That(await File.ReadAllTextAsync(original, TestContext.CurrentContext.CancellationToken), Is.EqualTo("<configuration />"));
        Assert.That(await File.ReadAllTextAsync(fixture.ProjectPath, TestContext.CurrentContext.CancellationToken), Is.EqualTo(Project));
    }

    [Test]
    public async Task LinkedProjectDirectoriesCannotRedirectSetupWrites()
    {
        if (!OperatingSystem.IsLinux())
        {
            Assert.Ignore("Symbolic-link safety runs in the canonical Linux container.");
            return;
        }
        using var fixture = await CoverageFixture.CreateAsync();
        await fixture.WriteAsync("real/Linked.csproj", Project);
        var originalDirectory = Path.Combine(fixture.Root, "real");
        var linkedDirectory = Path.Combine(fixture.Root, "linked");
        Directory.CreateSymbolicLink(linkedDirectory, originalDirectory);

        await Assert.ThatAsync(
            async () =>
                _ = await SetupInitializer.InitializeAsync(
                    Path.Combine(linkedDirectory, "Linked.csproj"),
                    "portable",
                    true,
                    null,
                    TestContext.CurrentContext.CancellationToken
                ),
            Throws.TypeOf<InvalidOperationException>()
        );
        Assert.That(
            await File.ReadAllTextAsync(Path.Combine(originalDirectory, "Linked.csproj"), TestContext.CurrentContext.CancellationToken),
            Is.EqualTo(Project)
        );
        Assert.That(File.Exists(Path.Combine(originalDirectory, "NuGet.Config")), Is.False);
    }

    [Test]
    public async Task AFileAtTheManifestDirectoryPathBlocksTheWholePlan()
    {
        using var fixture = await CoverageFixture.CreateAsync();
        await fixture.WriteAsync(".config", "preserve this file");
        var before = await fixture.SnapshotAsync();

        await Assert.ThatAsync(async () => _ = await fixture.InitializeAsync("portable", null), Throws.TypeOf<InvalidOperationException>());
        Assert.That(await fixture.SnapshotAsync(), Is.EqualTo(before));
    }

    [TestCase("<configuration />")]
    [TestCase("<Project Sdk=\"Microsoft.NET.Sdk\"><broken>")]
    [TestCase("<!DOCTYPE Project><Project Sdk=\"Microsoft.NET.Sdk\" />")]
    public async Task UnsupportedOrMalformedProjectXmlFailsWithoutPartialSetup(string project)
    {
        ArgumentNullException.ThrowIfNull(project);

        using var fixture = await CoverageFixture.CreateAsync();
        await File.WriteAllTextAsync(fixture.ProjectPath, project, TestContext.CurrentContext.CancellationToken);
        var before = await fixture.SnapshotAsync();

        await Assert.ThatAsync(async () => _ = await fixture.InitializeAsync("portable", null), Throws.TypeOf<InvalidDataException>());
        Assert.That(await fixture.SnapshotAsync(), Is.EqualTo(before));
    }

    [TestCase("1.0.0-preview.1", "1.0.0-preview.1")]
    [TestCase("1.0.0-preview.1+abcdef1234", "1.0.0-preview.1")]
    [TestCase("1.2.3.4-rc.1+build.2", "1.2.3.4-rc.1")]
    [TestCase("1.2.3+build.7", "1.2.3")]
    [TestCase("1.2", "1.2")]
    public void InstalledVersionMetadataKeepsValidPackagePinsAndDropsBuildMetadata(string metadata, string expected)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        ArgumentNullException.ThrowIfNull(expected);

        Assert.That(SetupInitializer.ResolvePackageVersion(metadata), Is.EqualTo(expected));
    }

    [TestCase(null)]
    [TestCase("")]
    [TestCase("1.2.3-")]
    [TestCase("1.2.3-preview..1")]
    [TestCase("1.2.3-preview_1")]
    [TestCase("1..3")]
    [TestCase("1.2.3+")]
    [TestCase("1.2.3+build..1")]
    [TestCase("1.2.3+build+second")]
    [TestCase("1.2.3+branch/name")]
    public void InvalidInstalledVersionMetadataCannotGenerateUnrestorablePins(string? metadata)
    {
        Assert.Throws<InvalidOperationException>(new Action(() => SetupInitializer.ResolvePackageVersion(metadata)));
    }

    private const string Project =
        "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>";
    private const string Image =
        "ghcr.io/alexyorke/sharpproof-preview@sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";

    private sealed class CoverageFixture : IDisposable
    {
        internal string Root { get; } = Path.Combine(Path.GetTempPath(), "sharpproof-init-coverage-" + Guid.NewGuid().ToString("N"));
        internal string ProjectPath => Path.Combine(Root, "Consumer.csproj");

        private CoverageFixture()
        {
            Directory.CreateDirectory(Root);
        }

        internal static async Task<CoverageFixture> CreateAsync()
        {
            var fixture = new CoverageFixture();
            try
            {
                var token = TestContext.CurrentContext.CancellationToken;
                await File.WriteAllTextAsync(fixture.ProjectPath, Project, token);
                return fixture;
            }
            catch
            {
                fixture.Dispose();
                throw;
            }
        }

        internal Task<SetupInitializationResult> InitializeAsync(string verification, string? image)
        {
            ArgumentException.ThrowIfNullOrEmpty(verification);
            return SetupInitializer.InitializeAsync(ProjectPath, verification, true, image, TestContext.CurrentContext.CancellationToken);
        }

        internal async Task WriteAsync(string relativePath, string content)
        {
            ArgumentException.ThrowIfNullOrEmpty(relativePath);
            ArgumentNullException.ThrowIfNull(content);
            var path = Path.Combine(Root, relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllTextAsync(path, content, TestContext.CurrentContext.CancellationToken);
        }

        internal async Task<Dictionary<string, string>> SnapshotAsync()
        {
            var token = TestContext.CurrentContext.CancellationToken;
            var entries = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var path in Directory.EnumerateFileSystemEntries(Root, "*", SearchOption.AllDirectories))
            {
                entries.Add(path, Directory.Exists(path) ? "directory" : await File.ReadAllTextAsync(path, token));
            }
            return entries;
        }

        public void Dispose()
        {
            Directory.Delete(Root, recursive: true);
        }
    }
}
