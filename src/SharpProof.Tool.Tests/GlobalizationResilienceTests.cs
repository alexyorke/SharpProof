using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Text.Json;
using NUnit.Framework;
using SharpProof.Tool;

namespace SharpProof.Tool.Test;

[TestFixture]
public sealed class GlobalizationResilienceTests
{
    private static readonly ImmutableArray<string> TestedCultures = [string.Empty, "tr-TR", "de-DE", "ar-SA", "th-TH"];

    [Test]
    public async Task ToolCommandsWorkInvariantlyAcrossCulturesAndUnicodeProjectPaths()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var baseline = await RunUnderCultureAsync(CultureInfo.InvariantCulture, CultureInfo.InvariantCulture, () =>
            RunToolSuiteWithUnicodePathAsync(ct)
        );

        Assert.That(baseline.DoctorExitCode, Is.Zero);
        Assert.That(baseline.InitExitCode, Is.Zero);
        Assert.That(baseline.VerifyExitCode, Is.Zero);

        using var baselineJson = JsonDocument.Parse(baseline.DoctorOutput);
        var baselineCommand = baselineJson.RootElement.GetProperty("command").GetString();
        var baselineStatus = baselineJson.RootElement.GetProperty("status").GetString();
        var baselineSchemaVersion = baselineJson.RootElement.GetProperty("schemaVersion").GetInt32();

