using NUnit.Framework;

namespace SharpProof.Frontend.Test;

// A mutable primary-constructor struct is modeled like any other mutable
// struct: its declared fields get independent modeled storage and receiver
// copies/write-backs follow the ordinary modeled-struct rules. Reads of the
// captured primary parameter itself stay havoc'd unknowns (see
// CapturedPrimaryParameterLoweringTests), and writes to that captured
// parameter stay refused; only declared-field storage is modeled.
[TestFixture]
public sealed class MutablePrimaryStructReceiverTests
{
    private const string Types = """
        public struct PS(int x) { public int Get() => x; }
        public readonly struct PSR(int x) { public int Get() => x; }
        public struct PZ(int x) { public int Get() => 1; }
        public struct PW(int x) { public int Y; public int Get() => Y; }
        public struct PSI(int x) { public int Y = x; public int GetY() => Y; }
        public struct PSW(int x) { public int Inc() { x++; return x; } public int Get() => x; }
        public struct PSWF(int x) { public int Y; public int Bump() { Y++; return Y; } }
        public record struct PRS(int X) { public int Get() => X; }
        public struct Plan(object configuration, object owner) { readonly object _owner = owner; public object Build() => _owner; }
        """;

    [TestCase("int Target(PS s) => s.Get();")]
    [TestCase("int Target(PSR s) => s.Get();")]
    [TestCase("int Target(PZ s) => s.Get();")]
    [TestCase("int Target(PW s) => s.Get();")]
    [TestCase("int Target(PSI s) => s.GetY();")]
    [TestCase("int Target(PRS s) => s.Get();")]
    [TestCase("int Target(int v) { var s = new PS(v); return s.Get(); }")]
    [TestCase("int Target(int v) { var s = new PSI(v); return s.GetY(); }")]
    [TestCase("int Target(int v) { var s = new PRS(v); return s.Get(); }")]
    [TestCase("int Target(int v) { var s = new PS(v); return 1; }")]
    [TestCase("int Target(PSWF s) { int r = s.Bump(); return r + s.Y; }")]
    [TestCase("object Target(object config, object owner) => new Plan(config, owner).Build();")]
    public void AReadOrDeclaredFieldReceiverOnAMutablePrimaryStructLowersExactly(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member, Types);
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, member + " :: " + lowered.Classification.Abstention);
    }

    [TestCase("int Target(PSW s) => s.Inc();")]
    [TestCase("int Target(PSW s) { int r = s.Inc(); return r + s.Get(); }")]
    [TestCase("int Target(int v) { var s = new PSW(v); return s.Inc(); }")]
    public void AWriteToACapturedPrimaryParameterStaysRefused(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member, Types);

        Assert.That(subject.LowerSourceCalls(false, opaqueCalls: true).IsExact, Is.False, member);
    }
}
