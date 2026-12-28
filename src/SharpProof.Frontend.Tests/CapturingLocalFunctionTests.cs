using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

// A local function called from its owner shares the owner's variables.
// Each case runs on the CLR and through the lowered program, which must agree.
[TestFixture]
public sealed class CapturingLocalFunctionTests
{
    [TestCase("int Target(int x) { var y = x * 2; return Add(1); int Add(int z) => y + z + x; }", 3, 10)]
    // The function reads the variable, not a copy: the second call sees the new value.
    [TestCase("int Target(int x) { var y = x; var a = Get(); y = 10; return a * 100 + Get(); int Get() => y; }", 3, 310)]
    [TestCase(
        "int Target(int x) { var s = 0; var i = 0; while (i < 3) { s += Square(); i++; } return s + x; int Square() => i * i; }",
        1,
        6
    )]
    [TestCase(
        "int Target(int x) { var limit = x; return Clamp(5) + Clamp(-5); int Clamp(int v) { if (v > limit) { return limit; } return v < -limit ? -limit : v; } }",
        2,
        0
    )]
    [TestCase("int Target(int x) { var y = x; Bump(); return y; void Bump() { y++; } }", 3, 4)]
    [TestCase("int Target(int x) { var y = x; Set(); return y; void Set() => y = 7; }", 3, 7)]
    [TestCase(
        "int Target(int x) { var y = x; Bump(); var before = Read(); Bump(); return before * 10 + Read(); void Bump() { y++; } int Read() => y; }",
        3,
        45
    )]
    [TestCase("int Target(int x) { Bump(); return x; void Bump() { x++; } }", 3, 4)]
    [TestCase("int Target(int x) { Set(1); return x; void Set(int n) { x = n > 0 ? 7 : 8; } }", 3, 7)]
    [TestCase("int Target(int x) { var y = x; return Bump() + y; int Bump() => ++y; }", 3, 8)]
    [TestCase("int Target(int x) { var y = x; var i = 0; while (i < 3) { Bump(); i++; } return y; void Bump() { y += 2; } }", 1, 7)]
    [TestCase("int Target(int x) { var y = x; Set(2); return y; void Set(int n) { y = n == 2 ? 7 : 8; } }", 3, 7)]
    [TestCase("int Target(int x) { int y; Set(); return y; void Set() { y = x + 1; } }", 3, 4)]
    [TestCase("int Target(int x) { bool enabled = false; Set(); return enabled ? x : 0; void Set() { enabled = true; } }", 3, 3)]
    public void CapturesReplayLikeTheRuntime(string members, int input, int expected)
    {
        System.ArgumentNullException.ThrowIfNull(members);

        using var subject = TypedProgramSubject.Create(members);

        Assert.That(subject.Invoke([input]), Is.EqualTo(expected));

        var lowered = subject.LowerSourceCalls();

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());

        var replay = subject.Execute(lowered, [input]);

        Assert.That(replay.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
        Assert.That(replay.ConsumedApproximation, Is.False);
        Assert.That(replay.ReturnValue!.IntegerNumericValue, Is.EqualTo(new System.Numerics.BigInteger(expected)));
    }

    // A write to a non-scalar captured variable, a capture through another capturing
    // local function, a nested lambda and a by-reference parameter are not admitted.
    [TestCase("int Target(int x) { string y = \"a\"; Set(); return y.Length; void Set() => y = \"bc\"; }")]
    [TestCase("int Target(int x) { var y = x; Bump(); return y; void Bump() { ref int alias = ref y; alias++; } }")]
    [TestCase("int Target(int x) { var y = x; System.Action f = Bump; f(); return y; void Bump() { y++; } }")]
    [TestCase("int Target(int x) { return Read(); int Read() { System.Action f = System.Console.Beep; return x; } }")]
    [TestCase("int Target(int x) { var y = x; Bump(); return y; void Bump() { void Nested() { y++; } Nested(); } }")]
    [TestCase("int Target(int x) { return Outer(); int Outer() => Inner() + 1; int Inner() => x; }")]
    [TestCase("int Target(int x) { return Make()(); System.Func<int> Make() => () => x; }")]
    // A ref argument may alias a capture: the write through it is visible to the capture read.
    [TestCase("int Target(int x) { var y = x; return Set(ref y); int Set(ref int z) { z = 7; return y; } }")]
    [TestCase("int Target(int x) { var y = x; return Read(in y); int Read(in int z) => z + y; }")]
    public void OtherCapturesClose(string members)
    {
        System.ArgumentNullException.ThrowIfNull(members);

        using var subject = TypedProgramSubject.Create(members);

        Assert.That(subject.LowerSourceCalls().IsExact, Is.False);
    }
}
