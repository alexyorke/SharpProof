using NUnit.Framework;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class RuntimeTypeBoundaryTests
{
    [TestCase("bool Target(object o) => o is dynamic;")]
    [TestCase("bool Target(int x) => ((object)(int)(double?)x as System.Uri) == null;")]
    [TestCase("bool Target(int x) => x.Equals((object)(int)(double?)x);")]
    public void TheTestIsNotExact(string members)
    {
        ArgumentNullException.ThrowIfNull(members);

        using var subject = TypedProgramSubject.Create(members);

        Assert.That(subject.LowerSourceCalls().IsExact, Is.False);
    }
}
