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

[TestFixture]
[Parallelizable(ParallelScope.Children)]
public sealed partial class PackageLayoutSmokeTests
{
    private static readonly string s_sharedCompilationServerId =
        SharedCompilerServer.Register(
            "sharpproof-package-layout-" +
            typeof(PackageLayoutSmokeTests).Assembly.ManifestModule
                .ModuleVersionId.ToString("N") + "-" +
            Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture));

    private static readonly string[] s_nativeResourceMetricNames = ["LoopBodyEntries", "ArrayAllocations", "AllocatedElements"];

    internal static void DisposeSharedPackageCache()
    {
        PackageWorkspace.DisposeSharedPackageCache();
    }

    private static readonly ImmutableArray<byte> PngSignature = [137, 80, 78, 71, 13, 10, 26, 10];

    private static readonly Guid SourceLinkKind = new(
        "CC110556-A091-4D38-9FEC-25AB9A351A6A");

    private static readonly ImmutableArray<string> ExpectedAnalyzerEntryFileNames = [
        "SharpProof.Analyzer.dll"
    ];

    private static readonly ImmutableArray<string> ExpectedCodeFixEntryFileNames = [
        "SharpProof.CodeFixes.dll"
    ];

    private static readonly ImmutableArray<string> ExpectedGeneratorEntryFileNames = [];

    private static readonly ImmutableArray<string> ExpectedAnalyzerDependencyFileNames = [
        "SharpProof.Compiler.Semantics.dll",
        "SharpProof.Dataflow.dll",
        "SharpProof.Frontend.dll",
        "SharpProof.Ir.dll",
        "SharpProof.Specs.dll",
        "System.Buffers.dll",
        "System.Collections.Immutable.dll",
        "System.Memory.dll",
        "System.Numerics.Vectors.dll",
        "System.Reflection.Metadata.dll",
        "System.Runtime.CompilerServices.Unsafe.dll",
        "System.Text.Encoding.CodePages.dll",
        "System.Threading.Tasks.Extensions.dll"
    ];

    private static readonly ImmutableArray<string>
        ExpectedAllocationReplayWitnessKinds = AllocationWitnessKinds.Managed;

    private static readonly ImmutableArray<string> ExpectedCollectorEntryFileNames = [
        "SharpProof.CompilerCollector.dll"
    ];

    private static readonly ImmutableArray<string> ExpectedSourceAnalyzerProjectFileNames = [
        "SharpProof.Attributes.csproj",
        "SharpProof.Analyzer.csproj",
        "SharpProof.CompilerCollector.csproj"
    ];

    private static readonly ImmutableArray<string> ExpectedCollectorDependencyFileNames = [
        "Microsoft.Bcl.AsyncInterfaces.dll",
        "SharpProof.CompilerArtifact.dll",
        "SharpProof.Worker.Protocol.dll",
        "System.IO.Pipelines.dll",
        "System.Text.Encodings.Web.dll",
        "System.Text.Json.dll"
    ];

    private static readonly ImmutableArray<string> ExpectedLocalizedCultures = [
        "cs",
        "de",
        "es",
        "fr",
        "it",
        "ja",
        "ko",
        "pl",
        "pt-BR",
        "ru",
        "tr",
        "zh-Hans",
        "zh-Hant"
    ];

    private static readonly ImmutableArray<string> ExpectedConditionalAnalyzerEntries = [
        "tools/analyzers/dotnet/cs/SharpProof.Analyzer.dll",
        .. ExpectedLocalizedCultures.Select(static culture => "tools/analyzers/dotnet/cs/" + culture + "/SharpProof.Analyzer.resources.dll"),
        "tools/analyzers/dotnet/cs/SharpProof.CodeFixes.dll",
        .. ExpectedLocalizedCultures.Select(static culture => "tools/analyzers/dotnet/cs/" + culture + "/SharpProof.CodeFixes.resources.dll"),
        "tools/collector/SharpProof.CompilerCollector.dll",
        .. ExpectedLocalizedCultures.Select(static culture => "tools/collector/" + culture + "/SharpProof.CompilerCollector.resources.dll"),
        "tools/shared/netstandard2.0/Microsoft.Bcl.AsyncInterfaces.dll",
        "tools/shared/netstandard2.0/SharpProof.Compiler.Semantics.dll",
        "tools/shared/netstandard2.0/SharpProof.CompilerArtifact.dll",
        "tools/shared/netstandard2.0/SharpProof.Dataflow.dll",
        "tools/shared/netstandard2.0/SharpProof.Frontend.dll",
        "tools/shared/netstandard2.0/SharpProof.Ir.dll",
        "tools/shared/netstandard2.0/SharpProof.Specs.dll",
        "tools/shared/netstandard2.0/SharpProof.Worker.Protocol.dll",
        "tools/shared/netstandard2.0/System.Buffers.dll",
        "tools/shared/netstandard2.0/System.Collections.Immutable.dll",
        "tools/shared/netstandard2.0/System.IO.Pipelines.dll",
        "tools/shared/netstandard2.0/System.Memory.dll",
        "tools/shared/netstandard2.0/System.Numerics.Vectors.dll",
        "tools/shared/netstandard2.0/System.Reflection.Metadata.dll",
        "tools/shared/netstandard2.0/System.Runtime.CompilerServices.Unsafe.dll",
        "tools/shared/netstandard2.0/System.Text.Encoding.CodePages.dll",
        "tools/shared/netstandard2.0/System.Text.Encodings.Web.dll",
        "tools/shared/netstandard2.0/System.Text.Json.dll",
        "tools/shared/netstandard2.0/System.Threading.Tasks.Extensions.dll"
    ];

    private static readonly ImmutableArray<string> ExpectedSharedWorkerEntries = [
        "tools/shared/worker/Microsoft.Z3.dll",
        "tools/shared/worker/SharpProof.Smt.dll"
    ];

    private static readonly ImmutableArray<string> ExpectedToolEntries = [
        "tools/net10/SharpProof.BuildTasks.deps.json",
        "tools/net10/SharpProof.BuildTasks.dll",
        .. ExpectedLocalizedCultures.Select(static culture => "tools/net10/" + culture + "/SharpProof.BuildTasks.resources.dll"),
        "tools/net10/SharpProof.Host.dll",
        "tools/net10/SharpProof.Worker.deps.json",
        "tools/net10/SharpProof.Worker.dll",
        "tools/net10/SharpProof.Worker.runtimeconfig.json"
    ];

    private static readonly ImmutableArray<string> ExpectedNativeZ3Entries = [
        "tools/native/linux-x64/libz3.so.br",
        "tools/native/linux-arm64/libz3.so.br",
        "tools/native/linux-musl-x64/libz3.so.br",
        "tools/native/linux-musl-arm64/libz3.so.br",
        "tools/native/freebsd-x64/libz3.so.br",
        "tools/native/freebsd-arm64/libz3.so.br",
        "tools/native/win-x64/libz3.dll.br",
        "tools/native/win-arm64/libz3.dll.br",
        "tools/native/win-x86/libz3.dll.br",
        "tools/native/osx-arm64/libz3.dylib.br",
        "tools/native/osx-x64/libz3.dylib.br"
    ];
    private static readonly ImmutableArray<string> ExpectedDependencyAttributes = [
        "id",
        "version"
    ];

    private static async Task<ImmutableArray<PackagedAnalyzerItem>>
        EvaluatePackagedAnalyzerItemsAsync(
            PackageWorkspace workspace,
            ImmutableArray<(string Name, string Value)> properties)
    {
        if (properties.IsDefault)
        { throw new ArgumentNullException(nameof(properties)); }
        System.ArgumentNullException.ThrowIfNull(workspace);
        var arguments = ImmutableArray.CreateBuilder<string>();
        arguments.AddRange(ImmutableArray.Create<string>(
            "msbuild",
            workspace.ConsumerProject,
            "-getItem:Analyzer",
            "--nologo"));
        arguments.AddRange(properties.Select(static property =>
            "-p:" + property.Name + "=" + property.Value));
        var evaluation = await RunDotNetAsync(
            workspace.ConsumerDirectory,
            arguments.ToImmutable());
        Assert.That(evaluation.ExitCode, Is.Zero, evaluation.Output);
        return GetPackagedAnalyzerItems(evaluation.Output);
    }

    private static ImmutableArray<PackagedAnalyzerItem>
        GetPackagedAnalyzerItems(string output)
    {
        System.ArgumentNullException.ThrowIfNull(output);
        using var document = JsonDocument.Parse(output);
        var result = ImmutableArray.CreateBuilder<PackagedAnalyzerItem>();
        foreach (var item in document.RootElement
            .GetProperty("Items")
            .GetProperty("Analyzer")
            .EnumerateArray())
        {
            var identity = item.GetProperty("Identity").GetString();
            if (!item.TryGetProperty(
                    "SharpProofAnalyzerRole", out var roleElement))
            {
                continue;
            }

            var role = roleElement.GetString() ?? "";
            if (identity == null)
            {
                continue;
            }

            result.Add(new(
                Path.GetFileName(identity),
                role));
        }
        return result.ToImmutable();
    }

    private static SourceConsumerAnalyzerItems
        GetSourceConsumerAnalyzerItems(string output)
    {
        System.ArgumentNullException.ThrowIfNull(output);
        using var document = JsonDocument.Parse(output);
        var items = document.RootElement.GetProperty("Items");
        var dependencyNames = items.GetProperty("Analyzer")
            .EnumerateArray()
            .Select(static item =>
                ((item.ValueKind == System.Text.Json.JsonValueKind.Undefined) ? throw new System.ArgumentException("Value must be initialized.", nameof(item)) : (Path.GetFileName(
                    item.GetProperty("Identity").GetString()) ??
                string.Empty)))
            .Where(static fileName =>
                ExpectedAnalyzerDependencyFileNames.Contains(
                    fileName,
                    StringComparer.Ordinal) ||
                ExpectedCollectorDependencyFileNames.Contains(
                    fileName,
                    StringComparer.Ordinal))
            .ToImmutableArray();
        var entryNames = items.GetProperty("ProjectReference")
            .EnumerateArray()
            .Where(static item =>
                item.TryGetProperty("OutputItemType", out var outputType) &&
                outputType.GetString() == "Analyzer")
            .Select(static item =>
                ((item.ValueKind == System.Text.Json.JsonValueKind.Undefined) ? throw new System.ArgumentException("Value must be initialized.", nameof(item)) : (Path.GetFileNameWithoutExtension(
                    item.GetProperty("Identity").GetString()) + ".dll")))
            .ToImmutableArray();
        return new(entryNames, dependencyNames);
    }
}
