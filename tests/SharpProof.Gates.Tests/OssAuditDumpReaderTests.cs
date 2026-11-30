using System.IO;
using NUnit.Framework;
using SharpProof.Gates.Audit;

namespace SharpProof.Gates.Test;

[TestFixture]
public sealed class OssAuditDumpReaderTests
{
    private static readonly string[] ExpectedCompile = ["/work/src/Program.cs"];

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
