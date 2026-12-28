using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
using SharpProof.CompilerArtifact;
using SharpProof.Worker.Protocol;

namespace SharpProof.Tool;

internal enum RegressionTestFramework
{
    NUnit,
    XUnit,
    MSTest
}

internal static class NUnitExporter
{
    // Keep consumer types out of the test framework's namespace, including
    // types with names such as NUnit.Framework.Assert.
    private const string ConsumerAlias = "SharpProofConsumer";
    private const string ConsumerImport = "extern alias " + ConsumerAlias + ";\n";

    internal static RegressionTestFramework ParseTestFramework(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return RegressionTestFramework.NUnit;
        }
        return value.Trim().ToUpperInvariant() switch
        {
            "NUNIT" => RegressionTestFramework.NUnit,
            "XUNIT" => RegressionTestFramework.XUnit,
            "MSTEST" => RegressionTestFramework.MSTest,
            _ => throw new ArgumentException("--test-framework must be nunit, xunit, or mstest.")
        };
    }

    internal static Task ExportAsync(string projectPath, EvidenceSet evidence, string claimId, string outputDirectory, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(projectPath);
        ArgumentNullException.ThrowIfNull(evidence);
        ArgumentException.ThrowIfNullOrEmpty(claimId);
        ArgumentException.ThrowIfNullOrEmpty(outputDirectory);
        return ExportAsync(projectPath, evidence, claimId, outputDirectory, workspaceDirectory: null, RegressionTestFramework.NUnit, cancellationToken);
    }

    internal static Task ExportAsync(string projectPath, EvidenceSet evidence, string claimId, string outputDirectory,
        string? workspaceDirectory, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(projectPath);
        ArgumentNullException.ThrowIfNull(evidence);
        ArgumentException.ThrowIfNullOrEmpty(claimId);
        ArgumentException.ThrowIfNullOrEmpty(outputDirectory);
        return ExportAsync(projectPath, evidence, claimId, outputDirectory, workspaceDirectory, RegressionTestFramework.NUnit, cancellationToken);
    }

    internal static string ResolveTestHostTargetFramework(string consumerTargetFramework)
    {
        ArgumentException.ThrowIfNullOrEmpty(consumerTargetFramework);
        return consumerTargetFramework switch
        {
            "netstandard2.0" or "netstandard2.1" or "net6.0" or "net7.0" or "net8.0" => "net8.0",
            "net9.0" => "net9.0",
            "net10.0" => "net10.0",
            "net461" or "net462" or "net472" or "net48" or "net481" => consumerTargetFramework,
            _ => throw new InvalidOperationException("Regression export currently supports net461-net481, netstandard2.0/netstandard2.1, and net6.0-net10.0 consumers. Other test runtimes are not qualified.")
        };
    }

    internal static string FormatFrameworkLabel(RegressionTestFramework framework)
    {
        return framework switch
        {
            RegressionTestFramework.XUnit => "xUnit",
            RegressionTestFramework.MSTest => "MSTest",
            _ => "NUnit"
        };
    }

    internal static async Task ExportAsync(string projectPath, EvidenceSet evidence, string claimId, string outputDirectory,
        string? workspaceDirectory, RegressionTestFramework framework, CancellationToken cancellationToken, bool inPlace = false, bool propertyTest = false)
    {
        ArgumentException.ThrowIfNullOrEmpty(projectPath);
        ArgumentNullException.ThrowIfNull(evidence);
        ArgumentException.ThrowIfNullOrEmpty(claimId);
        ArgumentException.ThrowIfNullOrEmpty(outputDirectory);
        projectPath = Path.GetFullPath(projectPath);
        outputDirectory = Path.GetFullPath(outputDirectory);
        if (!File.Exists(projectPath))
        {
            throw new ArgumentException("The consumer project does not exist.");
        }

        if (inPlace)
        {
            if (workspaceDirectory != null || !File.Exists(outputDirectory) ||
                !outputDirectory.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
            { throw new ArgumentException("In-place playback requires an existing C# test file and no --workspace option."); }
        }
        else
        {
            RequireIndependentOutputDirectory(projectPath, outputDirectory);
            if (Directory.Exists(outputDirectory) || File.Exists(outputDirectory))
            { throw new IOException("Export requires a new output directory; existing files will not be overwritten."); }
        }

        var workspace = workspaceDirectory == null ? null : ValidateWorkspace(workspaceDirectory, projectPath, outputDirectory, cancellationToken);
        var projectReference = inPlace ? string.Empty : RelativeProjectPath(outputDirectory, projectPath);
        var claim = evidence.Response.Manifest.Claims.SingleOrDefault(claim =>
        {
            global::SharpProof.Internal.InputValidation.Require(claim, nameof(claim));
            return claim.ClaimId == claimId;
        }) ?? throw new ArgumentException("The claim is absent from the supplied result.");
        var result = evidence.Response.ClaimResults.Single(value =>
        {
            global::SharpProof.Internal.InputValidation.Require(value, nameof(value));
            return value.ClaimId == claimId;
        });
        var expected = propertyTest ? WorkerClaimOutcome.Unknown : WorkerClaimOutcome.Refuted;
        if (result.Outcome != expected || claim.Kind != WorkerClaimKind.Postcondition || claim.Evidence != WorkerClaimEvidence.DirectClause || result.Vacuity != WorkerVacuityKind.None)
        {
            throw new InvalidOperationException(propertyTest
                ? "Property tests require a non-vacuous Unknown direct scalar postcondition."
                : "Only replayed direct scalar postcondition refutations can be exported. Use --property-test for supported Unknown claims.");
        }

        var directory = Path.GetDirectoryName(projectPath)!;
        var evaluated = await ToolProcess.RunAsync("dotnet", directory, cancellationToken, "msbuild", projectPath, "-nologo", "-getProperty:AssemblyName,PackageId,ProjectAssetsFile,TargetFramework,TargetFrameworks").ConfigureAwait(false);
        if (evaluated.ExitCode != 0)
        {
            throw new InvalidOperationException("The consumer project could not be evaluated.");
        }

        using var project = System.Text.Json.JsonDocument.Parse(evaluated.Output);
        var properties = project.RootElement.GetProperty("Properties");
        var snapshot = evidence.Artifact.Compilation;
        if (properties.GetProperty("AssemblyName").GetString() != snapshot.AssemblyName || properties.GetProperty("TargetFramework").GetString() != snapshot.TargetFramework || properties.GetProperty("TargetFrameworks").GetString() is { Length: > 0 })
        {
            throw new InvalidOperationException("Export requires the matching single-target consumer project.");
        }

        var compilation = Rehydrate(snapshot, directory, workspace, cancellationToken);
        var methods = compilation.SyntaxTrees.SelectMany(tree =>
        {
            global::SharpProof.Internal.InputValidation.Require(tree, nameof(tree));
            return tree.GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>().Select(node =>
            {
                global::SharpProof.Internal.InputValidation.Require(node, nameof(node));
                return (Node: node, Model: SharpProof.Frontend.Host.CompilationModelProvider.GetRootSemanticModel(compilation, tree));
            });
        }).Select(pair =>
        {
            global::SharpProof.Internal.InputValidation.Require(pair, nameof(pair));
            return (pair.Node, pair.Model, Symbol: pair.Model.GetDeclaredSymbol(pair.Node));
        }).Where(pair =>
        {
            global::SharpProof.Internal.InputValidation.Require(pair, nameof(pair));
            return pair.Symbol != null && DocumentationCommentId.CreateDeclarationId(pair.Symbol) == claim.CallableId;
        }).ToArray();
        if (methods.Length != 1)
        {
            throw new InvalidOperationException("The callable identity could not be uniquely matched to the compiler-bound source.");
        }

        var method = methods[0];
        var symbol = method.Symbol!;
        if (!symbol.IsStatic || symbol.IsGenericMethod || symbol.IsAsync || symbol.DeclaredAccessibility != Accessibility.Public || !IsScalar(symbol.ReturnType) || symbol.Parameters.Any(static parameter =>
        {
            global::SharpProof.Internal.InputValidation.Require(parameter, nameof(parameter));
            return parameter.RefKind != RefKind.None || !IsScalar(parameter.Type);
        }) || ContainingTypes(symbol.ContainingType).Any(static type =>
        {
            global::SharpProof.Internal.InputValidation.Require(type, nameof(type));
            return type.IsGenericType || type.DeclaredAccessibility != Accessibility.Public;
        }))
        {
            throw new InvalidOperationException("Export supports public nongeneric synchronous static methods on public nongeneric types with Boolean/integral inputs and return values.");
        }

        var clauses = method.Node.Body?.Statements.OfType<ExpressionStatementSyntax>().Select(static statement =>
        {
            global::SharpProof.Internal.InputValidation.Require(statement, nameof(statement));
            return statement.Expression;
        }).OfType<InvocationExpressionSyntax>().Where(invocation =>
        {
            global::SharpProof.Internal.InputValidation.Require(invocation, nameof(invocation));
            return IsContract(method.Model, invocation, "Ensures") && invocation.SpanStart == claim.Location.Start;
        }).ToArray() ?? [];
        if (clauses.Length != 1 || clauses[0].ArgumentList.Arguments.Count != 1)
        {
            throw new InvalidOperationException("The direct postcondition's source span no longer matches the evidence.");
        }

        var rewriter = new ScalarContractRewriter(method.Model, symbol);
        var assertion = rewriter.Rewrite(clauses[0].ArgumentList.Arguments[0].Expression);
        var variables = new List<string>();
        if (propertyTest && (framework != RegressionTestFramework.NUnit || ResolveTestHostTargetFramework(snapshot.TargetFramework).StartsWith("net4", StringComparison.Ordinal) ||
            symbol.Parameters.Any(static parameter => !parameter.GetAttributes().IsEmpty) ||
            method.Node.DescendantNodes().OfType<InvocationExpressionSyntax>().Any(invocation => IsContract(method.Model, invocation, "Requires"))))
        { throw new InvalidOperationException("Property tests require NUnit and scalar inputs without preconditions or parameter attributes."); }
        for (var index = 0; index < symbol.Parameters.Length; index++)
        {
            var type = symbol.Parameters[index].Type;
            if (propertyTest)
            {
                variables.Add($"        {ScalarTypeName(type)} _argument{index} = default;");
                continue;
            }
            var values = result.Model.Where(value =>
            {
                global::SharpProof.Internal.InputValidation.Require(value, nameof(value));
                return value.Variable == "parameter:" + index.ToString(CultureInfo.InvariantCulture);
            }).ToArray();
            if (values.Length != 1)
            {
                throw new InvalidDataException("The replay model does not contain exactly one value for every input.");
            }

            variables.Add($"        {ScalarTypeName(type)} _argument{index} = {ModelLiteral(values[0], type)};");
        }

        var call = ContainingTypeName(symbol.ContainingType) + ".@" + symbol.Name + "(" + string.Join(", ", Enumerable.Range(0, symbol.Parameters.Length).Select(static index => "_argument" + index.ToString(CultureInfo.InvariantCulture))) + ")";
        // Bind the replay in a separate consumer, where overload priority and
        // call-site restrictions can change the outcome even for exact inputs.
        // A public type named @var can turn inferred locals into user-defined
        // conversions. Use the recorded scalar types in both the probe and test.
        var resultType = ScalarTypeName(symbol.ReturnType);
        var probe = CSharpSyntaxTree.ParseText(ConsumerImport + "sealed class SharpProofRegression { void Replay() {\n" +
            string.Join("\n", variables) + "\n" + resultType + " result = " + call + ";\n} }", cancellationToken: cancellationToken);
        // An extern alias disambiguates types, but the two assemblies must
        // also have distinct identities when the test host loads them.
        var reserved = compilation.ReferencedAssemblyNames.Select(static identity => identity.Name)
            .Append(snapshot.AssemblyName).Append(properties.GetProperty("PackageId").GetString()!)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        // Restore identities need not match assembly names, including those
        // of transitive project references.
        if (properties.GetProperty("ProjectAssetsFile").GetString() is { Length: > 0 } assetsPath &&
            File.Exists(Path.Combine(directory, assetsPath)))
        {
            using var assets = System.Text.Json.JsonDocument.Parse(EvidenceSet.ReadBounded(
                Path.Combine(directory, assetsPath), 32 * 1024 * 1024, cancellationToken));
            if (assets.RootElement.TryGetProperty("libraries", out var libraries) && libraries.ValueKind == System.Text.Json.JsonValueKind.Object)
            {
                foreach (var library in libraries.EnumerateObject())
                { reserved.Add(library.Name.Split('/')[0]); }
            }
        }
        var replayAssembly = "SharpProof.Regression";
        for (var suffix = 1; reserved.Contains(replayAssembly); suffix++)
        { replayAssembly = "SharpProof.Regression.Tests" + suffix.ToString(CultureInfo.InvariantCulture); }
        var consumer = CSharpCompilation.Create(replayAssembly, [probe],
            compilation.References.Append(compilation.ToMetadataReference(aliases: [ConsumerAlias])),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var probeRoot = await probe.GetRootAsync(cancellationToken).ConfigureAwait(false);
        var replay = probeRoot.DescendantNodes().OfType<InvocationExpressionSyntax>().Single();
        if (consumer.GetDiagnostics(cancellationToken).Any(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error) ||
            !SymbolEqualityComparer.Default.Equals(SharpProof.Frontend.Host.CompilationModelProvider.GetRootSemanticModel(consumer, probe).GetSymbolInfo(replay, cancellationToken).Symbol, symbol))
        {
            throw new InvalidOperationException("The public nongeneric synchronous static method cannot be called unambiguously from the regression project.");
        }

        var checkedKeyword = snapshot.Options.CheckOverflow ? "checked" : "unchecked";
        var source = propertyTest
            ? RenderPropertySource(claimId, symbol.Parameters.Select(static parameter => ScalarTypeName(parameter.Type)).ToArray(), resultType, call, checkedKeyword, assertion)
            : RenderRegressionSource(claimId, variables, resultType, call, checkedKeyword, assertion, framework);
        if (inPlace)
        {
            if (compilation.SyntaxTrees.Any(tree => Path.GetFullPath(tree.FilePath, directory).Equals(outputDirectory, StringComparison.OrdinalIgnoreCase)))
            { throw new InvalidOperationException("Choose a test file outside the verified consumer compilation."); }
            await InsertPlaybackAsync(outputDirectory, claimId, source, cancellationToken).ConfigureAwait(false);
            return;
        }
        var testFramework = ResolveTestHostTargetFramework(snapshot.TargetFramework);
        // The SDK can generate global usings from inherited build settings.
        // Keep the recorded language on the project reference itself.
        var language = Enum.Parse<LanguageVersion>(snapshot.SyntaxTrees[0].LanguageVersion);
        var hostLanguage = language < LanguageVersion.CSharp10 ? LanguageVersion.CSharp10 : language;
        var testProject = new XDocument(new XElement("Project", new XAttribute("Sdk", "Microsoft.NET.Sdk"),
            new XElement("PropertyGroup", new XElement("TargetFramework", testFramework),
                new XElement("AssemblyName", replayAssembly),
                new XElement("PackageId", replayAssembly),
                new XElement("LangVersion", LanguageVersionFacts.ToDisplayString(hostLanguage)),
                new XElement("IsTestProject", "true"), new XElement("IsPackable", "false"),
                new XElement("DisableTransitiveProjectReferences", "true"),
                new XElement("ManagePackageVersionsCentrally", "false")),
            new XElement("ItemGroup", [
                new XElement("ProjectReference", new XAttribute("Include", ToolProcess.EscapeMsBuildPath(projectReference)),
                    new XAttribute("Aliases", ConsumerAlias),
                    new XAttribute("ExcludeAssets", "compile"),
                    new XAttribute("AdditionalProperties", ReplayBuildProperties(snapshot))),
                Package("Microsoft.NET.Test.Sdk", ToolVersions.TestSdk), .. FrameworkPackages(framework)])));
        var parent = Path.GetDirectoryName(outputDirectory)!;
        if (!Directory.Exists(parent))
        {
            throw new IOException("The output parent directory must already exist.");
        }

        var temporary = Path.Combine(parent, ".sharpproof-export-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temporary);
        try
        {
            await File.WriteAllTextAsync(Path.Combine(temporary, "Regression.cs"), source, new UTF8Encoding(false), cancellationToken).ConfigureAwait(false);
            await File.WriteAllTextAsync(Path.Combine(temporary, "SharpProof.Regression.csproj"), testProject.ToString() + "\n", new UTF8Encoding(false), cancellationToken).ConfigureAwait(false);
            if (workspace != null)
            {
                await File.WriteAllTextAsync(Path.Combine(temporary, "README.md"), WorkspaceReadme(workspace, outputDirectory),
                    new UTF8Encoding(false), cancellationToken).ConfigureAwait(false);
            }

            Directory.Move(temporary, outputDirectory);
        }
        finally
        {
            if (Directory.Exists(temporary))
            {
                Directory.Delete(temporary, recursive: true);
            }
        }
    }

    internal static string RenderPropertySource(string claimId, string[] types, string resultType, string call, string checkedKeyword, string assertion)
    {
        ArgumentException.ThrowIfNullOrEmpty(claimId);
        ArgumentNullException.ThrowIfNull(types);
        ArgumentException.ThrowIfNullOrEmpty(resultType);
        ArgumentException.ThrowIfNullOrEmpty(call);
        ArgumentException.ThrowIfNullOrEmpty(checkedKeyword);
        ArgumentException.ThrowIfNullOrEmpty(assertion);
        var variables = new List<string>();
        for (var i = 0; i < types.Length; i++)
        {
            var type = types[i] ?? throw new ArgumentException("Missing scalar type.", nameof(types));
            var value = type == "bool" ? "(_sample == 0 ? false : _sample == 1 || _random.Next(2) != 0)"
                : $"_sample switch {{ 0 => default({type}), 1 => {type}.MaxValue, 2 => {type}.MinValue, 3 => ({type})1, _ => unchecked(({type})_random.NextInt64(long.MinValue, long.MaxValue)) }}";
            variables.Add($"            {type} _argument{i} = {value};");
        }
        var inputs = string.Join(", ", Enumerable.Range(0, types.Length).Select(static index => "_argument" + index.ToString(CultureInfo.InvariantCulture)));
        return "// Samples for an Unknown claim. Passing samples do not prove the postcondition.\n" +
            "// Claim " + System.Text.Json.JsonSerializer.Serialize(claimId) + "\n" + ConsumerImport +
            "[global::NUnit.Framework.TestFixture]\npublic sealed class SharpProofRegression\n{\n" +
            "    [global::NUnit.Framework.Test]\n    public void SamplePostcondition()\n    {\n" +
            "        global::System.Random _random = new global::System.Random(1729);\n" +
            "        for (int _sample = 0; _sample < 256; _sample++)\n        {\n" +
            string.Join("\n", variables) + "\n            " + resultType + " _sharpProofResult = " + call + ";\n" +
            "            string _inputs = global::System.String.Join(\", \", new object[] { " + inputs + " });\n" +
            "            global::NUnit.Framework.Assert.That(" + checkedKeyword + "(" + assertion +
            "), global::NUnit.Framework.Is.True, $\"Seed 1729, sample {_sample}, inputs {_inputs}\");\n        }\n    }\n}\n";
    }

    internal static async Task InsertPlaybackAsync(string path, string claimId, string source, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        ArgumentException.ThrowIfNullOrEmpty(claimId);
        ArgumentException.ThrowIfNullOrEmpty(source);
        var file = new FileInfo(path);
        if (file.LinkTarget != null || file.Length > 4 * 1024 * 1024)
        { throw new IOException("Playback requires a regular C# test file of at most 4 MiB."); }
        var original = await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false);
        var encoding = new UTF8Encoding(false, true);
        var text = encoding.GetString(original);
        var originalTree = CSharpSyntaxTree.ParseText(text.TrimStart('\uFEFF'), cancellationToken: cancellationToken);
        var root = await originalTree.GetRootAsync(cancellationToken).ConfigureAwait(false);
        if (root.ContainsDiagnostics)
        { throw new InvalidOperationException("Playback requires a valid C# file."); }
        var name = "SharpProofRegression_" + Convert.ToHexString(SHA256.HashData(encoding.GetBytes(claimId)));
        var newline = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var block = source.Replace(ConsumerImport, "", StringComparison.Ordinal)
            .Replace(ConsumerAlias + "::", "global::", StringComparison.Ordinal)
            .Replace("class SharpProofRegression\n", "class " + name + "\n", StringComparison.Ordinal)
            .Replace("\n", newline, StringComparison.Ordinal);
        if (text.Contains(block, StringComparison.Ordinal))
        { return; }
        if (text.Contains(name, StringComparison.Ordinal))
        { throw new InvalidOperationException("A playback for this claim already exists with different content."); }
        var updated = text + newline + block;
        var updatedTree = CSharpSyntaxTree.ParseText(updated.TrimStart('\uFEFF'), cancellationToken: cancellationToken);
        var parsed = await updatedTree.GetRootAsync(cancellationToken).ConfigureAwait(false);
        if (parsed.ContainsDiagnostics || !parsed.DescendantNodes().OfType<ClassDeclarationSyntax>().Any(node => node.Identifier.ValueText == name))
        { throw new InvalidOperationException("The generated playback would invalidate the test file."); }
        await ReplaceTestSourceAsync(path, original, updated, cancellationToken).ConfigureAwait(false);
    }

    internal static async Task ReplaceTestSourceAsync(string path, byte[] original, string updated, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        ArgumentNullException.ThrowIfNull(original);
        ArgumentNullException.ThrowIfNull(updated);
        var temporary = path + ".sharpproof-" + Guid.NewGuid().ToString("N");
        try
        {
            await File.WriteAllTextAsync(temporary, updated, new UTF8Encoding(false, true), cancellationToken).ConfigureAwait(false);
            if (!original.SequenceEqual(await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false)))
            { throw new IOException("The test file changed during playback generation."); }
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    internal static string RenderRegressionSource(string claimId, IReadOnlyList<string> variables, string resultType, string call,
        string checkedKeyword, string assertion, RegressionTestFramework framework)
    {
        ArgumentException.ThrowIfNullOrEmpty(claimId);
        ArgumentNullException.ThrowIfNull(variables);
        ArgumentException.ThrowIfNullOrEmpty(resultType);
        ArgumentException.ThrowIfNullOrEmpty(call);
        ArgumentException.ThrowIfNullOrEmpty(checkedKeyword);
        ArgumentException.ThrowIfNullOrEmpty(assertion);
        var header = "// Generated from validated SharpProof claim " + System.Text.Json.JsonSerializer.Serialize(claimId) + ".\n" +
            "// Expected to fail until the implementation satisfies its original contract.\n" + ConsumerImport;
        var body = string.Join("\n", variables) + "\n        " + resultType + " _sharpProofResult = " + call + ";\n";
        return framework switch
        {
            RegressionTestFramework.XUnit => header + "public sealed class SharpProofRegression\n{\n    [global::Xunit.Fact]\n    public void ReplayedInputSatisfiesPostcondition()\n    {\n" + body + "        global::Xunit.Assert.True(" + checkedKeyword + "(" + assertion + "), \"The original postcondition must hold.\");\n    }\n}\n",
            RegressionTestFramework.MSTest => header + "[global::Microsoft.VisualStudio.TestTools.UnitTesting.TestClass]\npublic sealed class SharpProofRegression\n{\n    [global::Microsoft.VisualStudio.TestTools.UnitTesting.TestMethod]\n    public void ReplayedInputSatisfiesPostcondition()\n    {\n" + body + "        global::Microsoft.VisualStudio.TestTools.UnitTesting.Assert.IsTrue(" + checkedKeyword + "(" + assertion + "), \"The original postcondition must hold.\");\n    }\n}\n",
            _ => header + "[global::NUnit.Framework.TestFixture]\npublic sealed class SharpProofRegression\n{\n    [global::NUnit.Framework.Test]\n    public void ReplayedInputSatisfiesPostcondition()\n    {\n" + body + "        global::NUnit.Framework.Assert.That(" + checkedKeyword + "(" + assertion + "), global::NUnit.Framework.Is.True, \"The original postcondition must hold.\");\n    }\n}\n"
        };
    }

    internal static XElement[] FrameworkPackages(RegressionTestFramework framework)
    {
        return framework switch
        {
            RegressionTestFramework.XUnit => [Package("xunit", ToolVersions.Xunit), Package("xunit.runner.visualstudio", ToolVersions.XunitAdapter)],
            RegressionTestFramework.MSTest => [Package("MSTest.TestFramework", ToolVersions.MSTestFramework), Package("MSTest.TestAdapter", ToolVersions.MSTestAdapter)],
            _ => [Package("NUnit", ToolVersions.NUnit), Package("NUnit3TestAdapter", ToolVersions.NUnitAdapter)]
        };
    }

    private static XElement Package(string id, string version)
    {
        global::SharpProof.Internal.InputValidation.Require(id, nameof(id));
        global::SharpProof.Internal.InputValidation.Require(version, nameof(version));
        return new("PackageReference", new XAttribute("Include", id), new XAttribute("Version", version));
    }

    internal static string ReplayBuildProperties(CompilerCompilationSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var first = snapshot.SyntaxTrees[0];
        foreach (var tree in snapshot.SyntaxTrees)
        {
            if (tree.LanguageVersion != first.LanguageVersion || !tree.PreprocessorSymbols.SequenceEqual(first.PreprocessorSymbols))
            { throw new InvalidOperationException("Export requires uniform recorded language and preprocessor settings across source trees."); }
        }
        var language = Enum.Parse<LanguageVersion>(first.LanguageVersion);
        var nullable = snapshot.Options.NullableContext switch
        {
            CompilerNullableContext.Disable => "disable",
            CompilerNullableContext.Warnings => "warnings",
            CompilerNullableContext.Annotations => "annotations",
            CompilerNullableContext.Enable => "enable",
            _ => throw new InvalidDataException("Invalid recorded nullable context.")
        };
        // Escape list separators so the symbols reach one MSBuild global property.
        var symbols = string.Join(";", first.PreprocessorSymbols);
        var constants = symbols.Length == 0 ? string.Empty : ToolProcess.EscapeMsBuildPath(symbols);
        return "SharpProofProfile=advisory;SharpProofVerify=false;" +
            "DefineConstants=" + constants + ";LangVersion=" + LanguageVersionFacts.ToDisplayString(language) +
            ";CheckForOverflowUnderflow=" + (snapshot.Options.CheckOverflow ? "true" : "false") +
            ";AllowUnsafeBlocks=" + (snapshot.Options.AllowUnsafe ? "true" : "false") +
            ";Optimize=" + (snapshot.Options.OptimizationLevel == CompilerOptimizationLevel.Release ? "true" : "false") +
            ";Nullable=" + nullable;
    }

    private static string RelativeProjectPath(string directory, string projectPath)
    {
        ArgumentException.ThrowIfNullOrEmpty(directory);
        ArgumentException.ThrowIfNullOrEmpty(projectPath);
        var relative = Path.GetRelativePath(directory, projectPath);

        return relative.Replace(Path.DirectorySeparatorChar, '/');
    }

    private static string ValidateWorkspace(string workspaceDirectory, string projectPath, string outputDirectory, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceDirectory);
        ArgumentException.ThrowIfNullOrEmpty(projectPath);
        ArgumentException.ThrowIfNullOrEmpty(outputDirectory);
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspaceDirectory));
        if (!Directory.Exists(root))
        {
            throw new ArgumentException("The export workspace must be an existing directory.", nameof(workspaceDirectory));
        }

        RequireWorkspacePath(root, projectPath);
        RequireWorkspacePath(root, outputDirectory);
        var compose = EvidenceSet.ReadBounded(Path.Combine(root, "compose.yaml"), 64 * 1024, cancellationToken);
        var lines = compose.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n').Where(static line =>
        {
            ArgumentNullException.ThrowIfNull(line);
            return !string.IsNullOrWhiteSpace(line) && !line.TrimStart().StartsWith('#');
        }).Select(static line => (line ?? throw new ArgumentNullException(nameof(line))).TrimEnd()).ToArray();
        const string imagePrefix = "    image: ";
        var imageLine = lines.FirstOrDefault(static line =>
            (line ?? throw new ArgumentNullException(nameof(line))).StartsWith(imagePrefix, StringComparison.Ordinal));
        if (imageLine == null || !SetupInitializer.IsPinnedConsumerImage(imageLine[imagePrefix.Length..]) ||
            string.Join("\n", lines).Replace(imageLine, "    image: __IMAGE__", StringComparison.Ordinal) != ContainerScaffold.ComposeShape("__IMAGE__"))
        {
            throw new InvalidDataException("Workspace compose.yaml must match the SharpProof workspace template's digest-pinned Linux amd64 verify service and isolated root mounts.");
        }

        var properties = EvidenceSet.ReadBounded(Path.Combine(root, "Directory.Build.props"), 64 * 1024, cancellationToken);
        try
        {
            if (!XNode.DeepEquals(XDocument.Parse(properties).Root, XDocument.Parse(ContainerScaffold.OutputProperties).Root))
            {
                throw new InvalidDataException("Workspace Directory.Build.props must match the SharpProof workspace template's isolated compiler output paths.");
            }
        }
        catch (XmlException exception)
        {
            throw new InvalidDataException("Workspace Directory.Build.props must be valid XML.", exception);
        }

        return root;
    }

    private static void RequireWorkspacePath(string workspaceDirectory, string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(workspaceDirectory);
        ArgumentException.ThrowIfNullOrEmpty(path);
        var relative = Path.GetRelativePath(workspaceDirectory, path);
        if (Path.IsPathRooted(relative) || relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
        {
            throw new ArgumentException("The consumer project and regression output must both stay inside the export workspace.");
        }

        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        for (var current = path; ; current = Path.GetDirectoryName(current)!)
        {
            if (new FileInfo(current).LinkTarget != null)
            {
                throw new ArgumentException("Export workspace paths must not traverse symbolic links.");
            }

            if (current.Equals(workspaceDirectory, comparison))
            {
                break;
            }
        }
    }

    private static string WorkspaceReadme(string workspaceDirectory, string outputDirectory)
    {
        ArgumentException.ThrowIfNullOrEmpty(workspaceDirectory);
        ArgumentException.ThrowIfNullOrEmpty(outputDirectory);
        var project = RelativeProjectPath(workspaceDirectory, Path.Combine(outputDirectory, "SharpProof.Regression.csproj"));
        var powershellPath = "'" + project.Replace("'", "''", StringComparison.Ordinal) + "'";
        var shellPath = "'" + project.Replace("'", "'\\''", StringComparison.Ordinal) + "'";
        const string options = " -p:SharpProofProfile=advisory -p:SharpProofVerify=false";
        return "# SharpProof regression\n\nThis test replays the captured input and is expected to fail until the implementation satisfies its original postcondition.\n\n" +
            "Run from the workspace root containing compose.yaml. The workspace's verify service mounts the entire tree at /workspace/consumer and configures compiler output paths in its named volumes.\n\n" +
            "PowerShell:\n\n```powershell\ndocker compose run --rm verify test " + powershellPath + options + "\n```\n\n" +
            "Bash:\n\n```bash\ndocker compose run --rm verify test " + shellPath + options + "\n```\n\n" +
            "Keep the consumer and regression directories together when moving this workspace; their ProjectReference and these commands use relative paths.\n";
    }

    internal static void RequireIndependentOutputDirectory(string projectPath, string outputDirectory)
    {
        ArgumentException.ThrowIfNullOrEmpty(projectPath);
        ArgumentException.ThrowIfNullOrEmpty(outputDirectory);
        var directory = Path.GetDirectoryName(Path.GetFullPath(projectPath))!;
        var output = Path.GetFullPath(outputDirectory);
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var prefix = directory.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (output.Equals(directory, comparison) || output.StartsWith(prefix, comparison))
        {
            throw new IOException("Export requires an output directory outside the consumer project directory so generated tests are not compiled into the consumer. Choose a sibling directory.");
        }
    }

    private static IEnumerable<INamedTypeSymbol> ContainingTypes(INamedTypeSymbol type)
    {
        global::SharpProof.Internal.InputValidation.Require(type, nameof(type));
        for (INamedTypeSymbol? current = type; current != null; current = current.ContainingType)
        {
            yield return current;
        }
    }

    internal static bool IsScalar(ITypeSymbol type)
    {
        global::SharpProof.Internal.InputValidation.Require(type, nameof(type));
        return type.SpecialType is SpecialType.System_Boolean or SpecialType.System_SByte or SpecialType.System_Byte or SpecialType.System_Int16 or SpecialType.System_UInt16 or SpecialType.System_Char or SpecialType.System_Int32 or SpecialType.System_UInt32 or SpecialType.System_Int64 or SpecialType.System_UInt64;
    }

    private static CSharpCompilation Rehydrate(CompilerCompilationSnapshot snapshot, string directory, string? workspaceDirectory, CancellationToken cancellationToken)
    {
        global::SharpProof.Internal.InputValidation.Require(snapshot, nameof(snapshot));
        global::SharpProof.Internal.InputValidation.Require(directory, nameof(directory));
        if (snapshot.Options == null || snapshot.SyntaxTrees.IsDefault || snapshot.References.IsDefault || snapshot.SyntaxTrees.Length == 0)
        {
            throw new InvalidDataException("Export requires the captured source, compiler options, and reference metadata.");
        }
        var trees = new List<SyntaxTree>();
        foreach (var tree in snapshot.SyntaxTrees)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (tree == null || tree.TextLength < 0 || tree.TextLength > CompilerManifestArtifactFile.MaximumBytes)
            {
                throw new InvalidDataException("The captured source metadata exceeds export limits.");
            }
            var path = Remap(tree.Path, snapshot.ProjectDirectory, directory);
            if (workspaceDirectory != null)
            {
                RequireWorkspacePath(workspaceDirectory, path);
            }

            if (new FileInfo(path).Length > 4L * tree.TextLength + 4)
            {
                throw new InvalidDataException("Source size changed since verification: " + Path.GetFileName(path));
            }
            var text = File.ReadAllText(path);
            if (!string.Equals(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))), tree.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException("Source changed since verification: " + Path.GetFileName(path));
            }

            if (!Enum.TryParse<LanguageVersion>(tree.LanguageVersion, out var language) || tree.Kind != "Regular")
            {
                throw new InvalidOperationException("The recorded source parse mode is not supported by the exporter.");
            }

            trees.Add(CSharpSyntaxTree.ParseText(text, new CSharpParseOptions(language, preprocessorSymbols: tree.PreprocessorSymbols), tree.Path, cancellationToken: cancellationToken));
        }

        var references = new List<MetadataReference>();
        long referenceBytes = 0;
        if (snapshot.References.Length > CompilerReferenceLimits.MaximumModuleCount)
        { throw new InvalidDataException("Too many captured references."); }
        foreach (var reference in snapshot.References)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (reference == null || reference.Modules.IsDefault || reference.Aliases.IsDefault)
            { throw new InvalidDataException("Invalid captured reference metadata."); }
            if (reference.Modules.Length != 1 || reference.Aliases.Any(static alias =>
            {
                global::SharpProof.Internal.InputValidation.Require(alias, nameof(alias));
                return alias != "global";
            }) || reference.EmbedInteropTypes)
            {
                throw new InvalidOperationException("Export requires ordinary single-module assembly references.");
            }

            var module = reference.Modules[0];
            if (module == null || module.SizeBytes <= 0 || module.SizeBytes > CompilerReferenceLimits.MaximumModuleBytes ||
                referenceBytes > CompilerReferenceLimits.MaximumClosureBytes - module.SizeBytes)
            {
                throw new InvalidDataException("Captured references exceed the export size limits.");
            }
            referenceBytes += module.SizeBytes;
            var path = Remap(module.Path, snapshot.ProjectDirectory, directory);
            using var stream = File.OpenRead(path);
            if (stream.Length != module.SizeBytes)
            { throw new InvalidDataException("A referenced binary changed size since verification."); }
            if (!string.Equals(Convert.ToHexString(SHA256.HashData(stream)), module.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException("A referenced binary changed since verification: " + module.Name);
            }

            references.Add(MetadataReference.CreateFromFile(path));
        }

        var outputKind = snapshot.Options.OutputKind switch
        {
            CompilerOutputKind.ConsoleApplication => OutputKind.ConsoleApplication,
            CompilerOutputKind.WindowsApplication => OutputKind.WindowsApplication,
            CompilerOutputKind.DynamicallyLinkedLibrary => OutputKind.DynamicallyLinkedLibrary,
            _ => throw new InvalidOperationException("The recorded compilation output kind is not supported by the exporter.")
        };
        var compilation = CSharpCompilation.Create(snapshot.AssemblyName, trees, references, new CSharpCompilationOptions(outputKind, checkOverflow: snapshot.Options.CheckOverflow, allowUnsafe: snapshot.Options.AllowUnsafe, usings: snapshot.Options.Usings, nullableContextOptions: (NullableContextOptions)snapshot.Options.NullableContext));
        if (compilation.GetDiagnostics(cancellationToken).Any(static diagnostic =>
        {
            global::SharpProof.Internal.InputValidation.Require(diagnostic, nameof(diagnostic));
            return diagnostic.Severity == DiagnosticSeverity.Error;
        }))
        {
            throw new InvalidOperationException("Recorded source and references could not be bound without compiler errors.");
        }

        return compilation;
    }

    internal static string Remap(string path, string oldDirectory, string newDirectory)
    {
        global::SharpProof.Internal.InputValidation.Require(oldDirectory, nameof(oldDirectory));
        global::SharpProof.Internal.InputValidation.Require(newDirectory, nameof(newDirectory));
        ArgumentException.ThrowIfNullOrEmpty(path);
        return Remap(path, oldDirectory, newDirectory, OperatingSystem.IsWindows());
    }

    internal static string Remap(string path, string oldDirectory, string newDirectory, bool isWindows)
    {
        global::SharpProof.Internal.InputValidation.Require(oldDirectory, nameof(oldDirectory));
        global::SharpProof.Internal.InputValidation.Require(newDirectory, nameof(newDirectory));
        ArgumentException.ThrowIfNullOrEmpty(path);
        var normalized = path.Replace('\\', '/');
        var old = oldDirectory.Replace('\\', '/').TrimEnd('/') + "/";
        var comparison = isWindows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (normalized.StartsWith(old, comparison))
        {
            var mapped = Path.GetFullPath(Path.Combine(newDirectory, normalized[old.Length..]));
            var root = Path.GetFullPath(newDirectory).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (mapped.StartsWith(root, comparison) && File.Exists(mapped))
            {
                return mapped;
            }

            throw new FileNotFoundException("A recorded project input is unavailable in the consumer project.", Path.GetFileName(path));
        }

        if (File.Exists(path))
        {
            return path;
        }

        const string marker = "/.nuget/packages/";
        var offset = normalized.IndexOf(marker, StringComparison.Ordinal);
        if (offset >= 0)
        {
            var packages = Environment.GetEnvironmentVariable("NUGET_PACKAGES") ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget", "packages");
            var mapped = Path.Combine(packages, normalized[(offset + marker.Length)..]);
            if (File.Exists(mapped))
            {
                return mapped;
            }
        }

        throw new FileNotFoundException("A recorded compiler input is unavailable. Export in the original canonical build workspace.", Path.GetFileName(path));
    }

    internal static string ModelLiteral(WorkerModelValue model, ITypeSymbol type)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(type);
        if (type.SpecialType == SpecialType.System_Boolean)
        {
            if (model.Kind != "Boolean" || !bool.TryParse(model.Value, out var boolean))
            {
                throw new InvalidDataException("Invalid Boolean replay value.");
            }

            return boolean ? "true" : "false";
        }

        if (!System.Numerics.BigInteger.TryParse(model.Value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var integer))
        {
            throw new InvalidDataException("The replay value is not an integral literal.");
        }

        if (model.Kind != "Integer")
        {
            throw new InvalidDataException("The replay kind does not match an integral parameter.");
        }

        var bounds = type.SpecialType switch
        {
            SpecialType.System_SByte => ((System.Numerics.BigInteger)sbyte.MinValue, (System.Numerics.BigInteger)sbyte.MaxValue),
            SpecialType.System_Byte => (byte.MinValue, (System.Numerics.BigInteger)byte.MaxValue),
            SpecialType.System_Int16 => (short.MinValue, (System.Numerics.BigInteger)short.MaxValue),
            SpecialType.System_UInt16 or SpecialType.System_Char => (ushort.MinValue, (System.Numerics.BigInteger)ushort.MaxValue),
            SpecialType.System_Int32 => (int.MinValue, (System.Numerics.BigInteger)int.MaxValue),
            SpecialType.System_UInt32 => (uint.MinValue, (System.Numerics.BigInteger)uint.MaxValue),
            SpecialType.System_Int64 => (long.MinValue, (System.Numerics.BigInteger)long.MaxValue),
            SpecialType.System_UInt64 => (ulong.MinValue, (System.Numerics.BigInteger)ulong.MaxValue),
            _ => throw new InvalidOperationException("Only scalar integral replay values can be exported.")
        };
        if (integer < bounds.Item1 || integer > bounds.Item2)
        {
            throw new InvalidDataException("Replay value exceeds the parameter's integral range.");
        }

        return "(" + ScalarTypeName(type) + ")(" + integer.ToString(CultureInfo.InvariantCulture) + (type.SpecialType == SpecialType.System_UInt64 ? "UL" : "L") + ")";
    }

    internal static bool IsContract(SemanticModel model, InvocationExpressionSyntax invocation, string method)
    {
        global::SharpProof.Internal.InputValidation.Require(model, nameof(model));
        global::SharpProof.Internal.InputValidation.Require(invocation, nameof(invocation));
        global::SharpProof.Internal.InputValidation.Require(method, nameof(method));
        var symbol = model.GetSymbolInfo(invocation).Symbol as IMethodSymbol;
        return symbol?.Name == method && SymbolEqualityComparer.Default.Equals(symbol.ContainingType,
            model.Compilation.GetTypeByMetadataName("SharpProof.Attributes.Contract")) && symbol.ContainingAssembly.Name == "SharpProof.Attributes";
    }

    internal static string ScalarTypeName(ITypeSymbol type)
    {
        ArgumentNullException.ThrowIfNull(type);
        return type.SpecialType switch
        {
            SpecialType.System_Boolean => "bool",
            SpecialType.System_SByte => "sbyte",
            SpecialType.System_Byte => "byte",
            SpecialType.System_Int16 => "short",
            SpecialType.System_UInt16 => "ushort",
            SpecialType.System_Char => "char",
            SpecialType.System_Int32 => "int",
            SpecialType.System_UInt32 => "uint",
            SpecialType.System_Int64 => "long",
            SpecialType.System_UInt64 => "ulong",
            _ => throw new InvalidOperationException("Only Boolean and integral scalar type names can be exported.")
        };
    }

    private static string ContainingTypeName(INamedTypeSymbol type)
    {
        var parts = new Stack<string>();
        for (var current = type; current != null; current = current.ContainingType)
        { parts.Push("@" + current.Name); }
        for (var current = type.ContainingNamespace; !current.IsGlobalNamespace; current = current.ContainingNamespace)
        { parts.Push("@" + current.Name); }
        return ConsumerAlias + "::" + string.Join(".", parts);
    }

    internal sealed class ScalarContractRewriter
    {
        private readonly SemanticModel _model;
        private readonly IMethodSymbol _method;
        private readonly HashSet<ISymbol> _unobservableParameters = new(SymbolEqualityComparer.Default);
        internal ScalarContractRewriter(SemanticModel model, IMethodSymbol method)
        {
            ArgumentNullException.ThrowIfNull(model);
            ArgumentNullException.ThrowIfNull(method);
            _model = model;
            _method = method;
        }
        internal string Rewrite(ExpressionSyntax expression)
        {
            ArgumentNullException.ThrowIfNull(expression);
            var body = expression.FirstAncestorOrSelf<MethodDeclarationSyntax>()?.Body ??
                throw new InvalidOperationException("Postcondition export requires a method body.");

            _unobservableParameters.Clear();
            _unobservableParameters.UnionWith(GetUnobservableStorage(_model.AnalyzeDataFlow(body)));
            // Parentheses and checked contexts have no operation of their own.
            // Roslyn retains the checked flag on the enclosed operators.
            while (expression is ParenthesizedExpressionSyntax or CheckedExpressionSyntax)
            {
                expression = expression is ParenthesizedExpressionSyntax parentheses
                    ? parentheses.Expression : ((CheckedExpressionSyntax)expression).Expression;
            }
            var operation = _model.GetOperation(expression) ?? throw new InvalidOperationException("Contract expression could not be bound.");
            return Translate(operation);
        }

        internal static IEnumerable<ISymbol> GetUnobservableStorage(DataFlowAnalysis? dataFlow)
        {
            if (dataFlow is not { Succeeded: true })
            {
                throw new InvalidOperationException("Parameter storage could not be analyzed for postcondition export.");
            }

            return dataFlow.WrittenInside.Concat(dataFlow.UnsafeAddressTaken);
        }

        private string Translate(IOperation operation)
        {
            switch (operation)
            {
                case IParameterReferenceOperation parameter when SymbolEqualityComparer.Default.Equals(parameter.Parameter.ContainingSymbol, _method):
                    if (_unobservableParameters.Contains(parameter.Parameter))
                    {
                        throw new InvalidOperationException("Postcondition export cannot observe an assigned parameter's exit value; only Contract.Old entry values can be replayed. No test was written.");
                    }

                    return "_argument" + parameter.Parameter.Ordinal.ToString(CultureInfo.InvariantCulture);
                case ILiteralOperation literal when literal.ConstantValue.HasValue && literal.Type != null && IsScalar(literal.Type):
                    return Constant(literal.ConstantValue.Value!, literal.Type);
                case IDefaultValueOperation { Type: { } type } when IsScalar(type):
                    return "default(" + ScalarTypeName(type) + ")";
                case IFieldReferenceOperation field when field.Field.HasConstantValue && IsScalar(field.Field.Type):
                    return Constant(field.Field.ConstantValue!, field.Field.Type);
                case IConversionOperation conversion when conversion.OperatorMethod == null && conversion.Type != null && IsScalar(conversion.Type):
                    return (conversion.IsChecked ? "checked" : "unchecked") + "((" + ScalarTypeName(conversion.Type) + ")(" + Translate(conversion.Operand) + "))";
                case IBinaryOperation binary when binary.OperatorMethod == null && binary.Syntax is BinaryExpressionSyntax syntax && binary.Type != null && IsScalar(binary.Type) && !binary.IsLifted:
                    return (binary.IsChecked ? "checked" : "unchecked") + "(" + Translate(binary.LeftOperand) + " " + syntax.OperatorToken.Text + " " + Translate(binary.RightOperand) + ")";
                case IUnaryOperation unary when unary.OperatorMethod == null && unary.Syntax is PrefixUnaryExpressionSyntax syntax && !unary.IsLifted:
                    return (unary.IsChecked ? "checked" : "unchecked") + "(" + syntax.OperatorToken.Text + "(" + Translate(unary.Operand) + "))";
                case IConditionalOperation conditional when conditional.WhenFalse != null:
                    return "(" + Translate(conditional.Condition) + " ? " + Translate(conditional.WhenTrue) + " : " + Translate(conditional.WhenFalse) + ")";
                case IInvocationOperation invocation when invocation.Syntax is InvocationExpressionSyntax syntax && IsContract(_model, syntax, "Result") && invocation.Arguments.Length == 0:
                    return "_sharpProofResult";
                case IInvocationOperation invocation when invocation.Syntax is InvocationExpressionSyntax syntax && IsContract(_model, syntax, "Old") && invocation.Arguments.Length == 1 && invocation.Arguments[0].Value is IParameterReferenceOperation parameter && SymbolEqualityComparer.Default.Equals(parameter.Parameter.ContainingSymbol, _method):
                    return "_argument" + parameter.Parameter.Ordinal.ToString(CultureInfo.InvariantCulture);
                default:
                    throw new InvalidOperationException("Postcondition export does not support operation " + operation.Kind + ". No test was written.");
            }
        }

        private static string Constant(object value, ITypeSymbol type)
        {
            global::SharpProof.Internal.InputValidation.Require(value, nameof(value));
            global::SharpProof.Internal.InputValidation.Require(type, nameof(type));
            return ModelLiteral(new WorkerModelValue { Kind = type.SpecialType == SpecialType.System_Boolean ? "Boolean" : "Integer", Value = value is char character ? ((int)character).ToString(CultureInfo.InvariantCulture) : Convert.ToString(value, CultureInfo.InvariantCulture)! }, type);
        }
    }
}
