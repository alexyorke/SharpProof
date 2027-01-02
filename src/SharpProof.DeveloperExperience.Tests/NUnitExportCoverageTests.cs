using System.Collections.Immutable;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using NUnit.Framework;
using SharpProof.Attributes;
using SharpProof.CompilerArtifact;
using SharpProof.Tool;
using SharpProof.Worker.Protocol;

namespace SharpProof.DeveloperExperience.Test;

[TestFixture]
[Parallelizable(ParallelScope.Children)]
public sealed class NUnitExportCoverageTests
{
    private const string DefaultSource =
        "using SharpProof.Attributes; public static class Api { public static int Run(int value) { Contract.Ensures(Contract.Result<int>() > value); return value; } }";

    [TestCase(false)]
    [TestCase(true)]
    public async Task TransitiveDependencyCannotShadowTestFrameworkTypes(bool package)
    {
        using var fixture = await ExportFixture.CreateAsync();
        var token = TestContext.CurrentContext.CancellationToken;
        await fixture.ExportAsync(token);
        var dependency = Directory.CreateDirectory(Path.Combine(fixture.Root, "Dependency")).FullName;
        var project = Path.Combine(dependency, "Dep.csproj");
        await File.WriteAllTextAsync(
            project,
            """
            <Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup></Project>
            """,
            token
        );
        await File.WriteAllTextAsync(Path.Combine(dependency, "Assert.cs"), "namespace NUnit.Framework { public class Assert {} }", token);
        var reference = new XElement("ProjectReference", new XAttribute("Include", project));
        if (package)
        {
            const string id = "SharpProof.Tests.ReplayFixture.TransitiveAssert";
            var pack = await ToolProcess.RunAsync(
                "dotnet",
                dependency,
                token,
                "pack",
                project,
                "-p:PackageId=" + id,
                "-p:PackageVersion=1.0.0",
                "-o",
                dependency
            );
            Assert.That(pack.ExitCode, Is.Zero, pack.Output);
            reference = new XElement("PackageReference", new XAttribute("Include", id), new XAttribute("Version", "1.0.0"));
        }
        await fixture.SaveProjectAsync(
            new XDocument(
                new XElement(
                    "Project",
                    new XAttribute("Sdk", "Microsoft.NET.Sdk"),
                    new XElement("PropertyGroup", new XElement("TargetFramework", "net8.0"), new XElement("AssemblyName", "ExportFixture")),
                    new XElement(
                        "ItemGroup",
                        reference,
                        new XElement(
                            "Reference",
                            new XAttribute("Include", "SharpProof.Attributes"),
                            new XElement("HintPath", typeof(Contract).Assembly.Location)
                        )
                    )
                )
            )
        );
        var result = await ToolProcess.RunAsync(
            "dotnet",
            fixture.Root,
            token,
            "build",
            Path.Combine(fixture.OutputPath, "SharpProof.Regression.csproj"),
            "--nologo",
            "-p:RestoreAdditionalProjectSources=" + dependency
        );

        Assert.That(result.ExitCode, Is.Zero, result.Output);
    }

    [Test]
    public async Task ReplayAvoidsDependencyRestoreIdentities()
    {
        using var fixture = await ExportFixture.CreateAsync();
        var project = XDocument.Parse(await File.ReadAllTextAsync(fixture.ProjectPath, TestContext.CurrentContext.CancellationToken));
        var assets = Path.Combine(fixture.Root, "project.assets.json");
        await File.WriteAllTextAsync(
            assets,
            """{"libraries":{"SharpProof.Regression/1.0.0":{"type":"project"}}}""",
            TestContext.CurrentContext.CancellationToken
        );
        project.Descendants("PropertyGroup").Single().Add(new XElement("ProjectAssetsFile", assets));
        await using (var output = File.Create(fixture.ProjectPath))
        {
            await project.SaveAsync(output, SaveOptions.None, TestContext.CurrentContext.CancellationToken);
        }
        await fixture.ExportAsync(TestContext.CurrentContext.CancellationToken);
        var replay = XDocument.Parse(
            await File.ReadAllTextAsync(
                Path.Combine(fixture.OutputPath, "SharpProof.Regression.csproj"),
                TestContext.CurrentContext.CancellationToken
            )
        );

        Assert.That(replay.Descendants("PackageId").Single().Value, Is.Not.EqualTo("SharpProof.Regression").IgnoreCase);
    }

    [Test]
    public async Task ReplayAvoidsExplicitRestoreIdentity()
    {
        using var fixture = await ExportFixture.CreateAsync();
        var project = XDocument.Parse(await File.ReadAllTextAsync(fixture.ProjectPath, TestContext.CurrentContext.CancellationToken));
        project.Descendants("PropertyGroup").Single().Add(new XElement("PackageId", "SharpProof.Regression"));
        await using (var output = File.Create(fixture.ProjectPath))
        {
            await project.SaveAsync(output, SaveOptions.None, TestContext.CurrentContext.CancellationToken);
        }
        await fixture.ExportAsync(TestContext.CurrentContext.CancellationToken);
        var replay = XDocument.Parse(
            await File.ReadAllTextAsync(
                Path.Combine(fixture.OutputPath, "SharpProof.Regression.csproj"),
                TestContext.CurrentContext.CancellationToken
            )
        );
        var id = replay.Descendants("PackageId").SingleOrDefault()?.Value ?? replay.Descendants("AssemblyName").Single().Value;

        Assert.That(id, Is.Not.EqualTo("SharpProof.Regression").IgnoreCase);
    }

    [Test]
    public async Task ReplayAvoidsDependencyAssemblyNames()
    {
        using var fixture = await ExportFixture.CreateAsync();
        var path = Path.Combine(fixture.Root, "SharpProof.Regression.dll");
        var library = CSharpCompilation.Create(
            "SharpProof.Regression",
            [CSharpSyntaxTree.ParseText("public class Dependency { }")],
            fixture.Compilation.References,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );

        Assert.That(library.Emit(path).Success, Is.True);

        var bytes = await File.ReadAllBytesAsync(path, TestContext.CurrentContext.CancellationToken);
        var reference = new CompilerReferenceSnapshot
        {
            Aliases = ["global"],
            Modules =
            [
                new()
                {
                    Path = path,
                    Name = Path.GetFileName(path),
                    SizeBytes = bytes.Length,
                    Sha256 = Convert.ToHexString(SHA256.HashData(bytes)),
                },
            ],
        };
        fixture.Snapshot = fixture.Snapshot with { References = fixture.Snapshot.References.Add(reference) };
        await fixture.ExportAsync(TestContext.CurrentContext.CancellationToken);
        var replay = XDocument.Parse(
            await File.ReadAllTextAsync(
                Path.Combine(fixture.OutputPath, "SharpProof.Regression.csproj"),
                TestContext.CurrentContext.CancellationToken
            )
        );

        Assert.That(replay.Descendants("AssemblyName").Single().Value, Is.Not.EqualTo("SharpProof.Regression").IgnoreCase);
    }

