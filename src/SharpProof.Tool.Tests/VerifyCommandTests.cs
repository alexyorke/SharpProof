using NUnit.Framework;
using SharpProof.Tool;

namespace SharpProof.Tool.Tests;

[TestFixture]
public sealed class VerifyCommandTests
{
    [Test]
    public async Task ZeroInvasionModeInjectsTemporaryPropsAndCleansUp()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var root = Path.Combine(Path.GetTempPath(), "sharpproof-verify-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var projectPath = Path.Combine(root, "Legacy.csproj");
            await File.WriteAllTextAsync(projectPath, "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup></Project>", ct);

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
                    capturedArgs = args;
                    var injectArg = args.Single(a => a.StartsWith("-p:CustomBeforeMicrosoftCommonProps=", StringComparison.Ordinal));
                    capturedPropsPath = injectArg["-p:CustomBeforeMicrosoftCommonProps=".Length..];
                    capturedPropsContent = await File.ReadAllTextAsync(capturedPropsPath, token);
                    return (0, "Build succeeded.");
                },
                ct);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(result.ExitCode, Is.Zero);
                Assert.That(result.Message, Does.Contain("zero-invasion").And.Contain("Build succeeded."));
                Assert.That(capturedArgs, Does.Contain("-c").And.Contain("Release").And.Contain("-f").And.Contain("net8.0"));
                Assert.That(capturedArgs, Does.Contain("-p:SharpProofVerifyPolicy=Strict").And.Contain("-p:SharpProofAssumptionPolicy=Fail").And.Contain("--no-restore"));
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
            await File.WriteAllTextAsync(projectPath, "<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup><PackageReference Include=\"SharpProof\" Version=\"1.0.0\" /></ItemGroup></Project>", ct);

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
                    capturedArgs = args;
                    return Task.FromResult((2, "Verification failed."));
                },
                ct);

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
        Assert.ThrowsAsync<FileNotFoundException>((Func<Task>)(async () =>
            await VerifyCommand.RunAsync(missing, null, null, null, null, false, null, ct)));

        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var exitCode = await DeveloperCommands.RunAsync(["verify", "--project", missing], stdout, stderr, ct);
        Assert.That(exitCode, Is.EqualTo(2));

        var tempDir = Path.Combine(Path.GetTempPath(), "sharpproof-verify-dispatch-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var dummyProject = Path.Combine(tempDir, "Dummy.csproj");
            await File.WriteAllTextAsync(dummyProject, "<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup><PackageReference Include=\"SharpProof\" Version=\"1.0.0\" /></ItemGroup></Project>", ct);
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
