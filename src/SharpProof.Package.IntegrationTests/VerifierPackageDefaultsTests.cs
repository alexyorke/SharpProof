using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using NUnit.Framework;

namespace SharpProof.Package.Test;

[TestFixture]
[Parallelizable(ParallelScope.Children)]
public sealed class VerifierPackageDefaultsTests
{
    private static readonly TempDirectory s_packageCache = TempDirectory.CreateOwned(
        "SharpProof.Verifier.Defaults.Test",
        "package-cache-",
        "Refusing to remove an unexpected verifier-defaults package cache."
    );

    private static readonly TempDirectory s_batchRoot = TempDirectory.CreateOwned(
        "SharpProof.Verifier.Defaults.Test",
        "batch-",
        "Refusing to remove an unexpected verifier-defaults batch directory."
    );

    private static BatchResult? s_defaultsBatch;

    private const string Source = """
        using SharpProof.Attributes;
        public static class Subject {
            public static long Identity(long value) {
                Contract.Ensures(Contract.Result<long>() == value);
                return value;
            }
        }
        """;

    private const string ProbeTargets = """
        <Project>
          <Target Name="_SharpProofTestCaptureDefaults"
                  BeforeTargets="_CheckForInvalidConfigurationAndPlatform;PrepareForBuild"
                  Condition="'$(MSBuildProjectFile)' == '$(_SharpProofTestProbeProject)'">
            <ItemGroup>
              <_SharpProofTestExplicitPkgRef Include="@(PackageReference)" Condition="'%(PackageReference.IsImplicitlyDefined)' != 'true'" />
              <_SharpProofTestProbeLine Include="SharpProofProfile=$(SharpProofProfile)" />
              <_SharpProofTestProbeLine Include="SharpProofVerify=$(SharpProofVerify)" />
              <_SharpProofTestProbeLine Include="SharpProofVerifyPolicy=$(SharpProofVerifyPolicy)" />
              <_SharpProofTestProbeLine Include="SharpProofAssumptionPolicy=$(SharpProofAssumptionPolicy)" />
              <_SharpProofTestProbeLine Include="_SharpProofVerifierPackagePresent=$(_SharpProofVerifierPackagePresent)" />
              <_SharpProofTestProbeLine Include="@(_SharpProofTestExplicitPkgRef->'PackageReference=%(Identity)')" />
            </ItemGroup>
            <WriteLinesToFile File="$(_SharpProofTestProbeOutput)" Lines="@(_SharpProofTestProbeLine)" Overwrite="true" Encoding="UTF-8" />
          </Target>
        </Project>
        """;

    private static readonly ImmutableArray<(string PackageId, string Framework)> s_strictCases =
    [
        ("SharpProof", "net461"),
        ("SharpProof", "net462"),
        ("SharpProof", "net472"),
        ("SharpProof", "net48"),
        ("SharpProof", "net481"),
        ("SharpProof", "netstandard2.0"),
        ("SharpProof", "netcoreapp2.0"),
        ("SharpProof", "netcoreapp3.1"),
        ("SharpProof", "net5.0"),
        ("SharpProof", "net6.0"),
        ("SharpProof", "net7.0"),
        ("SharpProof", "net9.0"),
        ("SharpProof", "net8.0"),
        ("SharpProof", "net10.0"),
        ("SharpProof.Verifier", "net8.0"),
        ("SharpProof.Verifier", "net10.0"),
    ];

    private static readonly ImmutableArray<(string PackageId, string Profile)> s_explicitProfileCases =
    [
        ("SharpProof", "advisory"),
        ("SharpProof", "off"),
        ("SharpProof.Verifier", "advisory"),
        ("SharpProof.Verifier", "off"),
    ];

    private static readonly ImmutableArray<(string PackageId, string Framework)> s_refutedCases =
    [
        ("SharpProof", "net461"),
        ("SharpProof", "net472"),
        ("SharpProof", "net481"),
        ("SharpProof", "netstandard2.0"),
        ("SharpProof", "netcoreapp2.0"),
        ("SharpProof", "net10.0"),
        ("SharpProof.Verifier", "net10.0"),
    ];

    private static readonly ImmutableArray<string> s_explicitPolicyPackages = ["SharpProof", "SharpProof.Verifier"];

