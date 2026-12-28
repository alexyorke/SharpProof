using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using VB = Microsoft.CodeAnalysis.VisualBasic;
using SharpProof.Compiler.Semantics;
using SharpProof.CompilerArtifact;
using SharpProof.CompilerCollector;
using SharpProof.Frontend;
using SharpProof.Worker.Protocol;

namespace SharpProof.Tool;

internal static class CollectCommand
{
    private static VB.VisualBasicParseOptions VisualBasicOptions(List<string> defines)
    {
        ArgumentNullException.ThrowIfNull(defines);
        var symbols = VB.VisualBasicCommandLineParser.ParseConditionalCompilationSymbols(string.Join(",", defines), out var diagnostics);
        if (diagnostics.Any(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error))
        { throw new ArgumentException("Invalid Visual Basic conditional compilation constants."); }
        return new VB.VisualBasicParseOptions(preprocessorSymbols: symbols);
    }

    internal static async Task<int> RunAsync(string[] args, TextWriter output, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(output);
        cancellationToken.ThrowIfCancellationRequested();

        var expanded = await ExpandResponseFilesAsync(args.Skip(1), cancellationToken).ConfigureAwait(false);
        string? outputPath = null;
        string? assemblyName = null;
        string? targetFramework = null;
        string? projectDirectory = null;
        string? captureRequest = null;
        string? contractsExportPath = null;
        string? rootNamespace = null;
        var maxDepth = WorkerBudgets.DefaultMaximumExpressionDepth;
        var trustExceptionMessages = false;
        var sources = new List<string>();
        var references = new List<string>();
        var defines = new List<string>();

        for (var i = 0; i < expanded.Count; i++)
        {
            var token = expanded[i];
            switch (token)
            {
                case "--output":
                    outputPath = RequireValue(expanded, ref i, token);
                    break;
                case "--assembly-name":
                    assemblyName = RequireValue(expanded, ref i, token);
                    break;
                case "--target-framework":
                    targetFramework = RequireValue(expanded, ref i, token);
                    break;
                case "--project-directory":
                    projectDirectory = RequireValue(expanded, ref i, token);
                    break;
                case "--capture-request":
                    captureRequest = RequireValue(expanded, ref i, token);
                    break;
                case "--contracts-export":
                    contractsExportPath = RequireValue(expanded, ref i, token);
                    break;
                case "--max-expression-depth":
                    var depthText = RequireValue(expanded, ref i, token);
                    if (!int.TryParse(depthText, NumberStyles.None, CultureInfo.InvariantCulture, out maxDepth) ||
                        maxDepth is < 1 or > WorkerBudgets.MaximumAllowedExpressionDepth)
                    {
                        throw new ArgumentException("Invalid --max-expression-depth value.");
                    }
                    break;
                case "--trust-exception-messages":
                    trustExceptionMessages = true;
                    break;
                case "--source":
                    sources.Add(RequireValue(expanded, ref i, token));
                    break;
                case "--root-namespace":
                    rootNamespace = RequireValue(expanded, ref i, token);
                    break;
                case "--reference":
                    references.Add(RequireValue(expanded, ref i, token));
                    break;
                case "--define":
                    defines.Add(RequireValue(expanded, ref i, token));
                    break;
                default:
                    throw new ArgumentException("Unknown collect option: " + token);
            }
        }

        if (string.IsNullOrWhiteSpace(outputPath) || string.IsNullOrWhiteSpace(assemblyName) || sources.Count == 0)
        {
            throw new ArgumentException("collect requires --output, --assembly-name, and at least one --source.");
        }

        var fullOutput = Path.GetFullPath(outputPath);
        var resolvedProjectDir = string.IsNullOrWhiteSpace(projectDirectory)
            ? Path.GetDirectoryName(fullOutput)!
            : Path.GetFullPath(projectDirectory);
        var visualBasic = sources[0].EndsWith(".vb", StringComparison.OrdinalIgnoreCase);
        if (sources.Any(path => path.EndsWith(".vb", StringComparison.OrdinalIgnoreCase) != visualBasic))
        { throw new ArgumentException("Collect C# and Visual Basic sources in separate compilations."); }
        if (!visualBasic && rootNamespace != null)
        { throw new ArgumentException("--root-namespace requires Visual Basic sources."); }
        ParseOptions parseOptions = visualBasic
            ? VisualBasicOptions(defines)
            : new CSharpParseOptions(LanguageVersion.Preview, preprocessorSymbols: defines.SelectMany(static value =>
                value.Split([';', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)));
        var syntaxTrees = new List<SyntaxTree>(sources.Count);
        foreach (var source in sources)
        {
            var fullSource = Path.GetFullPath(source);
            var text = await File.ReadAllTextAsync(fullSource, cancellationToken).ConfigureAwait(false);
            syntaxTrees.Add(parseOptions is VB.VisualBasicParseOptions vb
                ? VB.VisualBasicSyntaxTree.ParseText(text, vb, fullSource, Encoding.UTF8, cancellationToken)
                : CSharpSyntaxTree.ParseText(text, (CSharpParseOptions)parseOptions, fullSource, Encoding.UTF8, cancellationToken));
        }

        var metadataReferences = new List<MetadataReference>(references.Count);
        foreach (var reference in references)
        {
            metadataReferences.Add(MetadataReference.CreateFromFile(Path.GetFullPath(reference)));
        }

        Compilation compilation = visualBasic
            ? VB.VisualBasicCompilation.Create(assemblyName, syntaxTrees, metadataReferences,
                new VB.VisualBasicCompilationOptions(OutputKind.DynamicallyLinkedLibrary, rootNamespace: rootNamespace ?? string.Empty,
                    optionStrict: VB.OptionStrict.On))
            : CSharpCompilation.Create(assemblyName, syntaxTrees, metadataReferences,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        string? invocation = null;
        if (!string.IsNullOrWhiteSpace(captureRequest))
        {
            invocation = (await File.ReadAllTextAsync(captureRequest, cancellationToken).ConfigureAwait(false)).Trim();
            if (!Guid.TryParseExact(invocation, "N", out var parsed) || parsed.ToString("N") != invocation)
            {
                throw new InvalidDataException("Compiler capture invocation nonce is invalid.");
            }
        }

        var builder = new ClaimManifestBuilder(compilation, WorkerFeatureSet.All, cancellationToken)
        {
            TrustExceptionMessages = trustExceptionMessages
        };
        var discovery = builder.Build();
        var artifact = CompilerManifestArtifactProducer.Create(
            compilation,
            resolvedProjectDir,
            targetFramework ?? string.Empty,
            WorkerFeatureSet.All,
            discovery,
            maxDepth,
            cancellationToken,
            ImmutableArray<AdditionalText>.Empty,
            ImmutableArray<string>.Empty);
        var serialized = CompilerManifestArtifactJson.SerializeProducerValidated(artifact, cancellationToken);

        Directory.CreateDirectory(Path.GetDirectoryName(fullOutput)!);
        await File.WriteAllTextAsync(fullOutput, serialized, new UTF8Encoding(false), cancellationToken).ConfigureAwait(false);

        if (!string.IsNullOrWhiteSpace(contractsExportPath))
        {
            var fullExport = Path.GetFullPath(contractsExportPath);
            Directory.CreateDirectory(Path.GetDirectoryName(fullExport)!);
            var export = CompilerContractsExportProducer.Create(compilation, targetFramework ?? string.Empty, cancellationToken);
            await File.WriteAllTextAsync(fullExport, CompilerContractsExportJson.Serialize(export), new UTF8Encoding(false), cancellationToken).ConfigureAwait(false);
        }

        if (invocation != null)
        {
            await File.WriteAllTextAsync(captureRequest + ".completed", invocation, new UTF8Encoding(false), cancellationToken).ConfigureAwait(false);
        }

        await output.WriteLineAsync(string.Create(CultureInfo.InvariantCulture,
            $"Collected out-of-process Roslyn 4.14 manifest into {fullOutput}.").AsMemory(), cancellationToken).ConfigureAwait(false);
        return 0;
    }

    private static async Task<List<string>> ExpandResponseFilesAsync(IEnumerable<string> rawArgs, CancellationToken cancellationToken)
    {
        var result = new List<string>();
        foreach (var arg in rawArgs)
        {
            if (arg.Length > 1 && arg[0] == '@')
            {
                var lines = await File.ReadAllLinesAsync(Path.GetFullPath(arg[1..]), cancellationToken).ConfigureAwait(false);
                foreach (var line in lines)
                {
                    var trimmed = line.Trim();
                    if (trimmed.Length > 0 && !trimmed.StartsWith('#'))
                    {
                        result.Add(trimmed);
                    }
                }
            }
            else
            {
                result.Add(arg);
            }
        }
        return result;
    }

    private static string RequireValue(List<string> args, ref int index, string option)
    {
        if (++index >= args.Count)
        {
            throw new ArgumentException("Missing value for " + option);
        }
        return args[index];
    }
}
