using NUnit.Framework;

namespace SharpProof.Frontend.Test;

// A plain store into a field of a struct the heap model does not hold lowers only when the object that holds the struct
// and the stored value do.
[TestFixture]
public sealed class UnmodeledStructFieldStoreLoweringTests
{
    private const string Types = "public struct Vector { public float X; } public sealed class Body { public Vector Position; }";

    [TestCase("void Target(Vector v, float f) { v.X = f; }", true)]
    [TestCase("void Target(Body b, float f) { b.Position.X = f; }", true)]
    [TestCase("void Target(Vector v, float f) { v.X = __refvalue(__makeref(f), float); }", false)]
    [TestCase("void Target(Body b) { __refvalue(__makeref(b), Body).Position.X = 1f; }", false)]
    public void TheHolderAndTheValueMustLower(string members, bool exact)
    {
        ArgumentNullException.ThrowIfNull(members);

        using var subject = TypedProgramSubject.Create(members, Types);
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.EqualTo(exact), lowering.Classification.Abstention.ToString());
    }
}