    [TestCase("SharpProof.Regression")]
    [TestCase("sharpproof.regression")]
    public async Task ReplayAssemblyIsDistinctFromTheConsumer(string assemblyName)
    {
        ArgumentException.ThrowIfNullOrEmpty(assemblyName);

        using var fixture = await ExportFixture.CreateAsync();
        var project = XDocument.Parse(await File.ReadAllTextAsync(fixture.ProjectPath, TestContext.CurrentContext.CancellationToken));
        project.Descendants("AssemblyName").Single().Value = assemblyName;
        await using (var output = File.Create(fixture.ProjectPath))
        {
            await project.SaveAsync(output, SaveOptions.None, TestContext.CurrentContext.CancellationToken);
        }
        fixture.Snapshot = fixture.Snapshot with { AssemblyName = assemblyName };
        await fixture.ExportAsync(TestContext.CurrentContext.CancellationToken);
        var replay = XDocument.Parse(
            await File.ReadAllTextAsync(
                Path.Combine(fixture.OutputPath, "SharpProof.Regression.csproj"),
                TestContext.CurrentContext.CancellationToken
            )
        );
        var actual = replay.Descendants("AssemblyName").SingleOrDefault()?.Value ?? "SharpProof.Regression";

        Assert.That(actual, Is.Not.EqualTo(assemblyName).IgnoreCase);
    }

    [TestCase("netstandard2.0", "net8.0", false)]
    [TestCase("netstandard2.1", "net8.0", true)]
    [TestCase("net8.0", "net8.0", false)]
    [TestCase("net9.0", "net9.0", true)]
    [TestCase("net10.0", "net10.0", false)]
    public async Task ExportProducesAnIndependentCompilableRegressionProject(
        string consumerFramework,
        string testFramework,
        bool checkOverflow
    )
    {
        ArgumentException.ThrowIfNullOrEmpty(consumerFramework);
        ArgumentException.ThrowIfNullOrEmpty(testFramework);

        using var fixture = await ExportFixture.CreateAsync(targetFramework: consumerFramework);
        fixture.Snapshot = fixture.Snapshot with { Options = fixture.Snapshot.Options with { CheckOverflow = checkOverflow } };
        await fixture.ExportAsync(TestContext.CurrentContext.CancellationToken);
        var source = await File.ReadAllTextAsync(
            Path.Combine(fixture.OutputPath, "Regression.cs"),
            TestContext.CurrentContext.CancellationToken
        );
        var project = XDocument.Parse(
            await File.ReadAllTextAsync(
                Path.Combine(fixture.OutputPath, "SharpProof.Regression.csproj"),
                TestContext.CurrentContext.CancellationToken
            )
        );
        var reference = project.Descendants("ProjectReference").Single();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(project.Root!.Attribute("Sdk")!.Value, Is.EqualTo("Microsoft.NET.Sdk"));
            Assert.That(project.Descendants("TargetFramework").Single().Value, Is.EqualTo(testFramework));
            Assert.That(project.Descendants("IsTestProject").Single().Value, Is.EqualTo("true"));
            Assert.That(project.Descendants("ManagePackageVersionsCentrally").Single().Value, Is.EqualTo("false"));
            Assert.That(reference.Attribute("Include")!.Value, Is.EqualTo("../Consumer/Consumer.csproj"));
            Assert.That(
                Path.GetFullPath(Path.Combine(fixture.OutputPath, reference.Attribute("Include")!.Value)),
                Is.EqualTo(fixture.ProjectPath)
            );
            Assert.That(
                reference.Attribute("AdditionalProperties")!.Value,
                Does.StartWith("SharpProofProfile=advisory;SharpProofVerify=false;DefineConstants=")
            );
            Assert.That(
                reference.Attribute("AdditionalProperties")!.Value,
                Does.Contain(";CheckForOverflowUnderflow=" + (checkOverflow ? "true" : "false"))
            );
            Assert.That(
                project
                    .Descendants("PackageReference")
                    .Select(static item => (item ?? throw new ArgumentNullException(nameof(item))).Attribute("Include")!.Value),
                Is.EquivalentTo(ImmutableArray.Create("Microsoft.NET.Test.Sdk", "NUnit", "NUnit3TestAdapter"))
            );
            Assert.That(source, Does.Contain("SharpProofConsumer::@Api.@Run(_argument0)"));
            Assert.That(source, Does.Contain(checkOverflow ? "Assert.That(checked(" : "Assert.That(unchecked("));
            Assert.That(source, Does.Not.Contain("Contract.Result").And.Not.Contain("Contract.Ensures"));
            Assert.That(Directory.GetDirectories(fixture.Root, ".sharpproof-export-*"), Is.Empty);
        }

