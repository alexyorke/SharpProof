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
    private static async Task<ProcessResult> BuildOkAsync(Task<ProcessResult> resultTask)
    {
        ArgumentNullException.ThrowIfNull(resultTask);
        var result = await resultTask;
        Assert.That(result.ExitCode, Is.Zero, result.Output);
        return result;
    }

    private static Task<ProcessResult> RunDotNetAsync(string workingDirectory, ImmutableArray<string> arguments)
    {
        if (arguments.IsDefault)
        {
            throw new ArgumentNullException(nameof(arguments));
        }
        ArgumentNullException.ThrowIfNull(workingDirectory);
        return RunProcessAsync(workingDirectory, "dotnet", arguments);
    }

    private static async Task<ProcessResult> RunProcessAsync(string workingDirectory, string fileName, ImmutableArray<string> arguments)
    {
        if (arguments.IsDefault)
        {
            throw new ArgumentNullException(nameof(arguments));
        }
        ArgumentNullException.ThrowIfNull(fileName);
        ArgumentNullException.ThrowIfNull(workingDirectory);
        var startInfo = ProcessRunner.CreateStartInfo(workingDirectory, fileName, arguments);
        if (string.Equals(fileName, "dotnet", StringComparison.Ordinal))
        {
            startInfo.Environment["MSBUILDDISABLENODEREUSE"] = "1";
            startInfo.Environment["DOTNET_CLI_DO_NOT_USE_MSBUILD_SERVER"] = "1";
        }

        var result = await ProcessRunner.RunCapturedAsync(startInfo, TestContext.CurrentContext.CancellationToken);
        return new ProcessResult(result.ExitCode, result.Output + Environment.NewLine + result.Error);
    }

    private static ImmutableArray<string> GetEvaluatedItemIdentities(string output, string itemName, string? requiredMetadata = null)
    {
        ArgumentNullException.ThrowIfNull(itemName);
        ArgumentNullException.ThrowIfNull(output);
        using var document = JsonDocument.Parse(output);
        return
        [
            .. document
                .RootElement.GetProperty("Items")
                .GetProperty(itemName)
                .EnumerateArray()
                .Where(item => requiredMetadata == null || item.TryGetProperty(requiredMetadata, out _))
                .Select(static item =>
                    (
                        (item.ValueKind == System.Text.Json.JsonValueKind.Undefined)
                            ? throw new System.ArgumentException("Value must be initialized.", nameof(item))
                            : (item.GetProperty("Identity").GetString() ?? string.Empty)
                    )
                ),
        ];
    }

    private static string EscapeMsBuildImportPath(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        return SecurityElement.Escape(path)?.Replace(";", "%3B", StringComparison.Ordinal) ?? string.Empty;
    }

    private static void AssertPackagedAnalyzerItems(
        ImmutableArray<PackagedAnalyzerItem> items,
        bool includePortable,
        bool includeCollector,
        bool includeCodeFix = false
    )
    {
        if (items.IsDefault)
        {
            throw new ArgumentNullException(nameof(items));
        }
        Assert.That(
            items.Where(static item => item.Role == "CodeFix").Select(static item => item.FileName),
            includeCodeFix ? Is.EquivalentTo(ExpectedCodeFixEntryFileNames) : Is.Empty
        );
        Assert.That(items.Select(static item => item.FileName), Is.Unique);
        Assert.That(
            items.Where(static item => item.Role == "EntryPoint").Select(static item => item.FileName),
            includePortable ? Is.EquivalentTo(ExpectedAnalyzerEntryFileNames) : Is.Empty
        );
        Assert.That(
            items.Where(static item => item.Role == "Generator").Select(static item => item.FileName),
            includePortable ? Is.EquivalentTo(ExpectedGeneratorEntryFileNames) : Is.Empty
        );
        Assert.That(
            items.Where(static item => item.Role == "Dependency").Select(static item => item.FileName),
            includePortable ? Is.EquivalentTo(ExpectedAnalyzerDependencyFileNames) : Is.Empty
        );
        Assert.That(
            items.Where(static item => item.Role == "Collector").Select(static item => item.FileName),
            includeCollector ? Is.EquivalentTo(ExpectedCollectorEntryFileNames) : Is.Empty
        );
        Assert.That(
            items.Where(static item => item.Role == "CollectorDependency").Select(static item => item.FileName),
            includeCollector ? Is.EquivalentTo(ExpectedCollectorDependencyFileNames) : Is.Empty
        );
        Assert.That(
            items.Select(static item => item.Role),
            Has.All.Matches<string>(role =>
                role is "EntryPoint" or "CodeFix" or "Generator" or "Dependency" or "Collector" or "CollectorDependency"
            )
        );
    }

    private static Task WriteUtf8Async(string path, string contents)
    {
        ArgumentNullException.ThrowIfNull(contents);
        ArgumentNullException.ThrowIfNull(path);
        return File.WriteAllTextAsync(path, contents, new UTF8Encoding(false), TestContext.CurrentContext.CancellationToken);
    }
}