    [OneTimeSetUp]
    public async Task BuildDefaultsBatchAsync()
    {
        s_defaultsBatch = await RunAllDefaultsBatchAsync();
    }

    [OneTimeTearDown]
    public void RemovePackageCache()
    {
        s_batchRoot.Dispose();
        s_packageCache.Dispose();
    }

    private static BatchResult RequireBatch() =>
        s_defaultsBatch ?? throw new InvalidOperationException("The verifier-defaults batch has not been initialized.");

    private static string GetProjectErrorLines(BatchResult batch, string directory)
    {
        var projectPath = Path.Combine(directory, "Consumer.csproj");
        return string.Join(
            '\n',
            batch.Output.Split('\n').Where(line => line.Contains(": error ", StringComparison.Ordinal) && line.Contains(projectPath, StringComparison.OrdinalIgnoreCase))
        );
    }

    [TestCase("SharpProof", "net461", TestName = "StrictDefaultSharpProofNet461")]
    [TestCase("SharpProof", "net462", TestName = "StrictDefaultSharpProofNet462")]
    [TestCase("SharpProof", "net472", TestName = "StrictDefaultSharpProofNet472")]
    [TestCase("SharpProof", "net48", TestName = "StrictDefaultSharpProofNet48")]
    [TestCase("SharpProof", "net481", TestName = "StrictDefaultSharpProofNet481")]
    [TestCase("SharpProof", "netstandard2.0", TestName = "StrictDefaultSharpProofNetStandard20")]
    [TestCase("SharpProof", "netcoreapp2.0", TestName = "StrictDefaultSharpProofNetCoreApp20")]
    [TestCase("SharpProof", "netcoreapp3.1", TestName = "StrictDefaultSharpProofNetCoreApp31")]
    [TestCase("SharpProof", "net5.0", TestName = "StrictDefaultSharpProofNet5")]
    [TestCase("SharpProof", "net6.0", TestName = "StrictDefaultSharpProofNet6")]
    [TestCase("SharpProof", "net7.0", TestName = "StrictDefaultSharpProofNet7")]
    [TestCase("SharpProof", "net9.0", TestName = "StrictDefaultSharpProofNet9")]
    [TestCase("SharpProof", "net8.0", TestName = "StrictDefaultSharpProofNet8")]
    [TestCase("SharpProof", "net10.0", TestName = "StrictDefaultSharpProofNet10")]
    [TestCase("SharpProof.Verifier", "net8.0", TestName = "StrictDefaultVerifierNet8")]
    [TestCase("SharpProof.Verifier", "net10.0", TestName = "StrictDefaultVerifierNet10")]
    public async Task OnePackageReferenceRunsStrictVerificationWithoutSharpProofProperties(string packageId, string framework)
    {
        ArgumentNullException.ThrowIfNull(packageId);
        ArgumentNullException.ThrowIfNull(framework);

        var batch = RequireBatch();
        var caseKey = StrictCaseKey(packageId, framework);
        var directory = batch.ProjectDirectories[caseKey];
        var status = await ReadBuildStatusAsync(directory);
        var snapshot = await ReadDefaultsSnapshotAsync(directory, batch.Output);

        Assert.That(status, Is.EqualTo("succeeded"), batch.Output);
        Assert.That(GetProjectErrorLines(batch, directory), Is.Empty, batch.Output);
        AssertSnapshotProperties(snapshot, "strict", verify: true, packageId);

        var resultPath = Path.Combine(directory, "obj", "Release", framework, "SharpProof", "result.json");
        using var result = JsonDocument.Parse(await File.ReadAllTextAsync(resultPath, TestContext.CurrentContext.CancellationToken));

        Assert.That(result.RootElement.GetProperty("runStatus").GetString(), Is.EqualTo("Complete"));
        Assert.That(result.RootElement.GetProperty("claimResults").GetArrayLength(), Is.EqualTo(1));
        Assert.That(result.RootElement.GetProperty("claimResults")[0].GetProperty("outcome").GetString(), Is.EqualTo("Proven"));
        Assert.That(result.RootElement.GetProperty("claimResults")[0].GetProperty("vacuity").GetString(), Is.EqualTo("None"));
    }

