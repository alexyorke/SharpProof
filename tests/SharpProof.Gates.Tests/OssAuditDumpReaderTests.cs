using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using NUnit.Framework;
using SharpProof.Gates.Audit;

namespace SharpProof.Gates.Test;

[TestFixture]
public sealed class OssAuditDumpReaderTests
{
    private static readonly string[] ExpectedCompile = ["/work/src/Program.cs"];

    [TestCase("Exe", OutputKind.ConsoleApplication)]
    [TestCase("exe", OutputKind.ConsoleApplication)]
    [TestCase("WINEXE", OutputKind.WindowsApplication)]
    [TestCase("module", OutputKind.NetModule)]
    [TestCase("Library", OutputKind.DynamicallyLinkedLibrary)]
    public void OutputKindAcceptsMsBuildPropertyCasing(string value, OutputKind expected)
    {
        Assert.That(OssAudit.OutputKindOf(value), Is.EqualTo(expected));
    }

    [TestCase("enable", NullableContextOptions.Enable)]
    [TestCase("Annotations", NullableContextOptions.Annotations)]
    [TestCase("WARNINGS", NullableContextOptions.Warnings)]
    [TestCase("disable", NullableContextOptions.Disable)]
    [TestCase("", NullableContextOptions.Disable)]
    public async Task ReadDumpPreservesNullableMode(string value, NullableContextOptions expected)
    {
        using var directory = new TempDirectory("oss-dump-nullable-");
        var path = Path.Combine(directory.FullName, "project.txt");
        await File.WriteAllLinesAsync(
            path,
            ["PROJECT=/work/src/Sample.csproj", $"NULLABLE={value}"],
            TestContext.CurrentContext.CancellationToken
        );

        Assert.That((await OssAudit.ReadDumpAsync(path, TestContext.CurrentContext.CancellationToken)).Nullable, Is.EqualTo(expected));
    }

    [Test]
    public async Task CompilationPreservesCSharp8NullableAnnotations()
    {
        using var directory = new TempDirectory("oss-replay-nullable-");
        const string sourcePath = "/fixture/Client.cs";
        const string corePath = "/fixture/Core.dll";
        var files = Directory.CreateDirectory(Path.Combine(directory.FullName, "files")).FullName;
        var refs = Directory.CreateDirectory(Path.Combine(directory.FullName, "refs")).FullName;
        await File.WriteAllTextAsync(
            Path.Combine(files, Hash(sourcePath)),
            "public class Client { public T? Identity<T>(T? value) where T : class => value; }",
            TestContext.CurrentContext.CancellationToken
        );
        File.Copy(typeof(object).Assembly.Location, Path.Combine(refs, Hash(corePath)));
        var path = Path.Combine(directory.FullName, "project.txt");
        await File.WriteAllLinesAsync(
            path,
            ["PROJECT=/fixture/Client.csproj", "LANG=8.0", "NULLABLE=annotations", $"COMPILE={sourcePath}", $"REF={corePath}"],
            TestContext.CurrentContext.CancellationToken
        );

        var cache = new Dictionary<string, MetadataReference>(StringComparer.Ordinal);
        var compilation = (await OssAudit.BuildCompilationAsync(directory.FullName, await OssAudit.ReadDumpAsync(path, TestContext.CurrentContext.CancellationToken), cache, TestContext.CurrentContext.CancellationToken)).Compilation;
        var diagnostics = compilation.GetDiagnostics(TestContext.CurrentContext.CancellationToken);

        Assert.That(
            diagnostics.Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error),
            Is.Empty,
            string.Join(Environment.NewLine, diagnostics)
        );

