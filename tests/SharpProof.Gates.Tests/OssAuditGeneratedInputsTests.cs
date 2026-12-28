using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis.CSharp;
using NUnit.Framework;
using SharpProof.Gates.Audit;

namespace SharpProof.Gates.Test;

[TestFixture]
public sealed class OssAuditGeneratedInputsTests
{
    [TestCase("/audit-out/generated/invocation/Generator/Source.cs", true)]
    [TestCase("/work/src/Generated/Source.cs", false)]
    public void CapturedGeneratorOutputIsNotClassifiedAsAuthoredCode(string path, bool expected)
    {
        var tree = CSharpSyntaxTree.ParseText("class Sample { }", path: path);
        Assert.That(OssAudit.IsGenerated(tree), Is.EqualTo(expected));
    }

    [Test]
    public async Task NoTargetsCoreCompileDoesNotProduceAnAuditDump()
    {
        using var directory = new TempDirectory("oss-no-targets-inputs-");
        var project = Path.Combine(directory.FullName, "Packaging.csproj");
        var dumpDirectory = Path.Combine(directory.FullName, "audit");
        var target = Path.Combine(RepositoryLayout.FindRoot(), "tests", "oss-corpus", "build", "audit-dump.targets");
        var cancellationToken = TestContext.CurrentContext.CancellationToken;
        // Model the SDK's marker and empty CoreCompile without restoring the SDK package.
        await File.WriteAllTextAsync(project, """
            <Project>
              <PropertyGroup>
                <UsingMicrosoftNoTargetsSdk>true</UsingMicrosoftNoTargetsSdk>
              </PropertyGroup>
              <Target Name="CoreCompile" />
              <Import Project="$(AuditCaptureTargets)" />
            </Project>
            """, cancellationToken);

        var start = GateProcess.CreateCaptured("dotnet", directory.FullName);
        start.ArgumentList.Add("msbuild");
        start.ArgumentList.Add(project);
        start.ArgumentList.Add("-t:CoreCompile");
        start.ArgumentList.Add($"-p:AuditCaptureTargets={target}");
        start.ArgumentList.Add($"-p:AuditOutDir={dumpDirectory}");

        var result = await GateProcess.RunCapturedAsync(start, cancellationToken);
        Assert.That(result.ExitCode, Is.Zero, result.Output + result.Error);
        Assert.That(Directory.Exists(dumpDirectory), Is.False);
    }

    [Test]
    public async Task DumpUsesOnlyGeneratedSourcesFromTheCurrentCompilation()
    {
        using var directory = new TempDirectory("oss-generated-inputs-");
        var projectDirectory = Path.Combine(directory.FullName, "project");
        var project = Path.Combine(projectDirectory, "Sample.csproj");
        var source = Path.Combine(projectDirectory, "Sample.cs");
        var staleDirectory = Path.Combine(projectDirectory, "Generated");
        var stale = Path.Combine(staleDirectory, "Stale.g.cs");
        var dumpDirectory = Path.Combine(directory.FullName, "dump", "projects");
        var generatedDirectory = Path.Combine(directory.FullName, "dump", "generated");
        var cancellationToken = TestContext.CurrentContext.CancellationToken;
        Directory.CreateDirectory(staleDirectory);
        await File.WriteAllTextAsync(stale, "#error A stale generated source must not enter the compilation\n", cancellationToken);
        await File.WriteAllTextAsync(project, """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net10.0</TargetFramework>
                <CompilerGeneratedFilesOutputPath>Generated</CompilerGeneratedFilesOutputPath>
              </PropertyGroup>
              <ItemGroup>
                <Compile Remove="$(CompilerGeneratedFilesOutputPath)/**/*.cs" />
              </ItemGroup>
            </Project>
            """, cancellationToken);
        var editorConfig = Path.Combine(projectDirectory, ".editorconfig");
        await File.WriteAllTextAsync(editorConfig, "root = true\n[*.cs]\nindent_size = 4\n", cancellationToken);
        await File.WriteAllTextAsync(source, """
            using System.Text.RegularExpressions;
            public static partial class Sample
            {
                [GeneratedRegex("a+")]
                public static partial Regex Pattern();
            }
            """, cancellationToken);

        async Task<string[]> BuildAndReadGeneratedAsync(bool rebuild)
        {
            var target = Path.Combine(RepositoryLayout.FindRoot(), "tests", "oss-corpus", "build", "audit-dump.targets");
            var start = GateProcess.CreateCaptured("dotnet", projectDirectory);
            foreach (var argument in new[]
            {
                "build", project, "-p:NuGetAudit=false",
                "-p:RestoreIgnoreFailedSources=true", "-p:EmitCompilerGeneratedFiles=true",
                $"-p:CustomAfterMicrosoftCommonTargets={target}", $"-p:AuditOutDir={dumpDirectory}",
            })
            {
                start.ArgumentList.Add(argument);
            }

            if (rebuild)
            {
                start.ArgumentList.Add("--no-incremental");
            }

            var result = await GateProcess.RunCapturedAsync(start, cancellationToken);
            Assert.That(result.ExitCode, Is.Zero, result.Output + result.Error);
            var dumps = Directory.GetFiles(dumpDirectory, "*.txt");
            Assert.That(dumps, Has.Length.EqualTo(1));
            var dump = OssAudit.ReadDump(dumps[0]);
            Assert.That(dump.AnalyzerConfigs, Does.Contain(editorConfig));
            Assert.That(File.Exists(Path.GetFullPath(Path.Combine(dumpDirectory, "..", "compile-inputs") + editorConfig)), Is.True);
            var compile = dump.Compile;
            var generated = compile.Where(path => path.StartsWith(generatedDirectory + Path.DirectorySeparatorChar, StringComparison.Ordinal)).ToArray();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(compile, Does.Contain(source));
                Assert.That(compile, Does.Not.Contain(stale));
                Assert.That(generated, Is.Not.Empty);
                Assert.That(generated.Any(path => path.EndsWith("RegexGenerator.g.cs", StringComparison.Ordinal)), Is.True);
                Assert.That(generated.All(File.Exists), Is.True);
            }

            return generated;
        }

        var first = await BuildAndReadGeneratedAsync(rebuild: true);
        var second = await BuildAndReadGeneratedAsync(rebuild: true);
        Assert.That(second.Intersect(first), Is.Empty, "A rebuild must not reuse or sweep an earlier invocation's output.");
        var upToDate = await BuildAndReadGeneratedAsync(rebuild: false);
        Assert.That(upToDate, Is.EqualTo(second), "A build that skips compilation must keep the generated inputs.");
    }
}
