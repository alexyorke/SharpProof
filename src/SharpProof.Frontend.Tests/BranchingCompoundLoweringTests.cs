using System.Numerics;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

// `t -= h ? 1 : 0` reads t first, then runs the right-hand side. Roslyn captures the value of t before the branches and
// stores through that capture after them, so the captured value is the one the operator reads.
[TestFixture]
public sealed class BranchingCompoundLoweringTests
{
    // The compiled result is the truth: the operator reads its target before the right-hand side runs.
    [TestCase("int Target(int t, bool h) { t -= h ? 1 : 0; return t; }", 5, true)]
    [TestCase("int Target(int t, bool h) { t -= h ? 1 : 0; return t; }", 5, false)]
    [TestCase("int Target(int t, bool h) { t += h ? 1 : 2; return t; }", -3, true)]
    [TestCase("int Target(int t, bool h) { t *= h ? 3 : 4; return t; }", 7, false)]
    [TestCase("int Target(int t, bool h) { t /= h ? 2 : 3; return t; }", 100, true)]
    [TestCase("int Target(int t, bool h) { t %= h ? 7 : 4; return t; }", 100, true)]
    [TestCase("int Target(int t, bool h) { t <<= h ? 1 : 2; return t; }", 3, false)]
    [TestCase("int Target(int t, bool h) { t &= h ? 6 : 12; return t; }", 13, true)]
    [TestCase("int Target(int t, bool h) { t |= h ? 6 : 12; return t; }", 1, false)]
    [TestCase("int Target(int t, bool h) { t ^= h ? 6 : 12; return t; }", 5, true)]
    // A local, not a parameter.
    [TestCase("int Target(int t, bool h) { int u = t + 1; u -= h ? 1 : 0; return u; }", 5, true)]
    [TestCase("int Target(int t, bool h) { int u = t + 1; u += h ? 10 : 20; return u * 2; }", 5, false)]
    // The value of the expression is the result stored.
    [TestCase("int Target(int t, bool h) { var r = (t -= h ? 1 : 0); return r * 10 + t; }", 5, true)]
    [TestCase("int Target(int t, bool h) { return t += h ? 4 : 9; }", 5, false)]
    // The right-hand side assigns the target: C# reads the target before it, so the old value is the one the operator reads.
    [TestCase("int Target(int t, bool h) { t += h ? (t = 5) : 0; return t; }", 1, true)]
    [TestCase("int Target(int t, bool h) { t += h ? (t = 5) : 0; return t; }", 1, false)]
    [TestCase("int Target(int t, bool h) { t -= h ? 0 : (t = 100); return t; }", 7, false)]
    [TestCase("int Target(int t, bool h) { int u = t; u += h ? (u = 5) : 0; return u; }", 2, true)]
    // The right-hand side reads the target.
    [TestCase("int Target(int t, bool h) { t += h ? t : 1; return t; }", 6, true)]
    [TestCase("int Target(int t, bool h) { t *= h ? t + 1 : 2; return t; }", 6, true)]
    // The right-hand side runs once, and only the arm taken.
    [TestCase("int Target(int t, bool h) { int n = 0; t += h ? (n += 1) : (n += 10); return t * 100 + n; }", 3, true)]
    [TestCase("int Target(int t, bool h) { int n = 0; t += h ? (n += 1) : (n += 10); return t * 100 + n; }", 3, false)]
    // A different right-hand side that branches: `&&`, `||`, a nested conditional.
    [TestCase("int Target(int t, bool h) { t += h && t > 2 ? 1 : 0; return t; }", 3, true)]
    [TestCase("int Target(int t, bool h) { t += h || t > 2 ? 1 : 0; return t; }", 1, false)]
    [TestCase("int Target(int t, bool h) { t += h ? (t > 2 ? 10 : 20) : 30; return t; }", 3, true)]
    // A compound assignment in a loop and in a branch.
    [TestCase("int Target(int t, bool h) { for (int i = 0; i < 3; i++) { t += h ? i : 1; } return t; }", 4, true)]
    [TestCase("int Target(int t, bool h) { if (h) { t -= t > 3 ? 1 : 2; } return t; }", 4, true)]
    // Narrower and wider integers.
    [TestCase("long Target(long t, bool h) { t += h ? 1L : 2L; return t; }", 5, true)]
    [TestCase("uint Target(uint t, bool h) { t += h ? 1u : 2u; return t; }", 5, false)]
    [TestCase("byte Target(byte t, bool h) { t += (byte)(h ? 1 : 2); return t; }", 5, true)]
    [TestCase("short Target(short t, bool h) { t -= (short)(h ? 1 : 2); return t; }", 5, false)]
    // The right-hand side is a null-coalescing expression or a call.
    [TestCase("int Target(int t, bool h) { int? c = h ? 3 : (int?)null; t -= c ?? 10; return t; }", 20, true)]
    [TestCase("int Target(int t, bool h) { int? c = h ? 3 : (int?)null; t -= c ?? 10; return t; }", 20, false)]
    public void ABranchingCompoundAssignmentRunsLikeTheCompiledCode(string member, int argument, bool flag)
    {
        ArgumentNullException.ThrowIfNull(member);
        using var subject = TypedProgramSubject.Create(member);
        var lowered = subject.Lower();
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        object[] arguments = member.StartsWith("long", StringComparison.Ordinal) ? [(long)argument, flag] :
            member.StartsWith("uint", StringComparison.Ordinal) ? [(uint)argument, flag] :
            member.StartsWith("byte", StringComparison.Ordinal) ? [(byte)argument, flag] :
            member.StartsWith("short", StringComparison.Ordinal) ? [(short)argument, flag] : [argument, flag];
        var expected = subject.Invoke([.. arguments]);
        var execution = subject.Execute(lowered, [.. arguments]);
        Assert.That(execution.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
        Assert.That(execution.ConsumedApproximation, Is.False);
        Assert.That(execution.ReturnValue!.IntegerNumericValue,
            Is.EqualTo(new BigInteger(System.Convert.ToInt64(expected, System.Globalization.CultureInfo.InvariantCulture))));
    }

    // A fault in the operator or the right-hand side is the fault the compiled code has.
    [TestCase("int Target(int t, bool h) { t /= h ? 0 : 1; return t; }", 5, true)]
    [TestCase("int Target(int t, bool h) { t %= h ? 0 : 1; return t; }", 5, true)]
    [TestCase("int Target(int t, bool h) { checked { t += h ? 1 : 2; } return t; }", int.MaxValue, true)]
    [TestCase("int Target(int t, bool h) { checked { t *= h ? 2 : 3; } return t; }", int.MaxValue, false)]
    [TestCase("int Target(int t, bool h) { unchecked { t += h ? 1 : 2; } return t; }", int.MaxValue, true)]
    public void ABranchingCompoundAssignmentFaultsLikeTheCompiledCode(string member, int argument, bool flag)
    {
        ArgumentNullException.ThrowIfNull(member);
        using var subject = TypedProgramSubject.Create(member);
        var lowered = subject.Lower();
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var expected = subject.Invoke([argument, flag]);
        var execution = subject.Execute(lowered, [argument, flag]);
        if (expected is Exception exception)
        {
            Assert.That(execution.Status, Is.EqualTo(IrProgramExecutionStatus.Exception));
            Assert.That(execution.Exception!.Kind, Is.EqualTo(exception is DivideByZeroException ? IrExceptionKind.DivideByZero : IrExceptionKind.Overflow));
        }
        else
        {
            Assert.That(execution.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
            Assert.That(execution.ReturnValue!.IntegerNumericValue, Is.EqualTo(new BigInteger((int)expected!)));
        }
    }

    // A string, a floating-point value and a nullable integer keep the earlier refusal.
    [TestCase("string Target(string t, bool h) { t += h ? \"a\" : \"b\"; return t; }")]
    [TestCase("double Target(double t, bool h) { t += h ? 1.5 : 2.5; return t; }")]
    [TestCase("int? Target(int? t, bool h) { t += h ? 1 : 2; return t; }")]
    public void ABranchingCompoundAssignmentOfAnotherTypeIsRefused(string member)
    {
        ArgumentNullException.ThrowIfNull(member);
        using var subject = TypedProgramSubject.Create(member);
        Assert.That(subject.Lower().IsExact, Is.False);
    }
}