        static string Hash(string logicalPath)
        {
            return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(logicalPath)));
        }
    }

    [Test]
    public async Task ReadDumpJoinsMultiLineNoWarnToItsKey()
    {
        // MSBuild writes a long NoWarn list across lines. SKEXP0080 sits on a continuation line
        // that carries no key, and it must still reach the audit's suppressions.
        using var directory = new TempDirectory("oss-dump-");
        var path = Path.Combine(directory.FullName, "project.txt");
        await File.WriteAllLinesAsync(
            path,
            [
                "PROJECT=/work/src/Sample.csproj",
                "TFM=net10.0",
                "ASSEMBLY=Sample",
                "NOWARN=",
                "      ,IDE0290,SKEXP0080,OPENAI001",
                "    ,1701,1702,8002",
                "COMPILE=/work/src/Program.cs",
            ],
            TestContext.CurrentContext.CancellationToken
        );

        var dump = await OssAudit.ReadDumpAsync(path, TestContext.CurrentContext.CancellationToken);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(dump.NoWarn, Does.Contain("SKEXP0080"));
            Assert.That(dump.NoWarn, Does.Contain("8002"));
            Assert.That(dump.NoWarn.Length, Is.EqualTo(6));
            Assert.That(dump.Compile, Is.EqualTo(ExpectedCompile));
        }
    }

    [Test]
    public async Task ReadDumpMapsOutputStartupAndFeatures()
    {
        // The dump writes each list on one line, comma-separated. The output kind, the entry
        // point and the features reach the compilation the audit builds.
        using var directory = new TempDirectory("oss-dump-");
        var path = Path.Combine(directory.FullName, "project.txt");
        await File.WriteAllLinesAsync(
            path,
            [
                "PROJECT=/work/src/App.csproj",
                "TFM=net10.0",
                "ASSEMBLY=App",
                "NOWARN=,CA2007,SKEXP0080",
                "OUTPUT=Exe",
                "STARTUP=App.Program",
                "FEATURES=run-nullable-analysis=never,strict",
                "INTERCEPTORS=,Sample.Generated,Other.Generated",
                "COMPILE=/work/src/Program.cs",
            ],
            TestContext.CurrentContext.CancellationToken
        );

        var dump = await OssAudit.ReadDumpAsync(path, TestContext.CurrentContext.CancellationToken);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(dump.OutputType, Is.EqualTo("Exe"));
            Assert.That(dump.StartupObject, Is.EqualTo("App.Program"));
            Assert.That(dump.NoWarn, Does.Contain("SKEXP0080"));
            Assert.That(dump.Features, Does.Contain(new KeyValuePair<string, string>("run-nullable-analysis", "never")));
            Assert.That(dump.Features, Does.Contain(new KeyValuePair<string, string>("strict", string.Empty)));
            Assert.That(
                dump.Features,
                Does.Contain(new KeyValuePair<string, string>("InterceptorsNamespaces", "Sample.Generated;Other.Generated"))
            );
        }
    }

    [Test]
    public async Task ReadDumpRejectsUnkeyedLineOutsideAList()
    {
        // A line with no key that does not continue a list is not a reader case we handle, so
        // it must fail the audit rather than vanish from the dump.
        using var directory = new TempDirectory("oss-dump-");
        var path = Path.Combine(directory.FullName, "project.txt");
        await File.WriteAllLinesAsync(
            path,
            ["PROJECT=/work/src/Sample.csproj", "TFM=net10.0", "stray line with no key"],
            TestContext.CurrentContext.CancellationToken
        );

        Assert.ThrowsAsync<InvalidDataException>(async () => await OssAudit.ReadDumpAsync(path, TestContext.CurrentContext.CancellationToken));
    }

    [Test]
    public async Task ReferenceAliasesAreAlignedWithTheirReferences()
    {
        using var directory = new TempDirectory("oss-dump-aliases-");
        var path = Path.Combine(directory.FullName, "project.txt");
        await File.WriteAllLinesAsync(
            path,
            ["REFERENCEALIASES=1", "REF=/first.dll", "REF=/second.dll", "REFALIAS=first,global", "REFALIAS="],
            TestContext.CurrentContext.CancellationToken
        );

        var dump = await OssAudit.ReadDumpAsync(path, TestContext.CurrentContext.CancellationToken);

        Assert.That(dump.References, Has.Count.EqualTo(2));
        Assert.That(dump.ReferenceAliases[0], Is.EqualTo(ImmutableArray.Create("first", "global")));
        Assert.That(dump.ReferenceAliases[1], Is.Empty);
    }

    [TestCase("REFERENCEALIASES=1\nREF=/first.dll\n")]
    [TestCase("REF=/first.dll\nREFALIAS=alias\n")]
    [TestCase("REFERENCEALIASES=1\nREFERENCEALIASES=1\n")]
    public async Task IncompleteOrAmbiguousReferenceAliasesFailClosed(string text)
    {
        using var directory = new TempDirectory("oss-dump-aliases-");
        var path = Path.Combine(directory.FullName, "project.txt");
        await File.WriteAllTextAsync(path, text, TestContext.CurrentContext.CancellationToken);

        Assert.ThrowsAsync<InvalidDataException>(async () => await OssAudit.ReadDumpAsync(path, TestContext.CurrentContext.CancellationToken));
    }

    [Test]
    public async Task CompilationUsesAliasesWithoutChangingCachedReferences()
    {
        using var directory = new TempDirectory("oss-reference-aliases-");
        var core = MetadataReference.CreateFromFile(typeof(object).Assembly.Location);
        var fixture = CSharpCompilation.Create(
            "AliasFixture",
            [CSharpSyntaxTree.ParseText("namespace AliasFixture { public class Widget { } }")],
            [core],
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        using var image = new MemoryStream();
        var emitted = fixture.Emit(image);

        CompilationAssert.EmitSucceeded(emitted);

        const string sourcePath = "/fixture/Client.cs";
        const string corePath = "/fixture/Core.dll";
        const string aliasPath = "/fixture/Alias.dll";
        await WriteHashedAsync(
            "files",
            sourcePath,
            Encoding.UTF8.GetBytes("extern alias pkg; public class Client { public pkg::AliasFixture.Widget Value; }")
        );
        await WriteHashedAsync(
            "refs",
            corePath,
            await File.ReadAllBytesAsync(typeof(object).Assembly.Location, TestContext.CurrentContext.CancellationToken)
        );
        await WriteHashedAsync("refs", aliasPath, image.ToArray());
        var dump = new OssAudit.ProjectDump
        {
            AssemblyName = "AliasConsumer",
            Compile = [sourcePath],
            References = [corePath, aliasPath],
            ReferenceAliases =
            [
                [],
                ["pkg"],
            ],
        };
        var cache = new Dictionary<string, MetadataReference>(StringComparer.Ordinal);
        var aliased = await OssAudit.BuildCompilationAsync(directory.FullName, dump, cache, TestContext.CurrentContext.CancellationToken);

        Assert.That(aliased.MissingReferences, Is.Zero);
        Assert.That(aliased.MissingInputs, Is.Zero);
        Assert.That(aliased.Compilation.GetDiagnostics().Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error), Is.Empty);

        // A later old-format dump uses global references, even when the
        // aliased reference was first in the shared path cache.
        await WriteHashedAsync("files", sourcePath, Encoding.UTF8.GetBytes("public class Client { public AliasFixture.Widget Value; }"));
        dump.ReferenceAliases = [];
        var global = await OssAudit.BuildCompilationAsync(directory.FullName, dump, cache, TestContext.CurrentContext.CancellationToken);

        Assert.That(global.Compilation.GetDiagnostics().Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error), Is.Empty);

        Task WriteHashedAsync(string folder, string logicalPath, byte[] bytes)
        {
            var target = Path.Combine(directory.FullName, folder);
            Directory.CreateDirectory(target);
            var name = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(logicalPath)));
            return File.WriteAllBytesAsync(Path.Combine(target, name), bytes, TestContext.CurrentContext.CancellationToken);
        }
    }

    // The API specs take a framework assembly's reference family from the path
    // it is loaded from, so the audit's reference keeps the path the build
    // recorded, not the hash its copy is named by.
    [Test]
    public async Task AReferenceKeepsThePathTheBuildRecorded()
    {
        using var directory = new TempDirectory("oss-reference-paths-");
        const string corePath = "/usr/share/dotnet/packs/Microsoft.NETCore.App.Ref/10.0.0/ref/net10.0/System.Runtime.dll";
        var target = Path.Combine(directory.FullName, "refs");
        Directory.CreateDirectory(target);
        var name = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(corePath)));
        await File.WriteAllBytesAsync(
            Path.Combine(target, name),
            await File.ReadAllBytesAsync(typeof(object).Assembly.Location, TestContext.CurrentContext.CancellationToken),
            TestContext.CurrentContext.CancellationToken
        );
        var dump = new OssAudit.ProjectDump
        {
            AssemblyName = "Recorded",
            Compile = [],
            References = [corePath],
        };
        var cache = new Dictionary<string, MetadataReference>(StringComparer.Ordinal);
        var built = await OssAudit.BuildCompilationAsync(directory.FullName, dump, cache, TestContext.CurrentContext.CancellationToken);

        Assert.That(built.MissingReferences, Is.Zero);
        Assert.That(
            built.Compilation.References.OfType<PortableExecutableReference>().Select(static reference => reference.FilePath),
            Does.Contain(corePath)
        );
        Assert.That(
            cache.Values.OfType<PortableExecutableReference>().Select(static reference => reference.FilePath),
            Does.Contain(corePath)
        );
    }

    // A severity set in .editorconfig decides whether the audit compilation has
    // an error the project's own build did not have, and `generated_code`
    // decides which files are classified.
    [Test]
    public async Task BuildCompilationAppliesCapturedAnalyzerConfigs()
    {
        using var directory = new TempDirectory("oss-analyzer-config-");
        const string librarySource = "/fixture/Library.cs";
        const string markedSource = "/fixture/Marked/Client.cs";
        const string configPath = "/fixture/.editorconfig";
        const string corePath = "/fixture/Core.dll";
        await WriteHashedAsync(
            "files",
            librarySource,
            "[System.Diagnostics.CodeAnalysis.Experimental(\"AUD001\")] public class Preview { }"
        );
        await WriteHashedAsync("files", markedSource, "public class Client { public Preview Value; }");
        await WriteHashedAsync(
            "files",
            configPath,
            "root = true\n[*.cs]\ndotnet_diagnostic.AUD001.severity = none\n[Marked/*.cs]\ngenerated_code = true\n"
        );
        var core = Path.Combine(directory.FullName, "refs");
        Directory.CreateDirectory(core);
        File.Copy(typeof(object).Assembly.Location, Path.Combine(core, Hash(corePath)));
        var dump = new OssAudit.ProjectDump
        {
            AssemblyName = "ConfigConsumer",
            Compile = [librarySource, markedSource],
            References = [corePath],
        };
        var cache = new Dictionary<string, MetadataReference>(StringComparer.Ordinal);
        var token = TestContext.CurrentContext.CancellationToken;

        var unconfigured = (await OssAudit.BuildCompilationAsync(directory.FullName, dump, cache, token)).Compilation;

        Assert.That(
            unconfigured
                .GetDiagnostics(token)
                .Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
                .Select(static diagnostic => diagnostic.Id),
            Does.Contain("AUD001")
        );

        dump.AnalyzerConfigs = [configPath];
        var configured = await OssAudit.BuildCompilationAsync(directory.FullName, dump, cache, token);

        Assert.That(configured.MissingInputs, Is.Zero);

        var trees = configured.Compilation.SyntaxTrees.ToArray();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                configured.Compilation.GetDiagnostics(token).Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error),
                Is.Empty
            );
            Assert.That(OssAudit.IsGenerated(configured.Compilation, trees[0], token), Is.False);
            Assert.That(OssAudit.IsGenerated(configured.Compilation, trees[1], token), Is.True);
        }

        Task WriteHashedAsync(string folder, string logicalPath, string text)
        {
            var target = Path.Combine(directory.FullName, folder);
            Directory.CreateDirectory(target);
            return File.WriteAllTextAsync(Path.Combine(target, Hash(logicalPath)), text, TestContext.CurrentContext.CancellationToken);
        }

        static string Hash(string logicalPath)
        {
            return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(logicalPath)));
        }
    }
}
