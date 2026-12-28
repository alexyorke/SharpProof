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
}
