using System.Collections.Generic;
using System.IO;
using Microsoft.CodeAnalysis;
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
}