    [TestCase("SharpProof", "advisory", TestName = "ExplicitProfileSharpProofAdvisory")]
    [TestCase("SharpProof", "off", TestName = "ExplicitProfileSharpProofOff")]
    [TestCase("SharpProof.Verifier", "advisory", TestName = "ExplicitProfileVerifierAdvisory")]
    [TestCase("SharpProof.Verifier", "off", TestName = "ExplicitProfileVerifierOff")]
    public async Task ExplicitProfileOverridesCompletePackageDefaults(string packageId, string profile)
    {
        ArgumentNullException.ThrowIfNull(packageId);
        ArgumentNullException.ThrowIfNull(profile);

        var batch = RequireBatch();
        var caseKey = ExplicitProfileCaseKey(packageId, profile);
        var directory = batch.ProjectDirectories[caseKey];
        var status = await ReadBuildStatusAsync(directory);
        var snapshot = await ReadDefaultsSnapshotAsync(directory, batch.Output);

        Assert.That(status, Is.EqualTo("succeeded"), batch.Output);
        Assert.That(GetProjectErrorLines(batch, directory), Is.Empty, batch.Output);
        AssertSnapshotProperties(snapshot, profile, verify: false, packageId);
        Assert.That(File.Exists(Path.Combine(directory, "obj", "Release", "net10.0", "SharpProof", "result.json")), Is.False);
    }

    [TestCase("SharpProof", "net461", TestName = "RefutedDefaultSharpProofNet461")]
    [TestCase("SharpProof", "net472", TestName = "RefutedDefaultSharpProofNet472")]
    [TestCase("SharpProof", "net481", TestName = "RefutedDefaultSharpProofNet481")]
    [TestCase("SharpProof", "netstandard2.0", TestName = "RefutedDefaultSharpProofNetStandard20")]
    [TestCase("SharpProof", "netcoreapp2.0", TestName = "RefutedDefaultSharpProofNetCoreApp20")]
    [TestCase("SharpProof", "net10.0", TestName = "RefutedDefaultSharpProofNet10")]
    [TestCase("SharpProof.Verifier", "net10.0", TestName = "RefutedDefaultVerifierNet10")]
    public async Task OnePackageReferenceFailsTheBuildForARefutedClaimByDefault(string packageId, string framework)
    {
        ArgumentNullException.ThrowIfNull(packageId);
        ArgumentNullException.ThrowIfNull(framework);

        var batch = RequireBatch();
        var caseKey = RefutedCaseKey(packageId, framework);
        var directory = batch.ProjectDirectories[caseKey];

        Assert.That(batch.ExitCode, Is.Not.Zero, batch.Output);
        Assert.That(GetProjectErrorLines(batch, directory), Does.Contain("SP0051"), batch.Output);
        Assert.That(
            File.Exists(Path.Combine(directory, "obj", "Release", framework, "SharpProof", "result.json")),
            Is.True,
            batch.Output
        );

        using var result = JsonDocument.Parse(
            await File.ReadAllTextAsync(Path.Combine(directory, "obj", "Release", framework, "SharpProof", "result.json"), TestContext.CurrentContext.CancellationToken)
        );

        Assert.That(result.RootElement.GetProperty("claimResults")[0].GetProperty("outcome").GetString(), Is.EqualTo("Refuted"));
    }

    [TestCase("SharpProof")]
    [TestCase("SharpProof.Verifier")]
    public async Task ExplicitSwitchAndPoliciesAreRetainedAndConflictingStrictOptOutFailsClosed(string packageId)
    {
        ArgumentNullException.ThrowIfNull(packageId);

        var batch = RequireBatch();
        var caseKey = ExplicitPolicyCaseKey(packageId);
        var directory = batch.ProjectDirectories[caseKey];
        var status = await ReadBuildStatusAsync(directory);
        var snapshot = await ReadDefaultsSnapshotAsync(directory, batch.Output);

        Assert.That(snapshot.Properties["SharpProofProfile"], Is.EqualTo("strict"));
        Assert.That(snapshot.Properties["SharpProofVerify"], Is.EqualTo("false"));
        Assert.That(snapshot.Properties["SharpProofVerifyPolicy"], Is.EqualTo("advisory"));
        Assert.That(snapshot.Properties["SharpProofAssumptionPolicy"], Is.EqualTo("allow"));

        Assert.That(batch.ExitCode, Is.Not.Zero, batch.Output);
        Assert.That(status, Is.EqualTo("failed"), batch.Output);
        Assert.That(
            GetProjectErrorLines(batch, directory),
            Does.Contain("SharpProofProfile=strict requires SharpProofVerify=true"),
            batch.Output
        );
        Assert.That(File.Exists(Path.Combine(directory, "obj", "Release", "net10.0", "SharpProof", "result.json")), Is.False);
    }

