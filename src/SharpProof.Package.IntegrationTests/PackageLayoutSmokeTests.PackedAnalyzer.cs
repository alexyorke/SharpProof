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
    [Test]
    public async Task PackedAnalyzerReportsContractCorrectnessRegressions()
    {
        var feed = await PackagedProductFeed.GetAsync();
        using var workspace = PackageWorkspace.Create();
        workspace.WriteAnalyzerConsumer(
            feed.Version,
            PackagedProductFeed.MainPackageId,
            """
            using SharpProof.Attributes;

            public static class Subject {
                public sealed class Positive {
                    public Positive(int value) {
                        Contract.Requires(value > 0);
                    }
                }

                public static Positive RefutedConstructor() =>
                    new Positive(-1);
            }
            """,
            "all",
[
            "SP0027"
]);
        var restore = await BuildOkAsync(RestoreConsumerAsync(workspace, feed));

        var validBuild = await BuildOkAsync(BuildAnalyzerConsumerAsync(workspace));
        Assert.That(validBuild.Output, Does.Contain("SP0027"));

        workspace.WriteSource(
            """
            using System;
            using System.Threading.Tasks;
            using SharpProof.Attributes;

            public interface Subject {
                [AllowedCapabilities((SharpProofCapability)(1 << 30))]
                [AllowedExceptions(typeof(string))]
                [AllowedExceptions(typeof(int))]
                [return: Positive]
                Task Unsupported(
                    [Positive] string text,
                    [NonNull] int count,
                    [InRange(5, 1)] int range);
            }

            public static class PlacementSubject {
                public static void InvalidPlacements(bool condition) {
                    if (condition) {
                        Contract.Requires(condition);
                    }
                    _ = condition;
                    Contract.Ensures(condition);
                    {
                        Contract.Assume(condition);
                    }
                }
            }
            """);
        var invalidBuild = await BuildAnalyzerConsumerAsync(workspace);
        Assert.That(invalidBuild.ExitCode, Is.Not.Zero, invalidBuild.Output);
        Assert.That(
            CountDiagnosticLines(invalidBuild.Output, "SP0024"),
            Is.GreaterThanOrEqualTo(10),
            invalidBuild.Output);
        Assert.That(
            invalidBuild.Output,
            Does.Contain("AllowedCapabilities")
                .And.Contain("AllowedExceptions")
                .And.Contain("[Positive]")
                .And.Contain("[NonNull]")
                .And.Contain("[InRange]")
                .And.Contain("invalid argument 'Task'")
                .And.Contain("expected an unconditional prologue statement")
                .And.Contain(
                    "expected the clause before every non-contract statement")
                .And.Contain("expected a direct prologue statement"));
    }

    [Test]
    public async Task PackedAnalyzerDoesNotHideIntrinsicLengthReads()
    {
        var feed = await PackagedProductFeed.GetAsync();
        using var workspace = PackageWorkspace.Create();
        workspace.WriteAnalyzerConsumer(
            feed.Version,
            PackagedProductFeed.MainPackageId,
            """
            using SharpProof.Attributes;

            public static class Subject {
                [EffectContract(SharpProofEffect.None, Complete = true)]
                public static int ReadString([NonNull] string value) =>
                    value.Length;

                [EffectContract(SharpProofEffect.None, Complete = true)]
                public static int ReadArray([NonNull] int[] value) =>
                    value.Length;
            }
            """,
            "effects",
[
            "SP0052"
]);
        var restore = await BuildOkAsync(RestoreConsumerAsync(workspace, feed));

        var build = await BuildAnalyzerConsumerAsync(workspace);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(build.ExitCode, Is.Zero, build.Output);
            Assert.That(build.Output, Does.Contain("SP0052").And.Not.Contain("SP0047"));
            Assert.That(
                build.Output,
                Does.Contain("'ReadString'")
                    .And.Contain("'ReadArray'")
                    .And.Contain(
                        "may have undeclared effects"));
        }
    }

    [Test]
    public async Task PackedConsumerProbeCapturesFinalCompilerInputs()
    {
        var feed = await PackagedProductFeed.GetAsync();
        using var workspace = PackageWorkspace.Create();
        workspace.WriteCompilerProbeConsumer(
            feed.Version);
        var restore = await BuildOkAsync(RestoreConsumerAsync(workspace, feed));

        var withoutPath = await BuildOkAsync(
            RebuildCompilerProbeConsumerAsync(workspace, []));
        Assert.That(File.Exists(workspace.ProbeOutputPath), Is.False);
        var profileOff = await BuildOkAsync(RebuildCompilerProbeConsumerAsync(
            workspace,
[
            ("SharpProofProfile", "off"),
            (
                CompilerProbeContract.OutputPathPropertyName,
                workspace.ProbeOutputPath)
]));
        Assert.That(File.Exists(workspace.ProbeOutputPath), Is.False);

        var first = await BuildOkAsync(RebuildProbeAsync(
            workspace,
            "first-global",
            "first-metadata"));
        Assert.That(
            File.Exists(workspace.ProbeOutputPath),
            Is.True,
            first.Output);
        var firstBytes =
            (await File.ReadAllBytesAsync(workspace.ProbeOutputPath)).ToImmutableArray();
        VerifyProbeSnapshot(
            firstBytes,
            "first-input",
            "first-global",
            "first-metadata");
        var noOp = await BuildOkAsync(RebuildProbeAsync(
            workspace,
            "first-global",
            "first-metadata"));
        Assert.That(
            (await File.ReadAllBytesAsync(workspace.ProbeOutputPath)).ToImmutableArray(),
            Is.EqualTo(firstBytes));

        workspace.WriteProbeInput("second-input");
        var changedInput = await BuildOkAsync(RebuildProbeAsync(
            workspace,
            "first-global",
            "first-metadata"));
        var inputBytes =
            (await File.ReadAllBytesAsync(workspace.ProbeOutputPath)).ToImmutableArray();
        VerifyProbeSnapshot(
            inputBytes,
            "second-input",
            "first-global",
            "first-metadata");
        Assert.That(
            inputBytes,
            Is.Not.EqualTo(firstBytes));

        var changedConfiguration = await BuildOkAsync(RebuildProbeAsync(
            workspace,
            "second-global",
            "second-metadata"));
        var configuredBytes =
            (await File.ReadAllBytesAsync(workspace.ProbeOutputPath)).ToImmutableArray();
        VerifyProbeSnapshot(
            configuredBytes,
            "second-input",
            "second-global",
            "second-metadata");
        Assert.That(
            configuredBytes,
            Is.Not.EqualTo(inputBytes));
    }

    private static Task<ProcessResult> RestoreConsumerAsync(
        PackageWorkspace workspace,
        PackagedProductFeed feed,
        bool includeNetStandardFrameworkPackages = false,
        bool includeNet472ReferenceAssemblies = false)
    {
        System.ArgumentNullException.ThrowIfNull(feed);
        System.ArgumentNullException.ThrowIfNull(workspace);
        var offlineFrameworkSource = includeNetStandardFrameworkPackages ||
            includeNet472ReferenceAssemblies
                ? workspace.PrepareFrameworkSource(
                    includeNetStandardFrameworkPackages,
                    includeNet472ReferenceAssemblies)
                : null;
        var nugetConfig = IsolatedPackageFeedConfiguration.Write(
            workspace.ConsumerDirectory,
            feed.Source,
            offlineFrameworkSource);
        var arguments = ImmutableArray.CreateBuilder<string>();
        arguments.AddRange(ImmutableArray.Create<string>(
            "restore",
            workspace.ConsumerProject,
            "--nologo",
            "/nodeReuse:false",
            "--configfile",
            nugetConfig,
            "-p:NuGetAudit=false"));
        arguments.Add("--packages");
        arguments.Add(workspace.PackageCache);
        return RunDotNetAsync(
            workspace.ConsumerDirectory,
            arguments.ToImmutable());
    }

    private static Task<ProcessResult> BuildAnalyzerConsumerAsync(
        PackageWorkspace workspace,
        bool runAnalyzers = true)
    {
        System.ArgumentNullException.ThrowIfNull(workspace);
        var arguments = ImmutableArray.CreateBuilder<string>();
        arguments.AddRange(ImmutableArray.Create<string>(
            "build",
            workspace.ConsumerProject,
            "-c",
            "Release",
            "--no-restore",
            "--nologo",
            "/nodeReuse:false"));
        if (!runAnalyzers)
        {
            arguments.Add("-p:RunAnalyzersDuringBuild=false");
        }
        return RunDotNetAsync(
            workspace.ConsumerDirectory,
            arguments.ToImmutable());
    }

    private static async Task AssertSourceConsumerAnalyzerItemsAsync(
        PackageWorkspace workspace,
        bool includePortable,
        bool includeCollector,
        ImmutableArray<(string Name, string Value)> properties)
    {
        if (properties.IsDefault)
        { throw new ArgumentNullException(nameof(properties)); }
        System.ArgumentNullException.ThrowIfNull(workspace);
        workspace.WriteSourceConsumerEvaluationProject(properties);
        var evaluation = await RunDotNetAsync(
            workspace.ConsumerDirectory,
[
            "msbuild",
            workspace.ConsumerProject,
            "-getItem:Analyzer;ProjectReference",
            "--nologo"
]);
        Assert.That(evaluation.ExitCode, Is.Zero, evaluation.Output);
        var items = GetSourceConsumerAnalyzerItems(evaluation.Output);

        Assert.That(
            items.EntryFileNames,
            Is.EquivalentTo(
                (includePortable
                    ? ExpectedAnalyzerEntryFileNames.Concat(
                        ExpectedGeneratorEntryFileNames)
                    : [])
                .Concat(
                    includeCollector
                        ? ExpectedCollectorEntryFileNames
                        : [])));
        Assert.That(
            items.DependencyFileNames,
            Is.EquivalentTo(
                (includePortable
                    ? ExpectedAnalyzerDependencyFileNames
                    : [])
                .Concat(
                    includeCollector
                        ? ExpectedCollectorDependencyFileNames
                        : [])));
        Assert.That(
            items.EntryFileNames.Concat(items.DependencyFileNames),
            Is.Unique);
    }

    private static Task<ProcessResult> RebuildCompilerProbeConsumerAsync(
        PackageWorkspace workspace,
        ImmutableArray<(string Name, string Value)> properties)
    {
        if (properties.IsDefault)
        { throw new ArgumentNullException(nameof(properties)); }
        System.ArgumentNullException.ThrowIfNull(workspace);
        var arguments = ImmutableArray.CreateBuilder<string>();
        arguments.AddRange(ImmutableArray.Create<string>(
            "build",
            workspace.ConsumerProject,
            "-t:Rebuild",
            "-c",
            "Release",
            "--no-restore",
            "--nologo",
            "/nodeReuse:false"));
        arguments.AddRange(properties.Select(static property =>
            "-p:" + property.Name + "=" + property.Value));
        return RunDotNetAsync(
            workspace.ConsumerDirectory,
            arguments.ToImmutable());
    }

    private static Task<ProcessResult> RebuildProbeAsync(
        PackageWorkspace workspace,
        string globalValue,
        string metadataValue)
    {
        System.ArgumentNullException.ThrowIfNull(globalValue);
        System.ArgumentNullException.ThrowIfNull(metadataValue);
        System.ArgumentNullException.ThrowIfNull(workspace);
        return RebuildCompilerProbeConsumerAsync(
            workspace,
[
            ("SharpProofProfile", "advisory"),
            (
                CompilerProbeContract.OutputPathPropertyName,
                workspace.ProbeOutputPath),
            (
                CompilerProbeContract.GlobalValuePropertyName,
                globalValue),
            ("SharpProofProbeAdditionalMetadata", metadataValue)
]);
    }

    private static void VerifyProbeSnapshot(
        ImmutableArray<byte> snapshot,
        string input,
        string globalValue,
        string metadataValue)
    {
        if (snapshot.IsDefault)
        { throw new ArgumentNullException(nameof(snapshot)); }
        System.ArgumentNullException.ThrowIfNull(globalValue);
        System.ArgumentNullException.ThrowIfNull(input);
        System.ArgumentNullException.ThrowIfNull(metadataValue);
        using var document = JsonDocument.Parse(snapshot.AsMemory());
        var root = document.RootElement;
        Assert.That(
            root.EnumerateObject().Select(static property => ((property.Value.ValueKind == System.Text.Json.JsonValueKind.Undefined) ? throw new System.ArgumentException("Value must be initialized.", nameof(property)) : (property.Name))),
            Is.EqualTo([
                "schema",
                "schemaVersion",
                "assembly",
                "options",
                "consumedOptions",
                "syntaxTrees",
                "portableReferences",
                "additionalFiles"
            ]));
        JsonAssert.Equal(root, "schema", CompilerProbeContract.SchemaName);
        JsonAssert.Equal(root, "schemaVersion", CompilerProbeContract.SchemaVersion);
        JsonAssert.Equal(root, "assembly.name", "Consumer");

        var syntaxTrees = root.GetProperty("syntaxTrees")
            .EnumerateArray()
            .ToImmutableArray();
        Assert.That(
            syntaxTrees,
            Has.Some.Matches<JsonElement>(tree =>
                tree.GetProperty("path").GetString()?
                    .EndsWith("/Subject.cs", StringComparison.Ordinal) ==
                true));
        Assert.That(
            syntaxTrees,
            Has.Some.Matches<JsonElement>(tree =>
                tree.GetProperty("path").GetString()?
                    .EndsWith(
                        "/" + CompilerProbeContract.GlobalUsingsHintName,
                        StringComparison.Ordinal) ==
                true));
        Assert.That(
            syntaxTrees,
            Has.Some.Matches<JsonElement>(tree =>
                tree.GetProperty("path").GetString()?
                    .EndsWith(
                        "/" + CompilerProbeContract.ContractHintName,
                        StringComparison.Ordinal) ==
                true));
        var subjectTree = syntaxTrees.Single(tree =>
            tree.GetProperty("path").GetString()?
                .EndsWith("/Subject.cs", StringComparison.Ordinal) ==
            true);
        Assert.That(
            subjectTree.GetProperty("declaredSymbols")
                .EnumerateArray()
                .Select(static symbol => ((symbol.ValueKind == System.Text.Json.JsonValueKind.Undefined) ? throw new System.ArgumentException("Value must be initialized.", nameof(symbol)) : (symbol.GetString()))),
            Does.Contain("HandwrittenProbe.AliasAssemblyName()")
                .And.Contain("HandwrittenProbe.GeneratedIdentity(int)"));
        var contractTree = syntaxTrees.Single(tree =>
            tree.GetProperty("path").GetString()?
                .EndsWith(
                    "/" + CompilerProbeContract.ContractHintName,
                    StringComparison.Ordinal) ==
            true);
        Assert.That(
            contractTree.GetProperty("declaredSymbols")
                .EnumerateArray()
                .Select(static symbol => ((symbol.ValueKind == System.Text.Json.JsonValueKind.Undefined) ? throw new System.ArgumentException("Value must be initialized.", nameof(symbol)) : (symbol.GetString()))),
            Does.Contain(
                    CompilerProbeContract.GeneratedTypeMetadataName)
                .And.Contain(
                    CompilerProbeContract.GeneratedTypeMetadataName +
                    "." + CompilerProbeContract.GeneratedMethodName +
                    "(int)"));
        var parseOptions = subjectTree.GetProperty("parseOptions");
        JsonAssert.Equal(parseOptions, "languageVersion", "CSharp13");
        JsonAssert.Equal(parseOptions, "specifiedLanguageVersion", "CSharp13");
        var options = root.GetProperty("options");
        JsonAssert.Equal(options, "nullableContextOptions", "Annotations");
        JsonAssert.Equal(options, "optimizationLevel", "Debug");
        JsonAssert.Equal(options, "platform", "X64");
        Assert.That(options.GetProperty("allowUnsafe").GetBoolean(), Is.True);
        Assert.That(options.GetProperty("checkOverflow").GetBoolean(), Is.True);
        Assert.That(options.GetProperty("deterministic").GetBoolean(), Is.True);
        Assert.That(
            options.GetProperty("languageVersions")
                .EnumerateArray()
                .Select(static value => ((value.ValueKind == System.Text.Json.JsonValueKind.Undefined) ? throw new System.ArgumentException("Value must be initialized.", nameof(value)) : (value.GetString()))),
            Does.Contain("CSharp13"));
        Assert.That(
            options.GetProperty("preprocessorSymbols")
                .EnumerateArray()
                .Select(static symbol => ((symbol.ValueKind == System.Text.Json.JsonValueKind.Undefined) ? throw new System.ArgumentException("Value must be initialized.", nameof(symbol)) : (symbol.GetString()))),
            Does.Contain("PROBE_SYMBOL")
                .And.Contain("SHARPPROOF_PROBE_GENERATED"));

        var consumedOptions = root.GetProperty("consumedOptions")
            .EnumerateArray()
            .ToImmutableArray();
        var globalOption = consumedOptions.Single(option =>
            option.GetProperty("key").GetString() ==
                CompilerProbeContract.GlobalValueOptionKey &&
            string.IsNullOrEmpty(
                option.GetProperty("path").GetString()));
        JsonAssert.Equal(globalOption, "value", globalValue);
        var outputOption = consumedOptions.Single(option =>
            option.GetProperty("key").GetString() ==
                CompilerProbeContract.OutputPathOptionKey);
        Assert.That(
            outputOption.GetProperty("value").GetString(),
            Is.Not.Null.And.Not.Empty);
        var metadataOption = consumedOptions.Single(option =>
            option.GetProperty("key").GetString() ==
                CompilerProbeContract.AdditionalFileMetadataOptionKey &&
            option.GetProperty("path").GetString()?
                .EndsWith(
                    "/" + CompilerProbeContract.AdditionalFileName,
                    StringComparison.Ordinal) ==
            true);
        JsonAssert.Equal(metadataOption, "value", metadataValue);

        var additionalFile = root.GetProperty("additionalFiles")
            .EnumerateArray()
            .Single(file =>
                file.GetProperty("path").GetString()?
                    .EndsWith(
                        "/" + CompilerProbeContract.AdditionalFileName,
                        StringComparison.Ordinal) ==
                true);
        JsonAssert.Equal(additionalFile, "metadataValue", metadataValue);
        Assert.That(
            additionalFile.GetProperty("textSha256").GetString(),
            Is.EqualTo(TextChecksum(input + "\n")).IgnoreCase);

        var aliasReference = root.GetProperty("portableReferences")
            .EnumerateArray()
            .Single(reference =>
                reference.GetProperty("aliases")
                    .EnumerateArray()
                    .Any(alias =>
                        alias.GetString() == "probealias"));
        Assert.That(
            aliasReference.GetProperty("assemblyOrModuleIdentity")
                .GetString(),
            Does.Contain("NUnit.Framework").IgnoreCase);
    }

    private static string TextChecksum(string value)
    {
        System.ArgumentNullException.ThrowIfNull(value);
        return Convert.ToHexString(
            SHA256.HashData(
                System.Text.Encoding.UTF8.GetBytes(value)));
    }

    private static int CountDiagnosticLines(string output, string id)
    {
        System.ArgumentNullException.ThrowIfNull(id);
        System.ArgumentNullException.ThrowIfNull(output);
        return output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Count(line => line.Contains(
                ": error " + id + ":",
                StringComparison.Ordinal));
    }
}
