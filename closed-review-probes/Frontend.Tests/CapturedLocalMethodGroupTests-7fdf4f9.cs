using NUnit.Framework;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class CapturedLocalMethodGroupTests
{
    [TestCase("System.Func<int> Target(int value) { int Read() => value; return Read; }")]
    [TestCase("System.Func<int> Target(int value) { int copy = value; int Read() => copy; return Read; }")]
    [TestCase("System.Func<int> Target(string value) { int Read() => value.Length; return Read; }")]
    [TestCase("System.Action Target() { void Callback() { } return Callback; }")]
    [TestCase("System.Func<int> Target(int value) { int Read() => value; value++; return Read; }")]
    [TestCase("System.Action Target(int value) { void Change() { value++; } return Change; }")]
    [TestCase("System.Func<int> Target<T>(int value) { int Read() => value; return Read; }")]
    [TestCase("System.Func<int> Target<T>(string value) { int Read() => value.Length; return Read; }")]
    public void ReadOnlyLocalMethodGroupLowers(string member)
    {
        using var subject = TypedProgramSubject.Create(member);
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
    }

    [TestCase("System.Func<int> Target(int value) { int Read() => value; void Change() { value++; } return Read; }")]
    [TestCase("System.Action Target(int value) { void Change() { System.Threading.Interlocked.Increment(ref value); } return Change; }")]
    [TestCase("System.Func<int> Target(int value) { int Other() => value; int Read() => Other(); return Read; }")]
    [TestCase("System.Func<int> Target(int value) { System.Action other = () => System.GC.KeepAlive(value); int Read() => value; return Read; }")]
    public void MutableOrTransitiveCapturesRemainExcluded(string member)
    {
        using var subject = TypedProgramSubject.Create(member);
        Assert.That(subject.LowerSourceCalls(false, opaqueCalls: true).IsExact, Is.False);
    }

    [Test]
    public void CapturedReadAcrossAnOpaqueCallStillLowers()
    {
        using var subject = TypedProgramSubject.Create("int Target(int n) { int value = n; int Read() => value; " +
            "System.Func<int> callback = Read; if (value == 1) { System.GC.KeepAlive(callback); return value; } return 1; }");
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
    }

    [Test]
    public void CapturedStringAcrossAnOpaqueCallStillLowers()
    {
        using var subject = TypedProgramSubject.Create("string Target(string value) { int Read() => value.Length; " +
            "System.Func<int> callback = Read; System.GC.KeepAlive(callback); return value; }");
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
    }

    [TestCase("int Target(int n) { int value = n; void Local() { value++; } System.Action callback = Local; callback(); return value; }")]
    public void CapturedWriteThroughLocalFunctionStillLowers(string member)
    {
        using var subject = TypedProgramSubject.Create(member);
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
    }

    [Test]
    public void DirectMutatingLocalCallRemainsExcluded()
    {
        using var subject = TypedProgramSubject.Create("int Target(int n) { int value = n; void Local() { value++; } " +
            "Local(); System.Action callback = Local; return value; }");
        Assert.That(subject.LowerSourceCalls(false, opaqueCalls: true).IsExact, Is.False);
    }

    [TestCase(false)]
    [TestCase(true)]
    public void CapturedReadInAFilterSharedFrameLowers(bool nested)
    {
        var member = "int Target(int n) { try { return " + (nested ? "Middle()" : "Helper()") +
            "; } catch (System.Exception) when (n > 0) { return 1; } } " +
            (nested ? "static int Middle() => Helper(); " : "") +
            "static int Helper() { int value = 1; int Read() => value; System.Func<int> callback = Read; " +
            "if (value == 1) { System.GC.KeepAlive(callback); return value; } return 1; }";
        using var subject = TypedProgramSubject.Create(member);
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
    }

    [Test]
    public void ControlFlowGraphRetainsLocalFunctionInUnreachableArm()
    {
        using var subject = TypedProgramSubject.Create("int Target(int n) { if (false) { int Local() => n; " +
            "System.Func<int> callback = Local; System.GC.KeepAlive(callback); } return n; }");
        Assert.That(subject.Graph.LocalFunctions.Any(static function => function.Name == "Local"), Is.True);
    }
}