    [Test]
    public async Task ProjectReferencingAVerifiedLibraryDoesNotInheritVerification()
    {
        using var directory = new TempDirectory("sharpproof-verifier-transitive-");
        var library = Directory.CreateDirectory(Path.Combine(directory.FullName, "Library")).FullName;
        var application = Directory.CreateDirectory(Path.Combine(directory.FullName, "Application")).FullName;
        await WriteConsumerAsync(library, "net10.0", profile: null, Source, "SharpProof");
        await IsolatedPackageFeedConfiguration.WriteAsync(directory.FullName, (await PackagedProductFeed.GetAsync()).Source);
        await WriteApplicationAsync(application, new XElement("ProjectReference", new XAttribute("Include", "../Library/Consumer.csproj")));
        var restore = await RunDotNetAsync(
            application,
            ["restore", "Application.csproj", "--packages", s_packageCache.FullName, "--nologo"]
        );

        Assert.That(restore.ExitCode, Is.Zero, restore.CombinedOutput);
        await AssertPropertiesAsync(library, "strict", verify: true, "SharpProof");
        await AssertNoSharpProofBuildAsync(application);
        var libraryResult = Path.Combine(library, "obj", "Release", "net10.0", "SharpProof", "result.json");
        using var result = JsonDocument.Parse(await File.ReadAllTextAsync(libraryResult, TestContext.CurrentContext.CancellationToken));

        Assert.That(result.RootElement.GetProperty("claimResults")[0].GetProperty("outcome").GetString(), Is.EqualTo("Proven"));
    }

    [Test]
    public async Task PackageDependingOnSharpProofDoesNotPassOnVerification()
    {
        using var directory = new TempDirectory("sharpproof-verifier-packed-library-");
        var library = Directory.CreateDirectory(Path.Combine(directory.FullName, "Library")).FullName;
        var application = Directory.CreateDirectory(Path.Combine(directory.FullName, "Application")).FullName;
        var libraryFeed = Directory.CreateDirectory(Path.Combine(directory.FullName, "feed")).FullName;
        await WriteConsumerAsync(library, "net10.0", profile: null, Source, "SharpProof");
        var libraryProject = Path.Combine(library, "Consumer.csproj");
        var project = XDocument.Parse(await File.ReadAllTextAsync(libraryProject, TestContext.CurrentContext.CancellationToken));
        project.Root!.Element("PropertyGroup")!.Add(new XElement("PackageId", "TransitiveLibrary"), new XElement("Version", "1.0.0"));
        await using (var output = File.Create(libraryProject))
        {
            await project.SaveAsync(output, SaveOptions.None, TestContext.CurrentContext.CancellationToken);
        }
        var pack = await RunDotNetAsync(
            library,
            ["pack", "Consumer.csproj", "-c", "Release", "-p:RestorePackagesPath=" + s_packageCache.FullName, "--nologo", "-o", libraryFeed]
        );

        Assert.That(pack.ExitCode, Is.Zero, pack.CombinedOutput);
        await WriteLibraryFeedConfigurationAsync(application, (await PackagedProductFeed.GetAsync()).Source, libraryFeed);
        await WriteApplicationAsync(
            application,
            new XElement("PackageReference", new XAttribute("Include", "TransitiveLibrary"), new XAttribute("Version", "1.0.0"))
        );
        var restore = await RunDotNetAsync(
            application,
            ["restore", "Application.csproj", "--packages", s_packageCache.FullName, "--nologo"]
        );

        Assert.That(restore.ExitCode, Is.Zero, restore.CombinedOutput);

        var assets = await File.ReadAllTextAsync(Path.Combine(application, "obj", "project.assets.json"), TestContext.CurrentContext.CancellationToken);

        Assert.That(assets, Does.Contain("\"SharpProof.Attributes/"));
        await AssertNoSharpProofBuildAsync(application);
    }