        foreach (var cultureName in TestedCultures.Skip(1))
        {
            var culture = TryGetCulture(cultureName);
            if (culture is null)
            {
                continue;
            }

            // Varying CurrentCulture with invariant UI culture must produce byte-for-byte identical output.
            var formattingActual = await RunUnderCultureAsync(culture, CultureInfo.InvariantCulture, () =>
                RunToolSuiteWithUnicodePathAsync(ct)
            );

            Assert.That(
                formattingActual.DoctorExitCode,
                Is.EqualTo(baseline.DoctorExitCode),
                $"doctor exit code differed under CurrentCulture '{cultureName}'."
            );
            Assert.That(
                formattingActual.DoctorOutput,
                Is.EqualTo(baseline.DoctorOutput),
                $"doctor output differed under CurrentCulture '{cultureName}'."
            );
            Assert.That(
                formattingActual.InitExitCode,
                Is.EqualTo(baseline.InitExitCode),
                $"init exit code differed under CurrentCulture '{cultureName}'."
            );
            Assert.That(
                formattingActual.VerifyExitCode,
                Is.EqualTo(baseline.VerifyExitCode),
                $"verify exit code differed under CurrentCulture '{cultureName}'."
            );

            // Varying both CurrentCulture and CurrentUICulture may localize human-readable prose
            // (e.g., Turkish 'tr' or German 'de' resources) while keeping machine-readable fields invariant.
            var localizedActual = await RunUnderCultureAsync(culture, culture, () => RunToolSuiteWithUnicodePathAsync(ct));

            Assert.That(
                localizedActual.DoctorExitCode,
                Is.EqualTo(baseline.DoctorExitCode),
                $"doctor exit code differed under localized UI culture '{cultureName}'."
            );
            Assert.That(
                localizedActual.InitExitCode,
                Is.EqualTo(baseline.InitExitCode),
                $"init exit code differed under localized UI culture '{cultureName}'."
            );
            Assert.That(
                localizedActual.VerifyExitCode,
                Is.EqualTo(baseline.VerifyExitCode),
                $"verify exit code differed under localized UI culture '{cultureName}'."
            );

            using var localizedJson = JsonDocument.Parse(localizedActual.DoctorOutput);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(
                    localizedJson.RootElement.GetProperty("command").GetString(),
                    Is.EqualTo(baselineCommand),
                    $"doctor JSON 'command' differed under localized UI culture '{cultureName}'."
                );
                Assert.That(
                    localizedJson.RootElement.GetProperty("status").GetString(),
                    Is.EqualTo(baselineStatus),
                    $"doctor JSON 'status' differed under localized UI culture '{cultureName}'."
                );
                Assert.That(
                    localizedJson.RootElement.GetProperty("exitCode").GetInt32(),
                    Is.Zero,
                    $"doctor JSON 'exitCode' differed under localized UI culture '{cultureName}'."
                );
                Assert.That(
                    localizedJson.RootElement.GetProperty("schemaVersion").GetInt32(),
                    Is.EqualTo(baselineSchemaVersion),
                    $"doctor JSON 'schemaVersion' differed under localized UI culture '{cultureName}'."
                );
                Assert.That(
                    localizedJson.RootElement.GetProperty("scope").GetString(),
                    Is.Not.Null.And.Not.Empty,
                    $"doctor JSON 'scope' was empty under localized UI culture '{cultureName}'."
                );
            }
        }
    }

    [Test]
    public async Task ToolChildProcessExecutesCleanlyUnderInvariantGlobalizationMode()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var root = Path.Combine(
            Path.GetTempPath(),
            "sharpproof-tool-invariant-" + Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture)
        );
        var unicodeDir = Path.Combine(root, "Jörg 山田", "my project");
        Directory.CreateDirectory(unicodeDir);
        try
        {
            var projectPath = Path.Combine(unicodeDir, "Consumer.csproj");
            await File.WriteAllTextAsync(
                    projectPath,
                    "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>",
                    ct
                )
                .ConfigureAwait(false);

            var toolAssembly = ResolveRunnableToolAssembly();
            Assert.That(File.Exists(toolAssembly), Is.True, $"Missing runnable tool assembly: {toolAssembly}");
            var dotnetHost = Environment.ProcessPath ?? throw new InvalidOperationException("Current dotnet host path unavailable.");

            var helpRun = await RunToolChildProcessAsync(dotnetHost, toolAssembly, unicodeDir, ["--help"], ct).ConfigureAwait(false);
            var initRun = await RunToolChildProcessAsync(
                    dotnetHost,
                    toolAssembly,
                    unicodeDir,
                    ["init", "--project", projectPath, "--verification", "portable", "--format", "json"],
                    ct
                )
                .ConfigureAwait(false);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(helpRun.ExitCode, Is.Zero, helpRun.CombinedOutput);
                Assert.That(helpRun.CombinedOutput, Does.Contain("SharpProof"));
                Assert.That(initRun.ExitCode, Is.Zero, initRun.CombinedOutput);
                using var json = JsonDocument.Parse(initRun.StdOut);
                Assert.That(json.RootElement.GetProperty("command").GetString(), Is.EqualTo("init"));
                Assert.That(json.RootElement.GetProperty("exitCode").GetInt32(), Is.Zero);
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

    private static async Task<ToolSnapshot> RunToolSuiteWithUnicodePathAsync(CancellationToken cancellationToken)
    {
        var root = Path.Combine(Path.GetTempPath(), "sharpproof-tool-i18n-" + Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture));
        var unicodeDir = Path.Combine(root, "Jörg 山田", "my project");
        Directory.CreateDirectory(unicodeDir);
        try
        {
            var projectPath = Path.Combine(unicodeDir, "Consumer.csproj");
            await File.WriteAllTextAsync(
                    projectPath,
                    "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>",
                    cancellationToken
                )
                .ConfigureAwait(false);

            using var doctorOut = new StringWriter(CultureInfo.InvariantCulture);
            using var doctorErr = new StringWriter(CultureInfo.InvariantCulture);
            var doctorExit = await ToolApplication
                .RunAsync(["doctor", "--format", "json"], doctorOut, doctorErr, static _ => Task.FromResult("10.0.405"), cancellationToken)
                .ConfigureAwait(false);

            using var initOut = new StringWriter(CultureInfo.InvariantCulture);
            using var initErr = new StringWriter(CultureInfo.InvariantCulture);
            var initExit = await ToolApplication
                .RunAsync(
                    ["init", "--project", projectPath, "--verification", "portable", "--apply", "--format", "json"],
                    initOut,
                    initErr,
                    static _ => Task.FromResult("10.0.405"),
                    cancellationToken
                )
                .ConfigureAwait(false);

            var verify = await VerifyCommand
                .RunAsync(
                    projectPath,
                    configuration: "Release",
                    framework: "net10.0",
                    verifyPolicy: "require-proven",
                    assumptionPolicy: "error",
                    noRestore: true,
                    packageVersion: "1.0.0-test",
                    (command, workingDirectory, _, _, args) =>
                    {
                        Assert.That(command, Is.EqualTo("dotnet"));
                        Assert.That(workingDirectory, Is.EqualTo(unicodeDir));
                        Assert.That(args, Does.Contain(projectPath));
                        if (args.Length > 0 && string.Equals(args[0], "msbuild", StringComparison.Ordinal))
                        {
                            // --no-restore requires the verifier targets to have been imported.
                            Assert.That(args, Has.Some.Contains("_SharpProofToolsDirectory"));
                            return Task.FromResult(
                                (
                                    0,
                                    """{"Properties":{"TargetFrameworks":"","SharpProofVerify":"true","_SharpProofToolsDirectory":"/restored/tools"},"Items":{"PackageReference":[{"Identity":"SharpProof"}]}}"""
                                )
                            );
                        }

                        return Task.FromResult((0, "Verified OK"));
                    },
                    cancellationToken
                )
                .ConfigureAwait(false);

            return new ToolSnapshot(doctorExit, doctorOut.ToString(), initExit, verify.ExitCode);
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    private static async Task<(int ExitCode, string StdOut, string CombinedOutput)> RunToolChildProcessAsync(
        string dotnetHost,
        string toolAssembly,
        string workingDirectory,
        ImmutableArray<string> args,
        CancellationToken cancellationToken
    )
    {
        var startInfo = new ProcessStartInfo(dotnetHost)
        {
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        startInfo.ArgumentList.Add("--roll-forward");
        startInfo.ArgumentList.Add("Major");
        startInfo.ArgumentList.Add(toolAssembly);
        foreach (var arg in args)
        {
            startInfo.ArgumentList.Add(arg);
        }
        startInfo.Environment["DOTNET_SYSTEM_GLOBALIZATION_INVARIANT"] = "1";

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Failed to start SharpProof.Tool child process.");
        var stdoutTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);
        await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        var stdout = await stdoutTask.ConfigureAwait(false);
        var stderr = await stderrTask.ConfigureAwait(false);
        return (process.ExitCode, stdout, stdout + stderr);
    }

    private static CultureInfo? TryGetCulture(string name)
    {
        try
        {
            return CultureInfo.GetCultureInfo(name);
        }
        catch (CultureNotFoundException)
        {
            return null;
        }
    }

    private static async Task<T> RunUnderCultureAsync<T>(CultureInfo currentCulture, CultureInfo currentUiCulture, Func<Task<T>> action)
    {
        var previousCulture = CultureInfo.CurrentCulture;
        var previousUiCulture = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentCulture = currentCulture;
            CultureInfo.CurrentUICulture = currentUiCulture;
            return await action().ConfigureAwait(false);
        }
        finally
        {
            CultureInfo.CurrentCulture = previousCulture;
            CultureInfo.CurrentUICulture = previousUiCulture;
        }
    }

    private static string ResolveRunnableToolAssembly()
    {
        var configuration = typeof(ToolApplication).Assembly.GetCustomAttribute<AssemblyConfigurationAttribute>()?.Configuration
            ?? "Release";
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (
            directory is not null
            && (
                !File.Exists(Path.Combine(directory.FullName, "SharpProof.slnx"))
                || !File.Exists(Path.Combine(directory.FullName, "global.json"))
            )
        )
        {
            directory = directory.Parent;
        }

        if (directory is null)
        {
            throw new DirectoryNotFoundException("Could not locate the SharpProof repository root.");
        }

        return Path.Combine(directory.FullName, "src", "SharpProof.Tool", "bin", configuration, "net8.0", "SharpProof.Tool.dll");
    }

    private sealed record ToolSnapshot(int DoctorExitCode, string DoctorOutput, int InitExitCode, int VerifyExitCode);
}
