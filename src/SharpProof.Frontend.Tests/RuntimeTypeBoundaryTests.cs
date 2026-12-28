using NUnit.Framework;

namespace SharpProof.Frontend.Test;

// Runtime type tests that are not lowered exactly.
[TestFixture]
public sealed class RuntimeTypeBoundaryTests
{
    // `is dynamic` names no runtime type; and an operand that does not lower leaves its test unlowered.
    [TestCase("bool Target(object o) => o is dynamic;")]
    [TestCase("bool Target(int x) => ((object)(int)(double?)x as System.Uri) == null;")]
    [TestCase("bool Target(int x) => x.Equals((object)(int)(double?)x);")]
    public void TheTestIsNotExact(string members)
    {
        System.ArgumentNullException.ThrowIfNull(members);

        using var subject = TypedProgramSubject.Create(members);

        Assert.That(subject.LowerSourceCalls().IsExact, Is.False);
    }
}
