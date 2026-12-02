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

    [Test]
    public void ReadDumpJoinsMultiLineNoWarnToItsKey()
    {
        // MSBuild writes a long NoWarn list across lines. SKEXP0080 sits on a continuation line
        // that carries no key, and it must still reach the audit's suppressions.
        using var directory = new TempDirectory("oss-dump-");
        var path = Path.Combine(directory.FullName, "project.txt");
        File.WriteAllLines(path,
        [
            "PROJECT=/work/src/Sample.csproj",
            "TFM=net10.0",
            "ASSEMBLY=Sample",
            "NOWARN=",
            "      ,IDE0290,SKEXP0080,OPENAI001",
            "    ,1701,1702,8002",
            "COMPILE=/work/src/Program.cs",
        ]);

        var dump = OssAudit.ReadDump(path);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(dump.NoWarn, Does.Contain("SKEXP0080"));
            Assert.That(dump.NoWarn, Does.Contain("8002"));
            Assert.That(dump.NoWarn.Length, Is.EqualTo(6));
            Assert.That(dump.Compile, Is.EqualTo(ExpectedCompile));
        }
    }

    [Test]
    public void ReadDumpMapsOutputStartupAndFeatures()
    {
        // The dump writes each list on one line, comma-separated. The output kind, the entry
        // point and the features reach the compilation the audit builds.
        using var directory = new TempDirectory("oss-dump-");
        var path = Path.Combine(directory.FullName, "project.txt");
        File.WriteAllLines(path,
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
        ]);

        var dump = OssAudit.ReadDump(path);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(dump.OutputType, Is.EqualTo("Exe"));
            Assert.That(dump.StartupObject, Is.EqualTo("App.Program"));
            Assert.That(dump.NoWarn, Does.Contain("SKEXP0080"));
            Assert.That(dump.Features, Does.Contain(new KeyValuePair<string, string>("run-nullable-analysis", "never")));
            Assert.That(dump.Features, Does.Contain(new KeyValuePair<string, string>("strict", string.Empty)));
            Assert.That(dump.Features, Does.Contain(new KeyValuePair<string, string>("InterceptorsNamespaces", "Sample.Generated;Other.Generated")));
        }
    }

    [Test]
    public void ReadDumpRejectsUnkeyedLineOutsideAList()
    {
        // A line with no key that does not continue a list is not a reader case we handle, so
        // it must fail the audit rather than vanish from the dump.
        using var directory = new TempDirectory("oss-dump-");
        var path = Path.Combine(directory.FullName, "project.txt");
        File.WriteAllLines(path,
        [
            "PROJECT=/work/src/Sample.csproj",
            "TFM=net10.0",
            "stray line with no key",
        ]);

        Assert.Throws<InvalidDataException>((Action)(() => OssAudit.ReadDump(path)));
    }

    [Test]
    public void ReferenceAliasesAreAlignedWithTheirReferences()
    {
        using var directory = new TempDirectory("oss-dump-aliases-");
        var path = Path.Combine(directory.FullName, "project.txt");
        File.WriteAllLines(path,
        [
            "REFERENCEALIASES=1",
            "REF=/first.dll",
            "REF=/second.dll",
            "REFALIAS=first,global",
            "REFALIAS=",
        ]);

        var dump = OssAudit.ReadDump(path);
        Assert.That(dump.References, Has.Count.EqualTo(2));
        Assert.That(dump.ReferenceAliases[0], Is.EqualTo(ImmutableArray.Create("first", "global")));
        Assert.That(dump.ReferenceAliases[1], Is.Empty);
    }

    [TestCase("REFERENCEALIASES=1\nREF=/first.dll\n")]
    [TestCase("REF=/first.dll\nREFALIAS=alias\n")]
    [TestCase("REFERENCEALIASES=1\nREFERENCEALIASES=1\n")]
    public void IncompleteOrAmbiguousReferenceAliasesFailClosed(string text)
    {
        using var directory = new TempDirectory("oss-dump-aliases-");
        var path = Path.Combine(directory.FullName, "project.txt");
        File.WriteAllText(path, text);
        Assert.Throws<InvalidDataException>((Action)(() => OssAudit.ReadDump(path)));
    }

    [Test]
    public void CompilationUsesAliasesWithoutChangingCachedReferences()
    {
        using var directory = new TempDirectory("oss-reference-aliases-");
        var core = MetadataReference.CreateFromFile(typeof(object).Assembly.Location);
        var fixture = CSharpCompilation.Create("AliasFixture",
            [CSharpSyntaxTree.ParseText("namespace AliasFixture { public class Widget { } }")],
            [core], new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        using var image = new MemoryStream();
        var emitted = fixture.Emit(image);
        Assert.That(emitted.Success, Is.True, string.Join(Environment.NewLine, emitted.Diagnostics));

        const string sourcePath = "/fixture/Client.cs";
        const string corePath = "/fixture/Core.dll";
        const string aliasPath = "/fixture/Alias.dll";
        WriteHashed("files", sourcePath, Encoding.UTF8.GetBytes(
            "extern alias pkg; public class Client { public pkg::AliasFixture.Widget Value; }"));
        WriteHashed("refs", corePath, File.ReadAllBytes(typeof(object).Assembly.Location));
        WriteHashed("refs", aliasPath, image.ToArray());
        var dump = new OssAudit.ProjectDump
        {
            AssemblyName = "AliasConsumer",
            Compile = [sourcePath],
            References = [corePath, aliasPath],
            ReferenceAliases = [[], ["pkg"]],
        };
        var cache = new Dictionary<string, MetadataReference>(StringComparer.Ordinal);
        var aliased = OssAudit.BuildCompilation(directory.FullName, dump, cache);
        Assert.That(aliased.MissingReferences, Is.Zero);
        Assert.That(aliased.MissingInputs, Is.Zero);
        Assert.That(aliased.Compilation.GetDiagnostics().Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error), Is.Empty);

        // A later old-format dump uses global references, even when the
        // aliased reference was first in the shared path cache.
        WriteHashed("files", sourcePath, Encoding.UTF8.GetBytes("public class Client { public AliasFixture.Widget Value; }"));
        dump.ReferenceAliases = [];
        var global = OssAudit.BuildCompilation(directory.FullName, dump, cache);
        Assert.That(global.Compilation.GetDiagnostics().Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error), Is.Empty);

        void WriteHashed(string folder, string logicalPath, byte[] bytes)
        {
            var target = Path.Combine(directory.FullName, folder);
            Directory.CreateDirectory(target);
            var name = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(logicalPath)));
            File.WriteAllBytes(Path.Combine(target, name), bytes);
        }
    }
}
