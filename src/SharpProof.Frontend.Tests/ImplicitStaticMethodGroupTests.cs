using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class ImplicitStaticMethodGroupTests
{
    [Test]
    public void SourceMethodGroupIsAnUnknownPossiblyCachedDelegate()
    {
        using var subject = TypedProgramSubject.Create(
            "System.Action Target() => Callback; static void Callback() { throw new System.Exception(); }");
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        var instructions = lowering.Program.Blocks.SelectMany(block => block.Instructions).ToArray();
        Assert.That(instructions.OfType<IrCallInstruction>(), Is.Not.Empty);
        Assert.That(instructions.OfType<IrHavocInstruction>().Any(havoc => havoc.Origin == IrHavocOrigin.Approximation), Is.True);
    }

    [TestCase("System.Action Target() => System.GC.Collect;", "")]
    [TestCase("System.Action Target() => Callback<int>; static void Callback<T>() { }", "")]
    [TestCase("System.Func<int> Target() => Callback; static int Callback() => 1;", "")]
    [TestCase("System.Action Target(Other receiver) => receiver.Callback;", "public sealed class Other { public void Callback() { } }")]
    [TestCase("System.Action Target<T>() where T : I => T.Callback;", "public interface I { static abstract void Callback(); }")]
    [TestCase("System.Action Target() => Outer<int>.Inner.Callback;", "public static class Outer<T> { public static class Inner { public static void Callback() { } } }")]
    [TestCase("System.Action Target() => Other.Callback;", "public static class Other { static Other() { throw new System.Exception(); } public static void Callback() { } }")]
    public void UncertifiedBindingsRemainUnsupported(string member, string additionalSource)
    {
        using var subject = TypedProgramSubject.Create(member, additionalSource);
        Assert.That(subject.LowerSourceCalls(false, opaqueCalls: true).IsExact, Is.False);
    }
}