        var compilation = await CompileReplayAsync(fixture, CSharpSyntaxTree.ParseText(source));
        AssertNoCompilerErrors(compilation);
    }

    [Test]
    public async Task ReplayHostWithInheritedGlobalUsingsHasAModernLanguage()
    {
        using var fixture = await ExportFixture.CreateAsync();
        fixture.Snapshot = fixture.Snapshot with { SyntaxTrees = [fixture.Snapshot.SyntaxTrees[0] with { LanguageVersion = "CSharp7_3" }] };
        await fixture.ExportAsync(TestContext.CurrentContext.CancellationToken);
        var project = XDocument.Parse(
            await File.ReadAllTextAsync(
                Path.Combine(fixture.OutputPath, "SharpProof.Regression.csproj"),
                TestContext.CurrentContext.CancellationToken
            )
        );
        var generatedLanguage = project.Descendants("LangVersion").Single().Value;

        Assert.That(LanguageVersionFacts.TryParse(generatedLanguage, out var version), Is.True);
        Assert.That(version, Is.GreaterThanOrEqualTo(LanguageVersion.CSharp10));
        Assert.That(
            project.Descendants("ProjectReference").Single().Attribute("AdditionalProperties")!.Value,
            Does.Contain("LangVersion=7.3")
        );
    }

    [Test]
    public async Task ReplayProjectSupportsGeneratedLocalsForOlderConsumers()
    {
        using var fixture = await ExportFixture.CreateAsync(targetFramework: "net48");
        fixture.Snapshot = fixture.Snapshot with { SyntaxTrees = [fixture.Snapshot.SyntaxTrees[0] with { LanguageVersion = "CSharp2" }] };
        await fixture.ExportAsync(TestContext.CurrentContext.CancellationToken);
        var project = XDocument.Parse(
            await File.ReadAllTextAsync(
                Path.Combine(fixture.OutputPath, "SharpProof.Regression.csproj"),
                TestContext.CurrentContext.CancellationToken
            )
        );
        var generatedLanguage = project.Descendants("LangVersion").Single().Value;

        Assert.That(LanguageVersionFacts.TryParse(generatedLanguage, out var version), Is.True);
        Assert.That(version, Is.GreaterThanOrEqualTo(LanguageVersion.CSharp3));
        Assert.That(
            project.Descendants("ProjectReference").Single().Attribute("AdditionalProperties")!.Value,
            Does.Contain("LangVersion=2")
        );
    }

    [Test]
    public async Task ReplayProjectCanCompileTheRecordedLanguageOnFramework()
    {
        using var fixture = await ExportFixture.CreateAsync(
            DefaultSource.Replace(">() > value", ">() >>> 1 > value", StringComparison.Ordinal),
            targetFramework: "net48"
        );
        await fixture.ExportAsync(TestContext.CurrentContext.CancellationToken);
        var project = XDocument.Parse(
            await File.ReadAllTextAsync(
                Path.Combine(fixture.OutputPath, "SharpProof.Regression.csproj"),
                TestContext.CurrentContext.CancellationToken
            )
        );

        Assert.That(project.Descendants("LangVersion").SingleOrDefault()?.Value, Is.EqualTo("13.0"));
    }

    [Test]
    public async Task ConsumerVarTypeCannotConvertReplayInputsOrResults()
    {
        using var fixture = await ExportFixture.CreateAsync(
            DefaultSource
                + """
                 public struct @var {
                     public static implicit operator @var(int x) => default;
                     public static implicit operator int(@var x) => 42;
                 }
                """
        );
        var token = TestContext.CurrentContext.CancellationToken;
        await fixture.ExportAsync(token);
        var source = await File.ReadAllTextAsync(Path.Combine(fixture.OutputPath, "Regression.cs"), token);
        var tree = CSharpSyntaxTree.ParseText(source);
        var consumer = await CompileReplayAsync(fixture, tree);
        AssertNoCompilerErrors(consumer);
        var model = consumer.GetSemanticModel(tree);
        var locals = (await tree.GetRootAsync(token)).DescendantNodes().OfType<VariableDeclarationSyntax>();

        Assert.That(
            locals.Select(local => model.GetTypeInfo(local.Type, token).Type!.SpecialType),
            Is.EqualTo(new[] { SpecialType.System_Int32, SpecialType.System_Int32 })
        );
    }

    [TestCase("public class NUnit { }")]
    [TestCase("namespace NUnit { public class Framework { } }")]
    [TestCase("namespace NUnit.Framework { public class Assert { } }")]
    public async Task ConsumerNamesCannotCollideWithFrameworkReferences(string declaration)
    {
        ArgumentNullException.ThrowIfNull(declaration);

        using var fixture = await ExportFixture.CreateAsync(DefaultSource + " " + declaration);
        var token = TestContext.CurrentContext.CancellationToken;
        await fixture.ExportAsync(token);
        var generated = await File.ReadAllTextAsync(Path.Combine(fixture.OutputPath, "Regression.cs"), token);
        AssertNoCompilerErrors(await CompileReplayAsync(fixture, CSharpSyntaxTree.ParseText(generated)));
    }

    internal static async Task<CSharpCompilation> CompileReplayAsync(ExportFixture fixture, SyntaxTree tree)
    {
        ArgumentNullException.ThrowIfNull(fixture);
        ArgumentNullException.ThrowIfNull(tree);
        var projectText = await File.ReadAllTextAsync(Path.Combine(fixture.OutputPath, "SharpProof.Regression.csproj"), TestContext.CurrentContext.CancellationToken);
        var project = XDocument.Parse(projectText);
        var alias = project.Descendants("ProjectReference").Single().Attribute("Aliases")!.Value;
        var reference = fixture.Compilation.ToMetadataReference(aliases: [alias]);
        return CSharpCompilation.Create(
            "Replay",
            [tree],
            fixture.Compilation.References.Append(reference).Append(MetadataReference.CreateFromFile(typeof(Assert).Assembly.Location)),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
    }

    [Test]
    public async Task ConsumerNamesCannotReplaceTheGeneratedFrameworkAssertions()
    {
        using var fixture = await ExportFixture.CreateAsync(
            DefaultSource
                + """
                 public static class Assert { public static void That(bool actual, object expected, string message) { } }
                 public static class Is { public static object True => null; }
                 public sealed class TestAttribute : System.Attribute { }
                 public sealed class TestFixtureAttribute : System.Attribute { }
                """
        );
        var token = TestContext.CurrentContext.CancellationToken;
        await fixture.ExportAsync(token);
        var source = await File.ReadAllTextAsync(Path.Combine(fixture.OutputPath, "Regression.cs"), token);
        var tree = CSharpSyntaxTree.ParseText(source);
        var compilation = await CompileReplayAsync(fixture, tree);
        AssertNoCompilerErrors(compilation);
        var model = compilation.GetSemanticModel(tree);
        var call = (await tree.GetRootAsync(token))
            .DescendantNodes()
            .OfType<InvocationExpressionSyntax>()
            .Single(static invocation => invocation.Expression.ToString().EndsWith("Assert.That", StringComparison.Ordinal));

        Assert.That(model.GetSymbolInfo(call, token).Symbol!.ContainingType.ToDisplayString(), Is.EqualTo("NUnit.Framework.Assert"));
        Assert.That(source, Does.Contain("global::NUnit.Framework.Is.True"));
        Assert.That(source, Does.Contain("[global::NUnit.Framework.Test]"));
    }

    [Test]
    public async Task ExportEscapesNamespaceTypeMethodAndBooleanInputs()
    {
        const string source =
            "using SharpProof.Attributes; namespace @event { public class @class { public class @struct { public static bool @switch(bool value) { Contract.Ensures(!Contract.Result<bool>() == (value ? true : false)); return value; } } } }";
        using var fixture = await ExportFixture.CreateAsync(source, methodName: "switch");
        fixture.Result = fixture.Result with
        {
            Model =
            [
                new()
                {
                    Variable = "parameter:0",
                    Kind = "Boolean",
                    Value = "true",
                },
            ],
        };
        await fixture.ExportAsync(TestContext.CurrentContext.CancellationToken);
        var generated = await File.ReadAllTextAsync(
            Path.Combine(fixture.OutputPath, "Regression.cs"),
            TestContext.CurrentContext.CancellationToken
        );

        Assert.That(
            generated,
            Does.Contain("bool _argument0 = true;").And.Contain("SharpProofConsumer::@event.@class.@struct.@switch(_argument0)")
        );
        AssertNoCompilerErrors(await CompileReplayAsync(fixture, CSharpSyntaxTree.ParseText(generated)));
    }

    [Test]
    public async Task ParameterlessRegressionStillCallsAndChecksTheOriginalMethod()
    {
        using var fixture = await ExportFixture.CreateAsync(
            "using SharpProof.Attributes; public static class Api { public static int Run() { Contract.Ensures(Contract.Result<int>() > 0); return 0; } }"
        );
        await fixture.ExportAsync(TestContext.CurrentContext.CancellationToken);
        var generated = await File.ReadAllTextAsync(
            Path.Combine(fixture.OutputPath, "Regression.cs"),
            TestContext.CurrentContext.CancellationToken
        );

        Assert.That(generated, Does.Contain("SharpProofConsumer::@Api.@Run()").And.Not.Contain("_argument"));
        AssertNoCompilerErrors(await CompileReplayAsync(fixture, CSharpSyntaxTree.ParseText(generated)));
    }

    [Test]
    public async Task ProjectReferencesTreatMsBuildMetacharactersAsLiteralPathCharacters()
    {
        using var fixture = await ExportFixture.CreateAsync(projectDirectoryName: "Consumer;With%3B$(Missing)@(Items)' spaces");
        await fixture.ExportAsync(TestContext.CurrentContext.CancellationToken);
        var projectPath = Path.Combine(fixture.OutputPath, "SharpProof.Regression.csproj");
        var project = XDocument.Parse(await File.ReadAllTextAsync(projectPath, TestContext.CurrentContext.CancellationToken));
        var include = project.Descendants("ProjectReference").Single().Attribute("Include")!.Value;

        Assert.That(include, Is.EqualTo("../Consumer%3BWith%253B%24%28Missing%29%40%28Items%29%27 spaces/Consumer.csproj"));

        var evaluation = await ToolProcess.RunAsync(
            "dotnet",
            fixture.Root,
            TestContext.CurrentContext.CancellationToken,
            "msbuild",
            projectPath,
            "-nologo",
            "-getItem:ProjectReference"
        );

        Assert.That(evaluation.ExitCode, Is.Zero, evaluation.Output);

        using var document = JsonDocument.Parse(evaluation.Output);
        var references = document.RootElement.GetProperty("Items").GetProperty("ProjectReference");

        Assert.That(references.GetArrayLength(), Is.EqualTo(1));
        Assert.That(references[0].GetProperty("FullPath").GetString(), Is.EqualTo(fixture.ProjectPath));
        Assert.That(
            references[0].GetProperty("Identity").GetString(),
            Is.EqualTo(Path.GetRelativePath(fixture.OutputPath, fixture.ProjectPath).Replace(Path.DirectorySeparatorChar, '/'))
        );
    }

    [TestCase("directory")]
    [TestCase("file")]
    public async Task ExistingOutputIsPreserved(string kind)
    {
        ArgumentException.ThrowIfNullOrEmpty(kind);

        using var fixture = await ExportFixture.CreateAsync();
        if (kind == "directory")
        {
            Directory.CreateDirectory(fixture.OutputPath);
            await File.WriteAllTextAsync(
                Path.Combine(fixture.OutputPath, "keep.txt"),
                "keep",
                TestContext.CurrentContext.CancellationToken
            );
        }
        else
        {
            await File.WriteAllTextAsync(fixture.OutputPath, "keep", TestContext.CurrentContext.CancellationToken);
        }

        await Assert.ThatAsync(
            async () => await fixture.ExportAsync(TestContext.CurrentContext.CancellationToken),
            Throws.TypeOf<IOException>()
        );
        Assert.That(
            await File.ReadAllTextAsync(
                kind == "directory" ? Path.Combine(fixture.OutputPath, "keep.txt") : fixture.OutputPath,
                TestContext.CurrentContext.CancellationToken
            ),
            Is.EqualTo("keep")
        );
    }

    [Test]
    public async Task MissingProjectAndClaimAreRejectedBeforeEvaluation()
    {
        using var fixture = await ExportFixture.CreateAsync();

        await Assert.ThatAsync(
            async () =>
                await NUnitExporter.ExportAsync(
                    Path.Combine(fixture.Root, "missing.csproj"),
                    fixture.Evidence,
                    fixture.Claim.ClaimId,
                    fixture.OutputPath,
                    TestContext.CurrentContext.CancellationToken
                ),
            Throws.TypeOf<ArgumentException>()
        );
        fixture.Response.Manifest.Claims = [];

        await Assert.ThatAsync(
            async () => await fixture.ExportAsync(TestContext.CurrentContext.CancellationToken),
            Throws.TypeOf<ArgumentException>()
        );
        Assert.That(Directory.Exists(fixture.OutputPath), Is.False);
    }

    [TestCase("outcome")]
    [TestCase("kind")]
    [TestCase("companion")]
    [TestCase("attribute")]
    [TestCase("vacuity")]
    public async Task OnlyDirectNonvacuousRefutationsCanBeExported(string unsupported)
    {
        ArgumentException.ThrowIfNullOrEmpty(unsupported);

        using var fixture = await ExportFixture.CreateAsync();
        switch (unsupported)
        {
            case "outcome":
                fixture.Result = fixture.Result with { Outcome = WorkerClaimOutcome.Unknown };
                break;
            case "kind":
                fixture.Claim = fixture.Claim with { Kind = WorkerClaimKind.Effect };
                break;
            case "companion":
                fixture.Claim = fixture.Claim with { Evidence = WorkerClaimEvidence.CompanionClause };
                break;
            case "attribute":
                fixture.Claim = fixture.Claim with { Evidence = WorkerClaimEvidence.ReturnAttribute };
                break;
            case "vacuity":
                fixture.Result = fixture.Result with { Vacuity = WorkerVacuityKind.ContradictoryPreconditions };
                break;
        }

        await AssertExportRejectedAsync<InvalidOperationException>(fixture, "Only replayed direct scalar");
    }

    [Test]
    public async Task InvalidProjectEvaluationIsReportedWithoutAnOutputDirectory()
    {
        using var fixture = await ExportFixture.CreateAsync();
        await File.WriteAllTextAsync(fixture.ProjectPath, "<Project><broken>", TestContext.CurrentContext.CancellationToken);
        await AssertExportRejectedAsync<InvalidOperationException>(fixture, "could not be evaluated");
    }

    [TestCase("assembly")]
    [TestCase("framework")]
    [TestCase("multitarget")]
    public async Task ProjectEvaluationMustMatchTheCapturedSingleTarget(string mismatch)
    {
        ArgumentException.ThrowIfNullOrEmpty(mismatch);

        using var fixture = await ExportFixture.CreateAsync();
        var project = XDocument.Parse(await File.ReadAllTextAsync(fixture.ProjectPath, TestContext.CurrentContext.CancellationToken));
        project
            .Descendants(
                mismatch switch
                {
                    "assembly" => "AssemblyName",
                    "framework" => "TargetFramework",
                    _ => "TargetFrameworks",
                }
            )
            .Single()
            .Value = mismatch switch
        {
            "assembly" => "AnotherAssembly",
            "framework" => "net9.0",
            _ => "net8.0;net9.0",
        };
        await using (var output = File.Create(fixture.ProjectPath))
        {
            await project.SaveAsync(output, SaveOptions.None, TestContext.CurrentContext.CancellationToken);
        }
        await AssertExportRejectedAsync<InvalidOperationException>(fixture, "matching single-target");
    }

    [TestCase("options")]
    [TestCase("trees")]
    [TestCase("references")]
    [TestCase("empty")]
    public async Task CapturedCompilationMustContainItsRequiredInputs(string missing)
    {
        ArgumentException.ThrowIfNullOrEmpty(missing);

        using var fixture = await ExportFixture.CreateAsync();
        fixture.Snapshot = missing switch
        {
            "options" => fixture.Snapshot with { Options = null! },
            "trees" => fixture.Snapshot with { SyntaxTrees = default },
            "references" => fixture.Snapshot with { References = default },
            _ => fixture.Snapshot with { SyntaxTrees = [] },
        };
        await AssertExportRejectedAsync<InvalidDataException>(fixture, "captured source, compiler options");
    }

    [TestCase("null")]
    [TestCase("negative")]
    [TestCase("oversized")]
    public async Task InvalidSourceMetadataIsRejectedBeforeReading(string shape)
    {
        ArgumentException.ThrowIfNullOrEmpty(shape);

        using var fixture = await ExportFixture.CreateAsync();
        fixture.Snapshot = fixture.Snapshot with
        {
            SyntaxTrees =
            [
                shape == "null"
                    ? null!
                    : fixture.Snapshot.SyntaxTrees[0] with
                    {
                        TextLength = shape == "negative" ? -1 : CompilerManifestArtifactFile.MaximumBytes + 1,
                    },
            ],
        };
        await AssertExportRejectedAsync<InvalidDataException>(fixture, "source metadata exceeds");
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task ChangedSourceNeverProducesAReplay(bool larger)
    {
        using var fixture = await ExportFixture.CreateAsync();
        await File.WriteAllTextAsync(
            fixture.SourcePath,
            larger
                ? new string(' ', DefaultSource.Length * 5)
                : DefaultSource.Replace("return value", "return false", StringComparison.Ordinal),
            TestContext.CurrentContext.CancellationToken
        );
        await AssertExportRejectedAsync<InvalidDataException>(fixture, larger ? "Source size changed" : "Source changed");
    }

    [TestCase("language")]
    [TestCase("script")]
    public async Task UnsupportedRecordedParseModesAreRejected(string mode)
    {
        ArgumentException.ThrowIfNullOrEmpty(mode);

        using var fixture = await ExportFixture.CreateAsync();
        fixture.Snapshot = fixture.Snapshot with
        {
            SyntaxTrees =
            [
                fixture.Snapshot.SyntaxTrees[0] with
                {
                    LanguageVersion = mode == "language" ? "FutureLanguage" : "CSharp13",
                    Kind = mode == "script" ? "Script" : "Regular",
                },
            ],
        };
        await AssertExportRejectedAsync<InvalidOperationException>(fixture, "recorded source parse mode");
    }

    [TestCase("count")]
    [TestCase("null")]
    [TestCase("modules")]
    [TestCase("aliases")]
    [TestCase("multimodule")]
    [TestCase("extern")]
    [TestCase("interop")]
    [TestCase("nullmodule")]
    [TestCase("zero")]
    [TestCase("oversized")]
    [TestCase("size")]
    [TestCase("digest")]
    public async Task ChangedOrUnsupportedReferenceClosuresNeverProduceAReplay(string shape)
    {
        ArgumentException.ThrowIfNullOrEmpty(shape);

        using var fixture = await ExportFixture.CreateAsync();
        var reference = fixture.Snapshot.References[0];
        var module = reference.Modules[0];
        var changed = shape switch
        {
            "null" => null!,
            "modules" => reference with { Modules = default },
            "aliases" => reference with { Aliases = default },
            "multimodule" => reference with { Modules = [module, module] },
            "extern" => reference with { Aliases = ["custom"] },
            "interop" => reference with { EmbedInteropTypes = true },
            "nullmodule" => reference with { Modules = [null!] },
            "zero" => reference with { Modules = [module with { SizeBytes = 0 }] },
            "oversized" => reference with { Modules = [module with { SizeBytes = (long)CompilerReferenceLimits.MaximumModuleBytes + 1 }] },
            "size" => reference with { Modules = [module with { SizeBytes = module.SizeBytes + 1 }] },
            "digest" => reference with { Modules = [module with { Sha256 = new string('0', 64) }] },
            _ => reference,
        };
        fixture.Snapshot = fixture.Snapshot with
        {
            References =
                shape == "count"
                    ? Enumerable.Repeat(reference, CompilerReferenceLimits.MaximumModuleCount + 1).ToImmutableArray()
                    : [changed],
        };
        var message = shape switch
        {
            "count" => "Too many captured references",
            "null" or "modules" or "aliases" => "Invalid captured reference metadata",
            "multimodule" or "extern" or "interop" => "ordinary single-module",
            "nullmodule" or "zero" or "oversized" => "export size limits",
            "size" => "changed size",
            _ => "changed since verification",
        };
        if (shape is "multimodule" or "extern" or "interop")
        {
            await AssertExportRejectedAsync<InvalidOperationException>(fixture, message);
        }
        else
        {
            await AssertExportRejectedAsync<InvalidDataException>(fixture, message);
        }
    }

    [Test]
    public async Task CompilerBindingErrorsAreNotExported()
    {
        using var fixture = await ExportFixture.CreateAsync(
            DefaultSource.Replace("return value", "return missing", StringComparison.Ordinal)
        );
        await AssertExportRejectedAsync<InvalidOperationException>(fixture, "without compiler errors");
    }

    [Test]
    public async Task CallableIdentityAndClauseSpanMustStillMatch()
    {
        using var fixture = await ExportFixture.CreateAsync();
        var original = fixture.Claim;
        fixture.Claim = original with { CallableId = "M:Missing.Run(System.Int32)" };
        await AssertExportRejectedAsync<InvalidOperationException>(fixture, "uniquely matched");
        fixture.Claim = original with { Location = original.Location with { Start = original.Location.Start + 1 } };
        await AssertExportRejectedAsync<InvalidOperationException>(fixture, "source span");
    }

    [TestCase("public class Api { public int Run(int value) { Contract.Ensures(value > 0); return value; } }")]
    [TestCase("public static class Api { public static int Run<T>(int value) { Contract.Ensures(value > 0); return value; } }")]
    [TestCase(
        "public static class Api { public static async System.Threading.Tasks.Task<int> Run(int value) { Contract.Ensures(value > 0); await System.Threading.Tasks.Task.Yield(); return value; } }"
    )]
    [TestCase("public static class Api { private static int Run(int value) { Contract.Ensures(value > 0); return value; } }")]
    [TestCase("public static class Api { public static void Run(int value) { Contract.Ensures(value > 0); } }")]
    [TestCase("public static class Api { public static int Run(ref int value) { Contract.Ensures(value > 0); return value; } }")]
    [TestCase("public static class Api { public static int Run(string value) { Contract.Ensures(value != null); return 0; } }")]
    [TestCase("internal static class Api { public static int Run(int value) { Contract.Ensures(value > 0); return value; } }")]
    [TestCase("public static class Api<T> { public static int Run(int value) { Contract.Ensures(value > 0); return value; } }")]
    [TestCase(
        "public static class Outer { internal static class Api { public static int Run(int value) { Contract.Ensures(value > 0); return value; } } }"
    )]
    [TestCase(
        "public static class Api { [System.Runtime.InteropServices.UnmanagedCallersOnly] public static int Run(int value) { Contract.Ensures(value > 0); return value; } }"
    )]
    [TestCase(
        "public static class Api { [System.Obsolete(\"obsolete\", true)] public static int Run(int value) { Contract.Ensures(value > 0); return value; } }"
    )]
    [TestCase(
        "public static class Api { public static int Run(int value) { Contract.Ensures(value > 0); return value; } [System.Runtime.CompilerServices.OverloadResolutionPriority(1)] public static int Run(long value) => 1; }"
    )]
    [TestCase(
        "[assembly: System.Runtime.CompilerServices.InternalsVisibleTo(\"Other.Assembly\")] internal static class Api { internal static int Run(int value) { Contract.Ensures(value > 0); return value; } }"
    )]
    public async Task UnobservableCallableShapesAreRejected(string declaration)
    {
        ArgumentException.ThrowIfNullOrEmpty(declaration);

        using var fixture = await ExportFixture.CreateAsync("using SharpProof.Attributes; " + declaration);
        await AssertExportRejectedAsync<InvalidOperationException>(fixture, "public nongeneric synchronous static");
    }

    [Test]
    public async Task InternalCallableVisibleToReplayAssemblyCanBeExported()
    {
        const string source =
            "using SharpProof.Attributes; "
            + "[assembly: System.Runtime.CompilerServices.InternalsVisibleTo(\"SharpProof.Regression\")] "
            + "internal static class Api { internal static int Run(int value) { Contract.Ensures(Contract.Result<int>() > value); return value; } }";
        using var fixture = await ExportFixture.CreateAsync(source);
        await fixture.ExportAsync(TestContext.CurrentContext.CancellationToken);
        var generated = await File.ReadAllTextAsync(
            Path.Combine(fixture.OutputPath, "Regression.cs"),
            TestContext.CurrentContext.CancellationToken
        );

        Assert.That(generated, Does.Contain("SharpProofConsumer::@Api.@Run(_argument0)"));
        var projectText = await File.ReadAllTextAsync(
            Path.Combine(fixture.OutputPath, "SharpProof.Regression.csproj"),
            TestContext.CurrentContext.CancellationToken
        );
        var project = XDocument.Parse(projectText);
        var alias = project.Descendants("ProjectReference").Single().Attribute("Aliases")!.Value;
        var compilation = CSharpCompilation.Create(
            "SharpProof.Regression",
            [CSharpSyntaxTree.ParseText(generated)],
            fixture
                .Compilation.References.Append(fixture.Compilation.ToMetadataReference(aliases: [alias]))
                .Append(MetadataReference.CreateFromFile(typeof(Assert).Assembly.Location)),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        AssertNoCompilerErrors(compilation);
    }

    [Test]
    public async Task BodylessAndAmbiguousPartialDeclarationsCannotBeExported()
    {
        using var expressionBody = await ExportFixture.CreateAsync(
            "public static class Api { public static int Run(int value) => value; }"
        );
        await AssertExportRejectedAsync<InvalidOperationException>(expressionBody, "source span");
        using var partial = await ExportFixture.CreateAsync(
            "using SharpProof.Attributes; public static partial class Api { public static partial int Run(int value); public static partial int Run(int value) { Contract.Ensures(value > 0); return value; } }"
        );
        await AssertExportRejectedAsync<InvalidOperationException>(partial, "uniquely matched");
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task EveryInputNeedsExactlyOneReplayValue(bool duplicate)
    {
        using var fixture = await ExportFixture.CreateAsync();
        fixture.Result = fixture.Result with { Model = duplicate ? [fixture.Result.Model[0], fixture.Result.Model[0]] : [] };
        await AssertExportRejectedAsync<InvalidDataException>(fixture, "exactly one value for every input");
    }

    [Test]
    public async Task UnsupportedRuntimesAndMissingOutputParentsLeaveNoFiles()
    {
        using var unsupported = await ExportFixture.CreateAsync(targetFramework: "netcoreapp3.1");
        await AssertExportRejectedAsync<InvalidOperationException>(unsupported, "Other test runtimes are not qualified");
        using var missingParent = await ExportFixture.CreateAsync();
        missingParent.OutputPath = Path.Combine(missingParent.Root, "missing", "Regression");
        await AssertExportRejectedAsync<IOException>(missingParent, "parent directory must already exist");
    }

    [Test]
    public async Task CanceledExportDoesNotEvaluateTheConsumerOrWriteOutput()
    {
        using var fixture = await ExportFixture.CreateAsync();
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();

        await Assert.ThatAsync(async () => await fixture.ExportAsync(cancellation.Token), Throws.TypeOf<OperationCanceledException>());
        Assert.That(Directory.Exists(fixture.OutputPath), Is.False);
        Assert.That(Directory.GetDirectories(fixture.Root, ".sharpproof-export-*"), Is.Empty);
    }

    [Test]
    public async Task PublicationFailureRemovesTheCompletedTemporaryProject()
    {
        using var fixture = await ExportFixture.CreateAsync();
        fixture.OutputPath = Path.Combine(fixture.Root, new string('x', 300));

        await Assert.ThatAsync(
            async () => await fixture.ExportAsync(TestContext.CurrentContext.CancellationToken),
            Throws.TypeOf<PathTooLongException>()
        );
        Assert.That(Directory.GetDirectories(fixture.Root, ".sharpproof-export-*"), Is.Empty);
        Assert.That(Directory.GetFiles(fixture.Root, "Regression.cs", SearchOption.AllDirectories), Is.Empty);
        Assert.That(File.Exists(fixture.SourcePath), Is.True);
    }

    [TestCase(SpecialType.System_Boolean, "Boolean", "TRUE", "true")]
    [TestCase(SpecialType.System_SByte, "Integer", "-128", "(sbyte)(-128L)")]
    [TestCase(SpecialType.System_Byte, "Integer", "255", "(byte)(255L)")]
    [TestCase(SpecialType.System_Int16, "Integer", "-32768", "(short)(-32768L)")]
    [TestCase(SpecialType.System_UInt16, "Integer", "65535", "(ushort)(65535L)")]
    [TestCase(SpecialType.System_Char, "Integer", "65535", "(char)(65535L)")]
    [TestCase(SpecialType.System_Int32, "Integer", "-2147483648", "(int)(-2147483648L)")]
    [TestCase(SpecialType.System_UInt32, "Integer", "4294967295", "(uint)(4294967295L)")]
    [TestCase(SpecialType.System_Int64, "Integer", "-9223372036854775808", "(long)(-9223372036854775808L)")]
    [TestCase(SpecialType.System_UInt64, "Integer", "18446744073709551615", "(ulong)(18446744073709551615UL)")]
    public async Task ScalarModelLiteralsRetainTheirExactTypeAndValue(SpecialType type, string kind, string value, string expected)
    {
        ArgumentException.ThrowIfNullOrEmpty(kind);
        ArgumentException.ThrowIfNullOrEmpty(value);
        ArgumentException.ThrowIfNullOrEmpty(expected);

        var compilation = CompanionScaffoldingTests.Compilation("public static class Values { }");
        var symbol = compilation.GetSpecialType(type);

        Assert.That(NUnitExporter.IsScalar(symbol), Is.True);

        var literal = NUnitExporter.ModelLiteral(new() { Kind = kind, Value = value }, symbol);

        Assert.That(literal, Is.EqualTo(expected));
        AssertNoCompilerErrors(
            compilation.AddSyntaxTrees(
                CSharpSyntaxTree.ParseText("public static class Literal { public static object Get() => " + literal + "; }")
            )
        );
    }

    [TestCase(SpecialType.System_Boolean, "Integer", "1")]
    [TestCase(SpecialType.System_Boolean, "Boolean", "not-bool")]
    [TestCase(SpecialType.System_Int32, "Integer", "1.5")]
    [TestCase(SpecialType.System_Int32, "Boolean", "1")]
    [TestCase(SpecialType.System_Byte, "Integer", "-1")]
    [TestCase(SpecialType.System_Byte, "Integer", "256")]
    [TestCase(SpecialType.System_UInt64, "Integer", "18446744073709551616")]
    public async Task InvalidReplayLiteralsCannotBeInterpolatedAsSource(SpecialType type, string kind, string value)
    {
        ArgumentException.ThrowIfNullOrEmpty(kind);
        ArgumentException.ThrowIfNullOrEmpty(value);

        var compilation = CompanionScaffoldingTests.Compilation("public static class Values { }");

        Assert.Throws<InvalidDataException>(
            new Action(() =>
            {
                _ = NUnitExporter.ModelLiteral(new() { Kind = kind, Value = value }, compilation.GetSpecialType(type));
            })
        );
    }

    [Test]
    public async Task NonScalarTypesCannotUseIntegralReplayLiterals()
    {
        var compilation = CompanionScaffoldingTests.Compilation("public static class Values { }");
        var type = compilation.GetSpecialType(SpecialType.System_String);

        Assert.That(NUnitExporter.IsScalar(type), Is.False);
        Assert.Throws<InvalidOperationException>(
            new Action(() =>
            {
                _ = NUnitExporter.ModelLiteral(new() { Kind = "Integer", Value = "1" }, type);
            })
        );
        Assert.Throws<InvalidOperationException>(
            new Action(() =>
            {
                _ = NUnitExporter.ScalarTypeName(type);
            })
        );
        Assert.That(NUnitExporter.ScalarTypeName(compilation.GetSpecialType(SpecialType.System_Boolean)), Is.EqualTo("bool"));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task ExportedRegressionRetainsRecordedSymbolsAcrossBuildConfigurations(bool customSymbols)
    {
        var directive = customSymbols ? "TRACE && AUDIT_REPLAY" : "!DEBUG";
        var source =
            "using SharpProof.Attributes; public static class Api { public static int Run(int value) { Contract.Ensures(Contract.Result<int>() > 0);\n#if "
            + directive
            + "\nreturn value;\n#else\nreturn 1;\n#endif\n} }";
        using var fixture = await ExportFixture.CreateAsync(source, targetFramework: "net10.0");
        if (customSymbols)
        {
            fixture.Snapshot = fixture.Snapshot with
            {
                SyntaxTrees = [fixture.Snapshot.SyntaxTrees[0] with { PreprocessorSymbols = ["TRACE", "AUDIT_REPLAY"] }],
            };
        }
        await fixture.ExportAsync(TestContext.CurrentContext.CancellationToken);
        var consumer = new XDocument(
            new XElement(
                "Project",
                new XAttribute("Sdk", "Microsoft.NET.Sdk"),
                new XElement("PropertyGroup", new XElement("TargetFramework", "net10.0"), new XElement("AssemblyName", "ExportFixture")),
                new XElement(
                    "ItemGroup",
                    new XElement(
                        "Reference",
                        new XAttribute("Include", "SharpProof.Attributes"),
                        new XElement("HintPath", typeof(Contract).Assembly.Location)
                    )
                )
            )
        );
        await using (var output = File.Create(fixture.ProjectPath))
        {
            await consumer.SaveAsync(output, SaveOptions.None, TestContext.CurrentContext.CancellationToken);
        }
        var testProject = Path.Combine(fixture.OutputPath, "SharpProof.Regression.csproj");
        foreach (var configuration in new[] { "Debug", "Release" })
        {
            var tested = await ToolProcess.RunAsync(
                "dotnet",
                fixture.Root,
                TestContext.CurrentContext.CancellationToken,
                "test",
                testProject,
                "-c",
                configuration,
                "--nologo"
            );
            Assert.That(tested.ExitCode, Is.EqualTo(1), tested.Output);
            Assert.That(tested.Output, Does.Contain("Failed:     1"), tested.Output);
        }
        await File.WriteAllTextAsync(
            fixture.SourcePath,
            source.Replace("return value;", "return 1;", StringComparison.Ordinal),
            TestContext.CurrentContext.CancellationToken
        );
        var fixedTest = await ToolProcess.RunAsync(
            "dotnet",
            fixture.Root,
            TestContext.CurrentContext.CancellationToken,
            "test",
            testProject,
            "--nologo"
        );

        Assert.That(fixedTest.ExitCode, Is.Zero, fixedTest.Output);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task ExportRehydratesTopLevelApplications(bool windowed)
    {
        using var fixture = await ExportFixture.CreateAsync(
            "using SharpProof.Attributes; int marker = 1; public static class Api { public static int Run(int value) { Contract.Ensures(Contract.Result<int>() > 0); return value; } }"
        );
        fixture.Snapshot = fixture.Snapshot with
        {
            Options = fixture.Snapshot.Options with
            {
                OutputKind = windowed ? CompilerOutputKind.WindowsApplication : CompilerOutputKind.ConsoleApplication,
            },
        };
        await fixture.ExportAsync(TestContext.CurrentContext.CancellationToken);

        Assert.That(File.Exists(Path.Combine(fixture.OutputPath, "Regression.cs")), Is.True);
        await fixture.SaveProjectAsync(
            new XDocument(
                new XElement(
                    "Project",
                    new XAttribute("Sdk", "Microsoft.NET.Sdk"),
                    new XElement(
                        "PropertyGroup",
                        new XElement("TargetFramework", "net8.0"),
                        new XElement("AssemblyName", "ExportFixture"),
                        new XElement("OutputType", windowed ? "WinExe" : "Exe")
                    ),
                    new XElement(
                        "ItemGroup",
                        new XElement(
                            "Reference",
                            new XAttribute("Include", "SharpProof.Attributes"),
                            new XElement("HintPath", typeof(Contract).Assembly.Location)
                        )
                    )
                )
            )
        );
        var tested = await ToolProcess.RunAsync(
            "dotnet",
            fixture.Root,
            TestContext.CurrentContext.CancellationToken,
            "test",
            Path.Combine(fixture.OutputPath, "SharpProof.Regression.csproj"),
            "--nologo"
        );

        Assert.That(tested.ExitCode, Is.EqualTo(1), tested.Output);
        Assert.That(tested.Output, Does.Contain("Failed:     1"), tested.Output);
    }

    [TestCase((int)CompilerNullableContext.Disable, "disable")]
    [TestCase((int)CompilerNullableContext.Warnings, "warnings")]
    [TestCase((int)CompilerNullableContext.Annotations, "annotations")]
    [TestCase((int)CompilerNullableContext.Enable, "enable")]
    public async Task ReplayPropertiesPreserveNullableContext(int context, string expected)
    {
        ArgumentException.ThrowIfNullOrEmpty(expected);

        using var fixture = await ExportFixture.CreateAsync();
        fixture.Snapshot = fixture.Snapshot with
        {
            Options = fixture.Snapshot.Options with { NullableContext = (CompilerNullableContext)context },
        };

        Assert.That(NUnitExporter.ReplayBuildProperties(fixture.Snapshot), Does.EndWith(";Nullable=" + expected));
    }

    [Test]
    public async Task ReplayPropertiesRejectInvalidNullableContext()
    {
        using var fixture = await ExportFixture.CreateAsync();
        fixture.Snapshot = fixture.Snapshot with
        {
            Options = fixture.Snapshot.Options with { NullableContext = (CompilerNullableContext)int.MaxValue },
        };

        var error = Assert.Throws<InvalidDataException>(
            new Action(() =>
            {
                _ = NUnitExporter.ReplayBuildProperties(fixture.Snapshot);
            })
        );
        Assert.That(error!.Message, Does.Contain("nullable context"));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task ReplayPropertiesRejectMixedTreeSettings(bool language)
    {
        using var fixture = await ExportFixture.CreateAsync();
        var original = fixture.Snapshot.SyntaxTrees[0];
        var other = language ? original with { LanguageVersion = "CSharp12" } : original with { PreprocessorSymbols = ["OTHER"] };
        fixture.Snapshot = fixture.Snapshot with { SyntaxTrees = [original, other] };

        var error = Assert.Throws<InvalidOperationException>(
            new Action(() =>
            {
                _ = NUnitExporter.ReplayBuildProperties(fixture.Snapshot);
            })
        );
        Assert.That(error!.Message, Does.Contain("uniform"));
    }

    [Test]
    public async Task ExportRejectsUnsupportedApplicationOutputKinds()
    {
        using var fixture = await ExportFixture.CreateAsync();
        fixture.Snapshot = fixture.Snapshot with { Options = fixture.Snapshot.Options with { OutputKind = CompilerOutputKind.NetModule } };
        await AssertExportRejectedAsync<InvalidOperationException>(fixture, "output kind is not supported");
    }

    private static async Task AssertExportRejectedAsync<TException>(ExportFixture fixture, string message)
        where TException : Exception
    {
        ArgumentNullException.ThrowIfNull(fixture);
        ArgumentException.ThrowIfNullOrEmpty(message);
        await Assert.ThatAsync(
            async () => await fixture.ExportAsync(TestContext.CurrentContext.CancellationToken),
            Throws.TypeOf<TException>().With.Message.Contains(message)
        );
        Assert.That(Directory.Exists(fixture.OutputPath), Is.False);
        Assert.That(Directory.GetDirectories(fixture.Root, ".sharpproof-export-*"), Is.Empty);
    }

    private static void AssertNoCompilerErrors(CSharpCompilation compilation)
    {
        ArgumentNullException.ThrowIfNull(compilation);
        Assert.That(
            compilation
                .GetDiagnostics()
                .Where(static diagnostic =>
                    (diagnostic ?? throw new ArgumentNullException(nameof(diagnostic))).Severity == DiagnosticSeverity.Error
                ),
            Is.Empty
        );
    }

    internal sealed class ExportFixture : IDisposable
    {
        private static readonly Lazy<Task<ImmutableArray<CompilerReferenceSnapshot>>> ReferenceSnapshots = new(CaptureReferencesAsync);
        internal string Root { get; }
        internal string ProjectPath { get; }
        internal string SourcePath { get; }
        internal string OutputPath { get; set; }
        internal CSharpCompilation Compilation { get; }
        internal WorkerVerifyResponse Response { get; }
        internal CompilerManifestArtifact Artifact { get; private set; }
        internal EvidenceSet Evidence => new(Response, new WorkerVerifyRequest(), Artifact);
        internal CompilerCompilationSnapshot Snapshot
        {
            get => Artifact.Compilation;
            set => Artifact = Artifact with { Compilation = value ?? throw new ArgumentNullException(nameof(value)) };
        }
        internal WorkerClaimManifestEntry Claim
        {
            get => Response.Manifest.Claims[0];
            set => Response.Manifest.Claims = [value ?? throw new ArgumentNullException(nameof(value))];
        }
        internal WorkerClaimResult Result
        {
            get => Response.ClaimResults[0];
            set => Response.ClaimResults = [value ?? throw new ArgumentNullException(nameof(value))];
        }

        internal static async Task<ExportFixture> CreateAsync(
            string source = DefaultSource,
            string targetFramework = "net8.0",
            string methodName = "Run",
            string? root = null,
            string projectDirectoryName = "Consumer"
        )
        {
            ArgumentException.ThrowIfNullOrEmpty(source);
            ArgumentException.ThrowIfNullOrEmpty(targetFramework);
            ArgumentException.ThrowIfNullOrEmpty(methodName);
            ArgumentException.ThrowIfNullOrEmpty(projectDirectoryName);
            root ??= Path.Combine(Path.GetTempPath(), "sharpproof-nunit-export-" + Guid.NewGuid().ToString("N"));
            var directory = Path.Combine(root, projectDirectoryName);
            var token = TestContext.CurrentContext.CancellationToken;
            var references = await ReferenceSnapshots.Value.WaitAsync(token);
            var fixture = new ExportFixture(root, directory, source, targetFramework, methodName, references);
            Directory.CreateDirectory(directory);
            try
            {
                var project = new XDocument(
                    new XElement(
                        "Project",
                        new XElement(
                            "PropertyGroup",
                            new XElement("AssemblyName", "ExportFixture"),
                            new XElement("TargetFramework", targetFramework),
                            new XElement("TargetFrameworks", "")
                        )
                    )
                );
                await fixture.SaveProjectAsync(project);
                await File.WriteAllTextAsync(fixture.SourcePath, source, new UTF8Encoding(false), token);
                return fixture;
            }
            catch
            {
                fixture.Dispose();
                throw;
            }
        }

        private ExportFixture(
            string root,
            string directory,
            string source,
            string targetFramework,
            string methodName,
            ImmutableArray<CompilerReferenceSnapshot> references
        )
        {
            Root = root;
            ProjectPath = Path.Combine(directory, "Consumer.csproj");
            SourcePath = Path.Combine(directory, "Api.cs");
            OutputPath = Path.Combine(Root, "Regression");
            var tree = CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.CSharp13), SourcePath);
            Compilation = CSharpCompilation.Create(
                "ExportFixture",
                [tree],
                references.Select(static reference =>
                    MetadataReference.CreateFromFile((reference ?? throw new ArgumentNullException(nameof(reference))).Modules[0].Path)
                ),
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
            );
            var method = tree.GetRoot()
                .DescendantNodes()
                .OfType<MethodDeclarationSyntax>()
                .First(declaration =>
                    (declaration ?? throw new ArgumentNullException(nameof(declaration))).Identifier.ValueText == methodName
                );
            var symbol = (IMethodSymbol)Compilation.GetSemanticModel(tree).GetDeclaredSymbol(method)!;
            var clause = method
                .Body?.Statements.OfType<ExpressionStatementSyntax>()
                .Select(static statement => (statement ?? throw new ArgumentNullException(nameof(statement))).Expression)
                .OfType<InvocationExpressionSyntax>()
                .FirstOrDefault();
            var claim = new WorkerClaimManifestEntry
            {
                ClaimId = "claim-export",
                CallableId = DocumentationCommentId.CreateDeclarationId(symbol)!,
                Kind = WorkerClaimKind.Postcondition,
                Evidence = WorkerClaimEvidence.DirectClause,
                Location = new()
                {
                    Path = SourcePath,
                    Start = clause?.SpanStart ?? 0,
                    Length = clause?.Span.Length ?? 0,
                },
            };
            Response = new()
            {
                Manifest = new() { Claims = [claim] },
                ClaimResults =
                [
                    new()
                    {
                        ClaimId = claim.ClaimId,
                        Outcome = WorkerClaimOutcome.Refuted,
                        Vacuity = WorkerVacuityKind.None,
                        Model = symbol
                            .Parameters.Select(static parameter =>
                            {
                                ArgumentNullException.ThrowIfNull(parameter);
                                return new WorkerModelValue
                                {
                                    Variable = "parameter:" + parameter.Ordinal.ToString(CultureInfo.InvariantCulture),
                                    Kind = parameter.Type.SpecialType == SpecialType.System_Boolean ? "Boolean" : "Integer",
                                    Value = parameter.Type.SpecialType == SpecialType.System_Boolean ? "false" : "0",
                                };
                            })
                            .ToImmutableArray(),
                    },
                ],
            };
            Artifact = new()
            {
                Manifest = Response.Manifest,
                Compilation = new()
                {
                    ProjectDirectory = directory,
                    AssemblyName = "ExportFixture",
                    TargetFramework = targetFramework,
                    Options = new() { OutputKind = CompilerOutputKind.DynamicallyLinkedLibrary },
                    SyntaxTrees =
                    [
                        new()
                        {
                            Path = SourcePath,
                            TextLength = source.Length,
                            Sha256 = Digest(Encoding.UTF8.GetBytes(source)),
                            LanguageVersion = "CSharp13",
                            Kind = "Regular",
                        },
                    ],
                    References = references,
                },
            };
        }

        internal async Task SaveProjectAsync(XDocument project)
        {
            await using var stream = File.Create(ProjectPath);
            await project.SaveAsync(stream, SaveOptions.None, TestContext.CurrentContext.CancellationToken);
        }

        internal Task ExportAsync(CancellationToken cancellationToken)
        {
            return NUnitExporter.ExportAsync(ProjectPath, Evidence, "claim-export", OutputPath, cancellationToken);
        }

        public void Dispose()
        {
            Directory.Delete(Root, recursive: true);
        }

        private static async Task<ImmutableArray<CompilerReferenceSnapshot>> CaptureReferencesAsync()
        {
            var paths = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
                .Split(Path.PathSeparator)
                .Where(static path =>
                    Path.GetFileName(path ?? throw new ArgumentNullException(nameof(path)))
                        is "System.Private.CoreLib.dll"
                            or "System.Runtime.dll"
                            or "netstandard.dll"
                )
                .Append(typeof(Contract).Assembly.Location)
                .Distinct(StringComparer.Ordinal);
            var references = ImmutableArray.CreateBuilder<CompilerReferenceSnapshot>();
            foreach (var path in paths)
            {
                ArgumentException.ThrowIfNullOrEmpty(path);
                var bytes = await File.ReadAllBytesAsync(path, TestContext.CurrentContext.CancellationToken);
                references.Add(
                    new CompilerReferenceSnapshot
                    {
                        Aliases = ["global"],
                        Modules =
                        [
                            new()
                            {
                                Path = path,
                                Name = Path.GetFileName(path),
                                SizeBytes = bytes.Length,
                                Sha256 = Digest(bytes),
                            },
                        ],
                    }
                );
            }
            return references.ToImmutable();
        }

        private static string Digest(byte[] bytes)
        {
            ArgumentNullException.ThrowIfNull(bytes);
            return Convert.ToHexString(SHA256.HashData(bytes));
        }
    }
}
