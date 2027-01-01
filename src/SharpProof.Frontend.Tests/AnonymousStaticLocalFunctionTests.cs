using NUnit.Framework;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class AnonymousStaticLocalFunctionTests
{
    [TestCase("System.Action Target() { static void Local() { } return () => Local(); }")]
    [TestCase("System.Action Target() => () => { static void Local() { } Local(); };")]
    [TestCase("System.Action Target() => () => { int local = 0; void Inner() { local++; } System.Action d = Inner; d(); };")]
    [TestCase(
        "System.Func<int> Target(int value) { static int Id(int x) => x; System.Func<int> result = () => Id(value); return result; }"
    )]
    public void StaticLocalFunctionsDoNotAddCapturedStorage(string member)
    {
        using var subject = TypedProgramSubject.Create(member);
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
    }

    [TestCase("System.Func<int> Target(int n) { int Read() => n; return () => Read(); }")]
    [TestCase("System.Func<System.Func<int>> Target(int n) { int Read() => n; return () => Read; }")]
    [TestCase("System.Func<int> Target(int n) { int saved = n + 1; int Read() => saved; int Wrap() => Read(); return () => Wrap(); }")]
    [TestCase("System.Func<int> Target(int n) { int Read() => n; int Wrap() => Read(); return Wrap; }")]
    public void DelegatesCanReachStableStorageThroughLocalFunctions(string member)
    {
        using var subject = TypedProgramSubject.Create(member);
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
    }

    [TestCase("System.Action Target() { int value = 0; void Local() { value++; } return () => Local(); }")]
    [TestCase("System.Action Target() { int value = 0; void Local() { value++; } return () => { System.Action d = Local; d(); }; }")]
    [TestCase("System.Func<int> Target(int n) { int Read() => n; System.Func<int> f = () => Read(); n++; return f; }")]
    [TestCase("System.Func<int> Target(int n) { int Read() => ++n; int Wrap() => Read(); return Wrap; }")]
    [TestCase(
        "System.Func<int> Target(int n) { int Read() => n; int Wrap() { int first = Read(); System.Func<int> next = () => Read(); return first + next(); } return () => Wrap(); }"
    )]
    public void MutableOrUntrackedCapturesStillAbstain(string member)
    {
        using var subject = TypedProgramSubject.Create(member);

        Assert.That(subject.LowerSourceCalls(false, opaqueCalls: true).IsExact, Is.False);
    }

    [Test]
    public void ALambdaMayPassACapturedScalarByReference()
    {
        using var subject = TypedProgramSubject.Create(
            "int Target() { int value = 0; static void Bump(ref int x) { x++; } System.Action f = () => Bump(ref value); f(); return value; }"
        );
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
    }
}
