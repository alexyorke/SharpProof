using System.Collections.Immutable;
using System.Globalization;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
internal sealed class ScalarBoxingLoweringTests
{
    private const string GenericBox =
        "int Target(int x) { int? n = x > 0 ? x : null; object value = Box(n); return value == null ? -1 : (int)value; } "
        + "static object Box<T>(T n) => n;";
    private const string InterfaceBox =
        "int Target(int x) { int? n = x > 0 ? x : null; System.IComparable value = n; return value == null ? -1 : (int)value; }";

    [TestCase(GenericBox, 0)]
    [TestCase(GenericBox, 17)]
    [TestCase(InterfaceBox, 0)]
    [TestCase(InterfaceBox, 17)]
    [TestCase("int Target(int x) { object o = x; return o == null ? 0 : 1; }", 3)]
    [TestCase("int Target(int x) { object o = x; object p = o; return ReferenceEquals(o, p) ? 1 : 0; }", 3)]
    [TestCase("int Target(int x) { object o = x; object p = x; return o == p ? 1 : 0; }", 3)]
    [TestCase("int Target(bool x) { object o = x; return o != null ? 1 : 0; }", true)]
    [TestCase("int Target(byte x) { object o = x; return o is null ? 0 : 1; }", (byte)3)]
    [TestCase("int Target(char x) { object o = x; return o != null ? 1 : 0; }", 'a')]
    [TestCase("int Target(long x) { object o = (object)x; return o != null ? 1 : 0; }", 3L)]
    [TestCase("int Target(int x) { return (object)x == null ? 0 : 1; }", 3)]
    [TestCase("int Target(int x) { var o = (object)(x + 1); return o == null ? 0 : 1; }", 3)]
    [TestCase("int Target(int x) { var o = (object)(10 / x); return o == null ? 0 : 1; }", 3)]
    [TestCase("int Target(int x) { var o = (object)(10 / x); return o == null ? 0 : 1; }", 0)]
    public void ABoxedScalarReplaysLikeTheRuntime(string members, object input)
    {
        ArgumentNullException.ThrowIfNull(members);
        ArgumentNullException.ThrowIfNull(input);

        using var subject = TypedProgramSubject.Create(members);
        var expected = subject.Invoke([input]);
        foreach (var opaqueCalls in new[] { false, true })
        {
            var lowered = subject.LowerSourceCalls(false, opaqueCalls);
            Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
            var replay = subject.Execute(lowered, [input]);
            if (expected is Exception)
            {
                Assert.That(replay.Status, Is.EqualTo(IrProgramExecutionStatus.Exception));
                continue;
            }

            Assert.That(replay.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
            Assert.That(
                replay.ReturnValue!.IntegerNumericValue,
                Is.EqualTo(new System.Numerics.BigInteger(Convert.ToInt64(expected, CultureInfo.InvariantCulture)))
            );
        }
    }

    [Test]
    public void AMemberCalledOnABoxNeedsOpaqueCalls()
    {
        using var subject = TypedProgramSubject.Create("int Target(int x) { object o = x; return o.GetHashCode() * 0 + 1; }");

        Assert.That(subject.LowerSourceCalls(false, false).IsExact, Is.False);
        Assert.That(subject.LowerSourceCalls(false, true).IsExact, Is.True);
    }
}