    private static async Task WriteApplicationAsync(string root, XElement reference)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(reference);
        var project = new XElement(
            "Project",
            new XAttribute("Sdk", "Microsoft.NET.Sdk"),
            new XElement("PropertyGroup", new XElement("TargetFramework", "net10.0"), new XElement("NuGetAudit", "false")),
            new XElement("ItemGroup", reference)
        );
        await File.WriteAllTextAsync(Path.Combine(root, "Application.csproj"), project.ToString(), new UTF8Encoding(false), TestContext.CurrentContext.CancellationToken);
        await File.WriteAllTextAsync(
            Path.Combine(root, "Program.cs"),
            "public static class Program { public static int Main() => Subject.Identity(1) == 1 ? 0 : 1; }\n",
            new UTF8Encoding(false)
, TestContext.CurrentContext.CancellationToken        );
    }

    private static async Task WriteLibraryFeedConfigurationAsync(string root, string productSource, string librarySource)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(productSource);
        ArgumentNullException.ThrowIfNull(librarySource);
        var product = PackageTestXml.EscapeOrThrow(Path.GetFullPath(productSource), "Failed to escape the product source.");
        var library = PackageTestXml.EscapeOrThrow(Path.GetFullPath(librarySource), "Failed to escape the library source.");
        await File.WriteAllTextAsync(
            Path.Combine(root, "NuGet.config"),
            $"""
            <?xml version="1.0" encoding="utf-8"?>
            <configuration>
              <packageSources>
                <clear />
                <add key="SharpProofLocal" value="{product}" />
                <add key="LibraryLocal" value="{library}" />
                <add key="nuget.org" value="https://api.nuget.org/v3/index.json" protocolVersion="3" />
              </packageSources>
              <packageSourceMapping>
                <packageSource key="SharpProofLocal"><package pattern="SharpProof*" /></packageSource>
                <packageSource key="LibraryLocal"><package pattern="TransitiveLibrary" /></packageSource>
                <packageSource key="nuget.org">
                  <package pattern="Microsoft.*" />
                  <package pattern="NETStandard.*" />
                  <package pattern="runtime.*" />
                  <package pattern="System.*" />
                </packageSource>
              </packageSourceMapping>
            </configuration>
            """,
            new UTF8Encoding(false)
, TestContext.CurrentContext.CancellationToken        );
    }

    private static async Task AssertNoSharpProofBuildAsync(string root)
    {
        ArgumentNullException.ThrowIfNull(root);
        var (build, snapshot) = await BuildWithDefaultsProbeAsync(root, "Application.csproj");
        Assert.That(build.ExitCode, Is.Zero, build.CombinedOutput);
        Assert.That(snapshot.Properties["SharpProofProfile"], Is.Empty, "SharpProofProfile");
        Assert.That(snapshot.Properties["SharpProofVerify"], Is.Empty, "SharpProofVerify");
        Assert.That(snapshot.Properties["_SharpProofVerifierPackagePresent"], Is.Empty, "_SharpProofVerifierPackagePresent");
        Assert.That(Directory.Exists(Path.Combine(root, "obj", "Release", "net10.0", "SharpProof")), Is.False, build.CombinedOutput);
    }

    private static async Task WriteConsumerAsync(string root, string framework, string? profile, string source, string packageId)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(framework);
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(packageId);
        var feed = await PackagedProductFeed.GetAsync();
        await IsolatedPackageFeedConfiguration.WriteAsync(root, feed.Source);
        var properties = new XElement("PropertyGroup", new XElement("TargetFramework", framework), new XElement("NuGetAudit", "false"));
        if (profile != null)
        {
            properties.Add(new XElement("SharpProofProfile", profile));
        }
        var project = new XElement(
            "Project",
            new XAttribute("Sdk", "Microsoft.NET.Sdk"),
            properties,
            new XElement(
                "ItemGroup",
                new XElement("PackageReference", new XAttribute("Include", packageId), new XAttribute("Version", feed.Version))
            )
        );
        await File.WriteAllTextAsync(Path.Combine(root, "Consumer.csproj"), project.ToString(), new UTF8Encoding(false), TestContext.CurrentContext.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(root, "Subject.cs"), source, new UTF8Encoding(false), TestContext.CurrentContext.CancellationToken);
    }

    private sealed record BatchResult(
        int ExitCode,
        string Output,
        ImmutableDictionary<string, string> ProjectDirectories
    );

    private static string StrictCaseKey(string packageId, string framework) => $"strict-{packageId}-{framework}";
    private static string ExplicitProfileCaseKey(string packageId, string profile) => $"profile-{packageId}-{profile}";
    private static string RefutedCaseKey(string packageId, string framework) => $"refuted-{packageId}-{framework}";
    private static string ExplicitPolicyCaseKey(string packageId) => $"policy-{packageId}";

    private static async Task<BatchResult> RunAllDefaultsBatchAsync()
    {
        var batchDir = Directory.CreateDirectory(Path.Combine(s_batchRoot.FullName, "all")).FullName;
        var projectDirs = ImmutableDictionary.CreateBuilder<string, string>(StringComparer.Ordinal);
        var refutedSource = Source.Replace("return value;", "return 0;", StringComparison.Ordinal);

        foreach (var (packageId, framework) in s_strictCases)
        {
            var key = StrictCaseKey(packageId, framework);
            var dir = Directory.CreateDirectory(Path.Combine(batchDir, key)).FullName;
            await WriteConsumerAsync(dir, framework, profile: null, Source, packageId);
            await WriteProbeTargetsAsync(dir);
            projectDirs[key] = dir;
        }

        foreach (var (packageId, profile) in s_explicitProfileCases)
        {
            var key = ExplicitProfileCaseKey(packageId, profile);
            var dir = Directory.CreateDirectory(Path.Combine(batchDir, key)).FullName;
            await WriteConsumerAsync(dir, "net10.0", profile, Source, packageId);
            await WriteProbeTargetsAsync(dir);
            projectDirs[key] = dir;
        }

        foreach (var (packageId, framework) in s_refutedCases)
        {
            var key = RefutedCaseKey(packageId, framework);
            var dir = Directory.CreateDirectory(Path.Combine(batchDir, key)).FullName;
            await WriteConsumerAsync(dir, framework, profile: null, refutedSource, packageId);
            await WriteProbeTargetsAsync(dir);
            projectDirs[key] = dir;
        }

        foreach (var packageId in s_explicitPolicyPackages)
        {
            var key = ExplicitPolicyCaseKey(packageId);
            var dir = Directory.CreateDirectory(Path.Combine(batchDir, key)).FullName;
            await WriteConsumerAsync(dir, "net10.0", profile: null, Source, packageId);
            var path = Path.Combine(dir, "Consumer.csproj");
            var project = XDocument.Parse(await File.ReadAllTextAsync(path, TestContext.CurrentContext.CancellationToken));
            project
                .Root!.Element("PropertyGroup")!
                .Add(
                    new XElement("SharpProofVerify", "false"),
                    new XElement("SharpProofVerifyPolicy", "advisory"),
                    new XElement("SharpProofAssumptionPolicy", "allow")
                );
            await File.WriteAllTextAsync(path, project.ToString(), new UTF8Encoding(false), TestContext.CurrentContext.CancellationToken);
            await WriteProbeTargetsAsync(dir);
            projectDirs[key] = dir;
        }

        return await ExecuteBatchTraversalAsync(batchDir, projectDirs.ToImmutable());
    }

    private static async Task<BatchResult> ExecuteBatchTraversalAsync(
        string batchDir,
        ImmutableDictionary<string, string> projectDirs
    )
    {
        var consumerItems = new StringBuilder();
        var runnerItems = new StringBuilder();

        foreach (var (_, dir) in projectDirs.OrderBy(static pair => pair.Key, StringComparer.Ordinal))
        {
            var consumerPath = Path.Combine(dir, "Consumer.csproj");
            var runnerPath = Path.Combine(dir, "run.proj");
            var probeTargetsPath = Path.Combine(dir, "defaults-probe.targets");
            var probeOutputPath = Path.Combine(dir, "defaults-probe.txt");
            var statusPath = Path.Combine(dir, "build-status.txt");

            var runnerXml = new XElement(
                "Project",
                new XElement(
                    "Target",
                    new XAttribute("Name", "RunCase"),
                    new XElement(
                        "MSBuild",
                        new XAttribute("Projects", consumerPath),
                        new XAttribute("Targets", "Build"),
                        new XAttribute(
                            "Properties",
                            string.Join(
                                ';',
                                "Configuration=Release",
                                "RestorePackagesPath=" + s_packageCache.FullName,
                                "CustomAfterMicrosoftCommonTargets=" + probeTargetsPath,
                                "_SharpProofTestProbeOutput=" + probeOutputPath,
                                "_SharpProofTestProbeProject=Consumer.csproj"
                            )
                        )
                    ),
                    new XElement(
                        "WriteLinesToFile",
                        new XAttribute("File", statusPath),
                        new XAttribute("Lines", "succeeded"),
                        new XAttribute("Overwrite", "true")
                    ),
                    new XElement("OnError", new XAttribute("ExecuteTargets", "WriteFailed"))
                ),
                new XElement(
                    "Target",
                    new XAttribute("Name", "WriteFailed"),
                    new XElement(
                        "WriteLinesToFile",
                        new XAttribute("File", statusPath),
                        new XAttribute("Lines", "failed"),
                        new XAttribute("Overwrite", "true")
                    )
                )
            );
            await File.WriteAllTextAsync(runnerPath, runnerXml.ToString(), new UTF8Encoding(false), TestContext.CurrentContext.CancellationToken);

            consumerItems.AppendLine($"    <BatchConsumer Include=\"{PackageTestXml.EscapeOrThrow(consumerPath, "Failed to escape consumer path.")}\" />");
            runnerItems.AppendLine($"    <BatchRunner Include=\"{PackageTestXml.EscapeOrThrow(runnerPath, "Failed to escape runner path.")}\" />");
        }

        var traversalPath = Path.Combine(batchDir, "Batch.proj");
        var escapedCache = PackageTestXml.EscapeOrThrow(s_packageCache.FullName, "Failed to escape package cache path.");
        var traversalXml = $"""
            <Project>
              <ItemGroup>
            {consumerItems}{runnerItems}  </ItemGroup>
              <Target Name="RestoreAndBuild">
                <MSBuild Projects="@(BatchConsumer)" Targets="Restore" Properties="RestorePackagesPath={escapedCache}" BuildInParallel="true" StopOnFirstFailure="false" />
                <MSBuild Projects="@(BatchRunner)" Targets="RunCase" BuildInParallel="true" StopOnFirstFailure="false" />
              </Target>
            </Project>
            """;
        await File.WriteAllTextAsync(traversalPath, traversalXml, new UTF8Encoding(false), TestContext.CurrentContext.CancellationToken);

        var result = await RunDotNetAsync(
            batchDir,
            ["msbuild", traversalPath, "-m", "-t:RestoreAndBuild", "--nologo", "-v:minimal"]
        );
        return new BatchResult(result.ExitCode, result.CombinedOutput, projectDirs);
    }

    private static Task WriteProbeTargetsAsync(string root)
    {
        return File.WriteAllTextAsync(
            Path.Combine(root, "defaults-probe.targets"),
            ProbeTargets,
            new UTF8Encoding(false),
            TestContext.CurrentContext.CancellationToken
        );
    }

    private static async Task<string> ReadBuildStatusAsync(string directory)
    {
        var statusPath = Path.Combine(directory, "build-status.txt");
        Assert.That(File.Exists(statusPath), Is.True, "Build status marker was not written for " + directory);
        return (await File.ReadAllTextAsync(statusPath, TestContext.CurrentContext.CancellationToken)).Trim();
    }

    private static async Task<BuildDefaultsSnapshot> ReadDefaultsSnapshotAsync(string root, string output)
    {
        var probeOutputPath = Path.Combine(root, "defaults-probe.txt");
        Assert.That(File.Exists(probeOutputPath), Is.True, "Defaults probe output was not written.\n" + output);
        var properties = ImmutableDictionary.CreateBuilder<string, string>(StringComparer.Ordinal);
        var packageReferences = ImmutableArray.CreateBuilder<string>();
        foreach (var line in await File.ReadAllLinesAsync(probeOutputPath, TestContext.CurrentContext.CancellationToken))
        {
            var separator = line.IndexOf('=', StringComparison.Ordinal);
            if (separator < 0)
            {
                continue;
            }
            var key = line[..separator];
            var value = line[(separator + 1)..];
            if (key == "PackageReference")
            {
                packageReferences.Add(value);
            }
            else
            {
                properties[key] = value;
            }
        }
        return new BuildDefaultsSnapshot(properties.ToImmutable(), packageReferences.ToImmutable());
    }

    private sealed record BuildDefaultsSnapshot(
        ImmutableDictionary<string, string> Properties,
        ImmutableArray<string> PackageReferences
    );

    private static async Task<(ProcessRunnerResult Build, BuildDefaultsSnapshot Snapshot)> BuildWithDefaultsProbeAsync(
        string root,
        string projectFile
    )
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(projectFile);
        var probeTargetsPath = Path.Combine(root, "defaults-probe.targets");
        var probeOutputPath = Path.Combine(root, "defaults-probe.txt");
        await WriteProbeTargetsAsync(root);
        var build = await RunDotNetAsync(
            root,
            [
                "build",
                projectFile,
                "-c",
                "Release",
                "-p:RestorePackagesPath=" + s_packageCache.FullName,
                "-p:CustomAfterMicrosoftCommonTargets=" + probeTargetsPath,
                "-p:_SharpProofTestProbeOutput=" + probeOutputPath,
                "-p:_SharpProofTestProbeProject=" + projectFile,
                "--nologo",
            ]
        );
        return (build, await ReadDefaultsSnapshotAsync(root, build.CombinedOutput));
    }

    private static void AssertSnapshotProperties(BuildDefaultsSnapshot snapshot, string profile, bool verify, string packageId)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(packageId);
        Assert.That(snapshot.Properties["SharpProofProfile"], Is.EqualTo(profile));
        Assert.That(snapshot.Properties["SharpProofVerify"], Is.EqualTo(verify ? "true" : "false"));
        if (verify)
        {
            Assert.That(snapshot.Properties["SharpProofVerifyPolicy"], Is.EqualTo("require-proven"));
            Assert.That(snapshot.Properties["SharpProofAssumptionPolicy"], Is.EqualTo("error"));
        }
        Assert.That(snapshot.PackageReferences, Has.Length.EqualTo(1));
        Assert.That(snapshot.PackageReferences[0], Is.EqualTo(packageId));
    }

    private static async Task AssertPropertiesAsync(string root, string profile, bool verify, string packageId)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(packageId);
        var evaluation = await RunDotNetAsync(
            root,
            [
                "msbuild",
                "Consumer.csproj",
                "--nologo",
                "-getProperty:SharpProofProfile,SharpProofVerify,SharpProofVerifyPolicy,SharpProofAssumptionPolicy",
                "-getItem:PackageReference",
            ]
        );
        Assert.That(evaluation.ExitCode, Is.Zero, evaluation.CombinedOutput);
        using var document = JsonDocument.Parse(evaluation.Output);
        var properties = document.RootElement.GetProperty("Properties");
        Assert.That(properties.GetProperty("SharpProofProfile").GetString(), Is.EqualTo(profile));
        Assert.That(properties.GetProperty("SharpProofVerify").GetString(), Is.EqualTo(verify ? "true" : "false"));
        if (verify)
        {
            Assert.That(properties.GetProperty("SharpProofVerifyPolicy").GetString(), Is.EqualTo("require-proven"));
            Assert.That(properties.GetProperty("SharpProofAssumptionPolicy").GetString(), Is.EqualTo("error"));
        }
        var references = document
            .RootElement.GetProperty("Items")
            .GetProperty("PackageReference")
            .EnumerateArray()
            .Where(static reference =>
                !reference.TryGetProperty("IsImplicitlyDefined", out var implicitReference)
                || !string.Equals(implicitReference.GetString(), "true", StringComparison.OrdinalIgnoreCase)
            )
            .ToImmutableArray();
        Assert.That(references, Has.Length.EqualTo(1));
        Assert.That(references[0].GetProperty("Identity").GetString(), Is.EqualTo(packageId));
    }

    private static Task<ProcessRunnerResult> RunDotNetAsync(string root, ImmutableArray<string> arguments)
    {
        ArgumentNullException.ThrowIfNull(root);
        if (arguments.IsDefault)
        {
            throw new ArgumentNullException(nameof(arguments));
        }
        var startInfo = ProcessRunner.CreateStartInfo(root, "dotnet", arguments);
        return ProcessRunner.RunCapturedAsync(startInfo, TestContext.CurrentContext.CancellationToken);
    }
}
