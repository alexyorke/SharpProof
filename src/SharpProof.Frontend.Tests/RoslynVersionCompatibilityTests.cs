using Microsoft.CodeAnalysis.CSharp;
using NUnit.Framework;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class RoslynVersionCompatibilityTests
{
    [Test]
    public void MissingLockApiOrUnrelatedModelCannotAuthorizeAGraph()
    {
        var tree = CSharpSyntaxTree.ParseText("class Subject { }");
        var compilation = CSharpCompilation.Create("Locks", [tree]);
        var model = compilation.GetSemanticModel(tree);
        var other = compilation.Clone().GetSemanticModel(tree);

        var missing = RoslynVersionCompatibility.GetLockModel(model, null);
        var unrelated = RoslynVersionCompatibility.GetLockModel(model, _ => other);
        var unavailable = RoslynVersionCompatibility.GetLockModel(model, _ =>
            throw new System.Reflection.TargetInvocationException(new NotSupportedException())
        );

        Assert.That(unavailable.Support, Is.EqualTo(CompilerSupport.Unsupported));
        Assert.That(unavailable.Model, Is.Null);
        Assert.That(missing.Support, Is.EqualTo(CompilerSupport.Unsupported));
        Assert.That(missing.Model, Is.Null);
        Assert.That(unrelated.Support, Is.EqualTo(CompilerSupport.Unsupported));
        Assert.That(unrelated.Model, Is.Null);
    }
}
