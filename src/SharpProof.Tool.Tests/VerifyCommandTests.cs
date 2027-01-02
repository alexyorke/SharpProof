using NUnit.Framework;
using SharpProof.Tool;

namespace SharpProof.Tool.Test;

[TestFixture]
[Parallelizable(ParallelScope.Children)]
public sealed class VerifyCommandTests
{
    [Test]
    public async Task RemovedInjectedReferenceCannotReportSuccess()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var root = Directory.CreateTempSubdirectory("sharpproof-remove-");
        try
        {
            var project = Path.Combine(root.FullName, "App.csproj");
            await File.WriteAllTextAsync(
                project,
                """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net10.0</TargetFramework><NuGetAudit>false</NuGetAudit></PropertyGroup>
                  <ItemGroup><PackageReference Remove="SharpProof" /></ItemGroup>
                </Project>
                """,
                ct
            );
            var result = await VerifyCommand.RunAsync(project, null, null, null, null, false, null, ct);
            Assert.That(result.ExitCode, Is.EqualTo(1), result.Message);
            Assert.That(result.Message, Does.Contain("verification did not run"));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task CentralVersionPolicyRespectsTheRequestedVersion(bool hasConflictingPin)
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var root = Directory.CreateTempSubdirectory("sharpproof-pins-");
        try
        {
            var project = Path.Combine(root.FullName, "App.csproj");
            await File.WriteAllTextAsync(
                project,
                """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
                </Project>
                """,
                ct
            );
            await File.WriteAllTextAsync(
                Path.Combine(root.FullName, "Directory.Packages.props"),
                "<Project><PropertyGroup><ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>"
                    + "<CentralPackageVersionOverrideEnabled>false</CentralPackageVersionOverrideEnabled></PropertyGroup>"
                    + (hasConflictingPin ? "<ItemGroup><PackageVersion Include=\"SharpProof\" Version=\"2.0.0\" /></ItemGroup>" : "")
                    + "</Project>",
                ct
            );
            var result = await VerifyCommand.RunAsync(
                project,
                null,
                null,
                null,
                null,
                false,
                "1.2.3",
                async (command, directory, timeout, token, args) =>
                {
                    if (args[0] == "msbuild")
                    {
                        return await ToolProcess.RunAsync(command, directory, timeout, token, args);
                    }
                    var injection = args.Single(static arg =>
                        arg.StartsWith("-p:CustomBeforeMicrosoftCommonProps=", StringComparison.Ordinal)
                    );
                    var query = await ToolProcess.RunAsync(
                        command,
                        directory,
                        timeout,
                        token,
                        "msbuild",
                        project,
                        "-nologo",
                        injection,
                        "-getItem:PackageVersion"
                    );
                    using var json = System.Text.Json.JsonDocument.Parse(query.Output);
                    var versions = json.RootElement.GetProperty("Items").GetProperty("PackageVersion").EnumerateArray();
                    Assert.That(
                        versions
                            .Single(static item => item.GetProperty("Identity").GetString() == "SharpProof")
                            .GetProperty("Version")
                            .GetString(),
                        Is.EqualTo("1.2.3")
                    );
                    return (0, "Build succeeded.");
                },
                ct
            );
            Assert.That(result.ExitCode, Is.EqualTo(hasConflictingPin ? 1 : 0), result.Message);
            if (hasConflictingPin)
            {
                Assert.That(result.Message, Does.Contain("2.0.0"));
            }
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [TestCase("build", "excludeassets")]
    [TestCase("All", "ExcludeAssets")]
    public async Task ExcludedVerifierAssetsCannotReportSuccess(string excluded, string metadata)
    {
        ArgumentNullException.ThrowIfNull(excluded);
        ArgumentNullException.ThrowIfNull(metadata);

        var ct = TestContext.CurrentContext.CancellationToken;
        var root = Directory.CreateTempSubdirectory("sharpproof-excluded-");
        try
        {
            var project = Path.Combine(root.FullName, "App.csproj");
            await File.WriteAllTextAsync(
                project,
                $"""
                <Project>
                  <ItemGroup><PackageReference Include="SharpProof.Verifier" {metadata}="{excluded}" /></ItemGroup>
                </Project>
                """,
                ct
            );
            var result = await VerifyCommand.RunAsync(
                project,
                null,
                null,
                null,
                null,
                false,
                null,
                (command, directory, timeout, token, args) =>
                    args[0] == "build"
                        ? Task.FromResult((0, "Build succeeded."))
                        : ToolProcess.RunAsync(command, directory, timeout, token, args),
                ct
            );
            Assert.That(result.ExitCode, Is.EqualTo(1), result.Message);
            Assert.That(result.Message, Does.Contain("build"));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Test]
    public async Task NoRestoreCannotVerifyWithMissingVerifierAssets()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var root = Directory.CreateTempSubdirectory("sharpproof-missing-");
        try
        {
            var project = Path.Combine(root.FullName, "App.csproj");
            await File.WriteAllTextAsync(
                project,
                """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net10.0</TargetFramework><NuGetAudit>false</NuGetAudit></PropertyGroup>
                </Project>
                """,
                ct
            );
            var restore = await ToolProcess.RunAsync("dotnet", root.FullName, TimeSpan.FromMinutes(1), ct, "restore", project);
            Assert.That(restore.ExitCode, Is.Zero, restore.Output);
            var result = await VerifyCommand.RunAsync(project, null, null, null, null, true, null, ct);
            Assert.That(result.ExitCode, Is.EqualTo(1), result.Message);
            Assert.That(result.Message, Does.Contain("--no-restore"));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [TestCase("<SharpProofVerify>false</SharpProofVerify>")]
    [TestCase("<DesignTimeBuild>true</DesignTimeBuild>")]
    public async Task LocalVerificationOverrideCannotReportSuccess(string setting)
    {
        ArgumentNullException.ThrowIfNull(setting);

        var ct = TestContext.CurrentContext.CancellationToken;
        var root = Directory.CreateTempSubdirectory("sharpproof-overridden-");
        try
        {
            var project = Path.Combine(root.FullName, "App.csproj");
            await File.WriteAllTextAsync(
                project,
                $"""
                <Project TreatAsLocalProperty="SharpProofVerify">
                  <PropertyGroup>{setting}</PropertyGroup>
                  <ItemGroup><PackageReference Include="SharpProof" /></ItemGroup>
                </Project>
                """,
                ct
            );
            var result = await VerifyCommand.RunAsync(
                project,
                null,
                null,
                null,
                null,
                false,
                null,
                (command, directory, timeout, token, args) =>
                    args[0] == "build"
                        ? Task.FromResult((0, "Build succeeded."))
                        : ToolProcess.RunAsync(command, directory, timeout, token, args),
                ct
            );
            Assert.That(result.ExitCode, Is.EqualTo(1), result.Message);
            Assert.That(result.Message, Does.Contain("SharpProofVerify"));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Test]
    public async Task DisabledProfileCannotReportVerificationSuccess()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var root = Directory.CreateTempSubdirectory("sharpproof-disabled-");
        try
        {
            var project = Path.Combine(root.FullName, "App.csproj");
            await File.WriteAllTextAsync(
                project,
                """
                <Project>
                  <PropertyGroup><SharpProofProfile>Off</SharpProofProfile></PropertyGroup>
                  <ItemGroup><PackageReference Include="SharpProof" /></ItemGroup>
                </Project>
                """,
                ct
            );
            var result = await VerifyCommand.RunAsync(
                project,
                null,
                null,
                null,
                null,
                false,
                null,
                (command, directory, timeout, token, args) =>
                    args[0] == "build"
                        ? Task.FromResult((0, "Build succeeded."))
                        : ToolProcess.RunAsync(command, directory, timeout, token, args),
                ct
            );
            Assert.That(result.ExitCode, Is.EqualTo(1), result.Message);
            Assert.That(result.Message, Does.Contain("SharpProofProfile"));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [TestCase("<!-- <PackageReference Include=\"SharpProof\" /> -->", false)]
    [TestCase("<None Include=\"SharpProof\" />", false)]
    [TestCase("<PackageReference Include = 'SharpProof.Verifier' Version='1.0.0' />", true)]
    [TestCase("<PackageReference Include=\"SharpProof\" Condition=\"'$(Configuration)' == 'Debug'\" />", false)]
    [TestCase(
        "<PackageReference Include=\"SharpProof\" Condition=\"'$(Configuration)' == 'Release' and '$(TargetFramework)' == 'net8.0'\" />",
        true
    )]
    public async Task VerificationUsesOnlyActivePackageReferences(string item, bool referenced)
    {
        ArgumentNullException.ThrowIfNull(item);

        var root = Directory.CreateTempSubdirectory("sharpproof-evaluated-verify-");
        try
        {
            var project = Path.Combine(root.FullName, "App.csproj");
            var ct = TestContext.CurrentContext.CancellationToken;
            await File.WriteAllTextAsync(project, "<Project><ItemGroup>" + item + "</ItemGroup></Project>", ct);
            var result = await VerifyCommand.RunAsync(
                project,
                "Release",
                "net8.0",
                null,
                null,
                false,
                "1.2.3",
                (command, directory, timeout, token, args) =>
                    args[0] == "build"
                        ? Task.FromResult((0, "Build succeeded."))
                        : ToolProcess.RunAsync(command, directory, timeout, token, args),
                ct
            );
            Assert.That(result.ExitCode, Is.Zero, result.Message);
            Assert.That(result.Message, Does.Contain(referenced ? "project-referenced" : "zero-invasion"));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Test]
    public async Task InnerBuildReferencesAreEvaluatedForEveryFramework()
    {
        var root = Directory.CreateTempSubdirectory("sharpproof-multitarget-verify-");
        try
        {
            var project = Path.Combine(root.FullName, "App.csproj");
            var ct = TestContext.CurrentContext.CancellationToken;
            await File.WriteAllTextAsync(
                project,
                """
                <Project>
                  <PropertyGroup><TargetFrameworks>net8.0;net10.0</TargetFrameworks></PropertyGroup>
                  <ItemGroup Condition="'$(TargetFramework)' != ''">
                    <PackageReference Include="SharpProof" Version="1.0.0" />
                  </ItemGroup>
                </Project>
                """,
                ct
            );
            var result = await VerifyCommand.RunAsync(
                project,
                null,
                null,
                null,
                null,
                false,
                "1.2.3",
                (command, directory, timeout, token, args) =>
                    args[0] == "build"
                        ? Task.FromResult((0, "Build succeeded."))
                        : ToolProcess.RunAsync(command, directory, timeout, token, args),
                ct
            );
            Assert.That(result.ExitCode, Is.Zero, result.Message);
            Assert.That(result.Message, Does.Contain("project-referenced"));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [TestCase(null)]
    [TestCase("net10.0")]
    public async Task InjectOnlyForMissingInnerBuilds(string? framework)
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var project = Path.GetTempFileName();
        try
        {
            var result = await VerifyCommand.RunAsync(
                project,
                null,
                framework,
                null,
                null,
                false,
                null,
                async (_, _, _, token, args) =>
                {
                    if (args[0] == "msbuild")
                    {
                        if (args.Contains("-p:TargetFramework=net8.0"))
                        {
                            return (0, """{"Items":{"PackageReference":[{"Identity":"SharpProof.Verifier"}]}}""");
                        }
                        if (args.Contains("-p:TargetFramework=net10.0"))
                        {
                            return (0, """{"Properties":{"TargetFrameworks":"net8.0;net10.0"},"Items":{"PackageReference":[]}}""");
                        }
                        return (0, """{"Properties":{"TargetFrameworks":"net8.0;net10.0"}}""");
                    }
                    var props = args.Single(static arg => arg.StartsWith("-p:CustomBeforeMicrosoftCommonProps=", StringComparison.Ordinal));
                    var content = await File.ReadAllTextAsync(props["-p:CustomBeforeMicrosoftCommonProps=".Length..], token);
                    Assert.That(content, Does.Contain("'$(TargetFramework)' == 'net10.0'").And.Not.Contain("net8.0"));
                    return (0, "Build succeeded.");
                },
                ct
            );
            Assert.That(result.Message, Does.Contain("zero-invasion"));
        }
        finally
        {
            File.Delete(project);
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task InjectionDoesNotDuplicateAReferencedProjectsPackage(bool outerOnly)
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var root = Directory.CreateTempSubdirectory("sharpproof-graph-");
        try
        {
            var project = Path.Combine(root.FullName, "App.csproj");
            var dependency = Path.Combine(root.FullName, "Lib.csproj");
            var props = outerOnly
                ? """<PropertyGroup Condition="'$(TargetFramework)' == ''"><TargetFrameworks>net8.0;net10.0</TargetFrameworks></PropertyGroup>"""
                : "<PropertyGroup><TargetFrameworks>net8.0;net10.0</TargetFrameworks></PropertyGroup>";
            await File.WriteAllTextAsync(
                project,
                "<Project Sdk=\"Microsoft.NET.Sdk\">"
                    + props
                    + """
                    <ItemGroup>
                      <PackageReference Include="SharpProof" Version="1.0.0" Condition="'$(TargetFramework)' == 'net8.0'" />
                      <ProjectReference Include="Lib.csproj" />
                    </ItemGroup></Project>
                    """,
                ct
            );
            await File.WriteAllTextAsync(
                dependency,
                "<Project Sdk=\"Microsoft.NET.Sdk\">"
                    + props
                    + """
                    <ItemGroup><PackageReference Include="SharpProof" Version="1.0.0" /></ItemGroup></Project>
                    """,
                ct
            );
            var result = await VerifyCommand.RunAsync(
                project,
                null,
                "net10.0",
                null,
                null,
                false,
                "1.2.3",
                async (command, directory, timeout, token, args) =>
                {
                    if (args[0] == "msbuild")
                    {
                        return await ToolProcess.RunAsync(command, directory, timeout, token, args);
                    }
                    var injection = args.Single(static arg =>
                        arg.StartsWith("-p:CustomBeforeMicrosoftCommonProps=", StringComparison.Ordinal)
                    );
                    foreach (var (path, target) in new[] { (project, "net10.0"), (dependency, "net10.0"), (project, "net8.0") })
                    {
                        var query = await ToolProcess.RunAsync(
                            command,
                            directory,
                            timeout,
                            token,
                            "msbuild",
                            path,
                            "-nologo",
                            "-p:TargetFramework=" + target,
                            injection,
                            "-getItem:PackageReference"
                        );
                        Assert.That(query.ExitCode, Is.Zero, query.Output);
                        using var json = System.Text.Json.JsonDocument.Parse(query.Output);
                        var items = json.RootElement.GetProperty("Items").GetProperty("PackageReference").EnumerateArray();
                        Assert.That(
                            items.Count(static item => item.GetProperty("Identity").GetString() == "SharpProof"),
                            Is.EqualTo(1),
                            path
                        );
                    }
                    return (0, "Build succeeded.");
                },
                ct
            );
            Assert.That(result.ExitCode, Is.Zero, result.Message);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [TestCase(false, false)]
    [TestCase(true, false)]
    [TestCase(true, true)]
    public async Task ExplicitFrameworkStillInjectsDuringSingleTargetRestore(bool central, bool pinned)
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var root = Directory.CreateTempSubdirectory("sharpproof-single-");
        try
        {
            if (central)
            {
                await File.WriteAllTextAsync(
                    Path.Combine(root.FullName, "Directory.Packages.props"),
                    "<Project><PropertyGroup><ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally></PropertyGroup>"
                        + (
                            pinned
                                ? "<PropertyGroup><CentralPackageVersionOverrideEnabled>false</CentralPackageVersionOverrideEnabled></PropertyGroup>"
                                    + "<ItemGroup><PackageVersion Include=\"SharpProof\" version=\"1.2.3\" /></ItemGroup>"
                                : ""
                        )
                        + "</Project>",
                    ct
                );
            }
            var project = Path.Combine(root.FullName, "App.csproj");
            await File.WriteAllTextAsync(
                project,
                """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
                </Project>
                """,
                ct
            );
            var result = await VerifyCommand.RunAsync(
                project,
                null,
                "net10.0",
                null,
                null,
                false,
                "1.2.3",
                async (command, directory, timeout, token, args) =>
                {
                    if (args[0] == "msbuild")
                    {
                        return await ToolProcess.RunAsync(command, directory, timeout, token, args);
                    }
                    var injection = args.Single(static arg =>
                        arg.StartsWith("-p:CustomBeforeMicrosoftCommonProps=", StringComparison.Ordinal)
                    );
                    var query = await ToolProcess.RunAsync(
                        command,
                        directory,
                        timeout,
                        token,
                        "msbuild",
                        project,
                        "-nologo",
                        injection,
                        "-getItem:PackageReference"
                    );
                    Assert.That(query.ExitCode, Is.Zero, query.Output);
                    using var json = System.Text.Json.JsonDocument.Parse(query.Output);
                    var items = json.RootElement.GetProperty("Items").GetProperty("PackageReference").EnumerateArray();
                    Assert.That(items.Count(static item => item.GetProperty("Identity").GetString() == "SharpProof"), Is.EqualTo(1));
                    var package = items.Single(static item => item.GetProperty("Identity").GetString() == "SharpProof");
                    Assert.That(package.TryGetProperty("Version", out _), Is.EqualTo(!central));
                    if (pinned)
                    {
                        Assert.That(package.TryGetProperty("VersionOverride", out _), Is.False);
                    }
                    else
                    {
                        Assert.That(package.GetProperty(central ? "VersionOverride" : "Version").GetString(), Is.EqualTo("1.2.3"));
                    }
                    return (0, "Build succeeded.");
                },
                ct
            );
            Assert.That(result.ExitCode, Is.Zero, result.Message);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Test]
    public async Task EvaluationErrorsStopBeforeBuilding()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var project = Path.GetTempFileName();
        try
        {
            foreach (var code in new[] { 0, 1 })
            {
                var result = await VerifyCommand.RunAsync(
                    project,
                    null,
                    null,
                    null,
                    null,
                    false,
                    null,
                    (_, _, _, _, args) =>
                    {
                        Assert.That(args[0], Is.EqualTo("msbuild"));
                        return Task.FromResult((code, "bad output"));
                    },
                    ct
                );
                Assert.That(result.ExitCode, Is.EqualTo(1));
            }
        }
        finally
        {
            File.Delete(project);
        }
    }

    [Test]
    public async Task ZeroInvasionModeInjectsTemporaryPropsAndCleansUp()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var root = Path.Combine(Path.GetTempPath(), "sharpproof-verify-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var projectPath = Path.Combine(root, "Legacy.csproj");
            await File.WriteAllTextAsync(
                projectPath,
                "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup></Project>",
                ct
            );

            string[]? capturedArgs = null;
            string? capturedPropsPath = null;
            string? capturedPropsContent = null;

            var result = await VerifyCommand.RunAsync(
                projectPath,
                configuration: "Release",
                framework: "net8.0",
                verifyPolicy: "Strict",
                assumptionPolicy: "Fail",
                noRestore: true,
                packageVersion: "1.2.3-test",
                async (command, _, _, token, args) =>
                {
                    Assert.That(command, Is.EqualTo("dotnet"));
                    if (args[0] == "msbuild")
                    {
                        Assert.That(args, Does.Contain("-p:Configuration=Release").And.Contain("-p:TargetFramework=net8.0"));
                        return (
                            0,
                            """{"Properties":{"TargetFrameworks":"","_SharpProofToolsDirectory":"/restored/tools"},"Items":{"PackageReference":[]}}"""
                        );
                    }
                    capturedArgs = args;
                    var injectArg = args.Single(a => a.StartsWith("-p:CustomBeforeMicrosoftCommonProps=", StringComparison.Ordinal));
                    capturedPropsPath = injectArg["-p:CustomBeforeMicrosoftCommonProps=".Length..];
                    capturedPropsContent = await File.ReadAllTextAsync(capturedPropsPath, token);
                    return (0, "Build succeeded.");
                },
                ct
            );

            using (Assert.EnterMultipleScope())
            {
                Assert.That(result.ExitCode, Is.Zero);
                Assert.That(result.Message, Does.Contain("zero-invasion").And.Contain("Build succeeded."));
                Assert.That(capturedArgs, Does.Contain("-c").And.Contain("Release").And.Contain("-f").And.Contain("net8.0"));
                Assert.That(
                    capturedArgs,
                    Does.Contain("-p:SharpProofVerifyPolicy=Strict")
                        .And.Contain("-p:SharpProofAssumptionPolicy=Fail")
                        .And.Contain("--no-restore")
                );
                Assert.That(capturedPropsContent, Does.Contain("Include=\"SharpProof\"").And.Contain("Version=\"1.2.3-test\""));
                Assert.That(File.Exists(capturedPropsPath), Is.False, "Temporary props must be cleaned up.");
            }
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Test]
    public async Task ProjectReferencedModeDoesNotInjectTemporaryPropsAndNormalizesNonZeroExit()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var root = Path.Combine(Path.GetTempPath(), "sharpproof-verify-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var projectPath = Path.Combine(root, "Referenced.csproj");
            await File.WriteAllTextAsync(
                projectPath,
                "<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup><PackageReference Include=\"SharpProof\" Version=\"1.0.0\" /></ItemGroup></Project>",
                ct
            );

            string[]? capturedArgs = null;
            var result = await VerifyCommand.RunAsync(
                projectPath,
                configuration: null,
                framework: null,
                verifyPolicy: null,
                assumptionPolicy: null,
                noRestore: false,
                packageVersion: null,
                (_, _, _, _, args) =>
                {
                    if (args[0] == "msbuild")
                    {
                        return Task.FromResult((0, """{"Items":{"PackageReference":[{"Identity":"SharpProof"}]}}"""));
                    }
                    capturedArgs = args;
                    return Task.FromResult((2, "Verification failed."));
                },
                ct
            );

            using (Assert.EnterMultipleScope())
            {
                Assert.That(result.ExitCode, Is.EqualTo(1));
                Assert.That(result.Message, Does.Contain("project-referenced").And.Contain("Verification failed."));
                Assert.That(capturedArgs, Has.None.StartsWith("-p:CustomBeforeMicrosoftCommonProps="));
            }
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Test]
    public async Task MissingProjectThrowsAndDeveloperCommandsDispatchesVerify()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var missing = Path.Combine(Path.GetTempPath(), "does-not-exist-" + Guid.NewGuid().ToString("N") + ".csproj");

        await Assert.ThatAsync(
            async () => await VerifyCommand.RunAsync(missing, null, null, null, null, false, null, ct),
            Throws.TypeOf<FileNotFoundException>()
        );

        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var exitCode = await DeveloperCommands.RunAsync(["verify", "--project", missing], stdout, stderr, ct);

        Assert.That(exitCode, Is.EqualTo(2));

        var tempDir = Path.Combine(Path.GetTempPath(), "sharpproof-verify-dispatch-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var dummyProject = Path.Combine(tempDir, "Dummy.csproj");
            await File.WriteAllTextAsync(
                dummyProject,
                "<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup><PackageReference Include=\"SharpProof\" Version=\"1.0.0\" /></ItemGroup></Project>",
                ct
            );
            var dispatchCode = await DeveloperCommands.RunAsync(["verify", "--project", dummyProject, "--no-restore"], stdout, stderr, ct);
            Assert.That(dispatchCode, Is.EqualTo(1));
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }

        Assert.That(VerifyCommand.ResolvePackageVersion(null), Is.Not.Empty);
        Assert.That(VerifyCommand.ResolvePackageVersion("2.0.0"), Is.EqualTo("2.0.0"));
        Assert.That(VerifyCommand.ResolvePackageVersion(null, "1.2.3+abc"), Is.EqualTo("1.2.3"));
        Assert.That(VerifyCommand.ResolvePackageVersion(null, "1.2.3"), Is.EqualTo("1.2.3"));
        Assert.That(VerifyCommand.ResolvePackageVersion(null, null), Is.EqualTo("1.0.0"));
    }
}
