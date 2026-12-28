using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using NUnit.Framework;

namespace SharpProof.Package.Test;

[TestFixture]
[Parallelizable(ParallelScope.Children)]
public sealed class CrossPlatformConsumerCompatibilityTests
{
    private static readonly TempDirectory s_packageCache = TempDirectory.CreateOwned(
        "SharpProof.CrossPlatformCompat.Test", "package-cache-", "Refusing to remove an unexpected cross-platform compatibility package cache.");

    [OneTimeTearDown]
    public void RemovePackageCache()
    {
        s_packageCache.Dispose();
    }

    [Test]
    public async Task VisualBasicConsumerReferencesAttributesAndBuildsCleanly()
    {
        var feed = await PackagedProductFeed.GetAsync();
        using var directory = new TempDirectory("sharpproof-vb-consumer-");
        var vbProject = Path.Combine(directory.FullName, "ConsumerVb.vbproj");
        await File.WriteAllTextAsync(
            vbProject,
            $$"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net8.0</TargetFramework>
                <OptionStrict>On</OptionStrict>
                <UseSharedCompilation>false</UseSharedCompilation>
              </PropertyGroup>
              <ItemGroup>
                <PackageReference Include="SharpProof" Version="{{feed.Version}}" />
              </ItemGroup>
            </Project>
            """,
            new UTF8Encoding(false));
        await File.WriteAllTextAsync(
            Path.Combine(directory.FullName, "Sample.vb"),
            """
            Imports SharpProof.Attributes

            Public Class Sample
                <EnforcePure>
                <DoesNotThrow>
                Public Function Identity(x As Long) As Long
                    Contract.Requires(x >= 0)
                    Contract.Ensures(Contract.Result(Of Long)() = x)
                    Return x
                End Function
            End Class
            """,
            new UTF8Encoding(false));
        await WriteNuGetConfigAsync(directory.FullName, feed.Source);

        var restore = await RunDotNetAsync(
            directory.FullName,
            ["restore", vbProject, "--packages", s_packageCache.FullName, "--nologo"]);
        Assert.That(restore.ExitCode, Is.Zero, restore.CombinedOutput);

        var build = await RunDotNetAsync(
            directory.FullName,
            ["build", vbProject, "--no-restore", "--nologo", "/nodeReuse:false"]);
        Assert.That(build.ExitCode, Is.Zero, build.CombinedOutput);
        Assert.That(build.CombinedOutput, Does.Not.Contain("AD0001").And.Not.Contain("BC42376"));
        Assert.That(File.Exists(Path.Combine(directory.FullName, "bin", "Debug", "net8.0", "Microsoft.CodeAnalysis.CSharp.dll")), Is.False);

        // A false postcondition must be refuted by the worker on the next
        // build, including when only the body in a .vb file has changed.
        var path = Path.Combine(directory.FullName, "Sample.vb");
        var original = await File.ReadAllTextAsync(path);
        await File.WriteAllTextAsync(path, original.Replace("Return x", "Return 0L", StringComparison.Ordinal));
        var refuted = await RunDotNetAsync(
            directory.FullName,
            ["build", vbProject, "--no-restore", "--nologo", "/nodeReuse:false"]);
        Assert.That(refuted.ExitCode, Is.Not.Zero, refuted.CombinedOutput);
        Assert.That(refuted.CombinedOutput, Does.Contain("error SP0051"), refuted.CombinedOutput);
        await File.WriteAllTextAsync(path, original);

        // A successful consumer build alone cannot show that vbc loaded
        // the portable analyzer or applied strict mode to every source file.
        await File.WriteAllTextAsync(
            Path.Combine(directory.FullName, "Unsafe.vb"),
            """
            Option Strict Off
            Public Class Unsafe
                Public Function HasText(value As String) As Boolean
                    Return value IsNot Nothing And value.Length > 0
                End Function
            End Class
            """,
            new UTF8Encoding(false));
        var rejected = await RunDotNetAsync(
            directory.FullName,
            ["build", vbProject, "--no-restore", "--nologo", "/nodeReuse:false"]);
        Assert.That(rejected.ExitCode, Is.Not.Zero, rejected.CombinedOutput);
        Assert.That(rejected.CombinedOutput, Does.Contain("error SP0067"), rejected.CombinedOutput);
    }

    [TestCase("browser-wasm")]
    [TestCase("android-arm64")]
    [TestCase("ios-arm64")]
    public async Task CrossTargetRuntimeIdentifierKeepsBuildHostNativeSolverSelection(string targetRid)
    {
        ArgumentNullException.ThrowIfNull(targetRid);
        var feed = await PackagedProductFeed.GetAsync();
        using var directory = new TempDirectory("sharpproof-cross-rid-");
        var csProject = Path.Combine(directory.FullName, "Consumer.csproj");
        await File.WriteAllTextAsync(
            csProject,
            $$"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net8.0</TargetFramework>
              </PropertyGroup>
              <ItemGroup>
                <PackageReference Include="SharpProof" Version="{{feed.Version}}" />
              </ItemGroup>
            </Project>
            """,
            new UTF8Encoding(false));
        await File.WriteAllTextAsync(
            Path.Combine(directory.FullName, "Subject.cs"),
            """
            using SharpProof.Attributes;
            public static class Subject
            {
                public static long Identity(long value)
                {
                    Contract.Ensures(Contract.Result<long>() == value);
                    return value;
                }
            }
            """,
            new UTF8Encoding(false));
        await WriteNuGetConfigAsync(directory.FullName, feed.Source);

        var restore = await RunDotNetAsync(
            directory.FullName,
            ["restore", csProject, "--packages", s_packageCache.FullName, "--nologo"]);
        Assert.That(restore.ExitCode, Is.Zero, restore.CombinedOutput);

        var evaluation = await RunDotNetAsync(
            directory.FullName,
            [
                "msbuild",
                csProject,
                "-getProperty:_SharpProofVerifierHostSupported,_SharpProofPackageNativeZ3Path",
                "-p:RuntimeIdentifier=" + targetRid,
                "--nologo",
                "/nodeReuse:false"
            ]);
        Assert.That(evaluation.ExitCode, Is.Zero, evaluation.CombinedOutput);

        using var document = JsonDocument.Parse(evaluation.Output);
        var properties = document.RootElement.GetProperty("Properties");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(properties.GetProperty("_SharpProofVerifierHostSupported").GetString(), Is.EqualTo("true"));
            var nativePath = properties.GetProperty("_SharpProofPackageNativeZ3Path").GetString();
            Assert.That(nativePath, Does.Contain("tools/native/linux-x64/libz3.so"));
            Assert.That(nativePath, Does.Not.Contain(targetRid));
        }
    }

    private static Task WriteNuGetConfigAsync(string root, string feedDirectory)
    {
        return File.WriteAllTextAsync(
            Path.Combine(root, "NuGet.Config"),
            $$"""
            <?xml version="1.0" encoding="utf-8"?>
            <configuration>
              <packageSources>
                <clear />
                <add key="local" value="{{feedDirectory}}" />
              </packageSources>
            </configuration>
            """,
            new UTF8Encoding(false));
    }

    private static Task<ProcessRunnerResult> RunDotNetAsync(string root, ImmutableArray<string> arguments)
    {
        var effectiveArguments = arguments;
        if (!arguments.IsDefaultOrEmpty &&
            arguments[0] is "build" or "msbuild" or "restore" or "pack" or "publish" &&
            !arguments.Any(static argument =>
                argument.StartsWith("/m", StringComparison.OrdinalIgnoreCase) ||
                argument.StartsWith("-m", StringComparison.OrdinalIgnoreCase) ||
                argument.StartsWith("/maxcpucount", StringComparison.OrdinalIgnoreCase) ||
                argument.StartsWith("-maxcpucount", StringComparison.OrdinalIgnoreCase)))
        {
            effectiveArguments = arguments.Add("/m:1");
        }
        var startInfo = ProcessRunner.CreateStartInfo(root, "dotnet", effectiveArguments);
        return ProcessRunner.RunCapturedAsync(startInfo, TestContext.CurrentContext.CancellationToken);
    }
}
