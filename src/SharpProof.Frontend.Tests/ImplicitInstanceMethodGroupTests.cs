using NUnit.Framework;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class ImplicitInstanceMethodGroupTests
{
    [TestCase("System.Action Target(Other receiver) => receiver.Callback;", "public sealed class Other { public void Callback() { } }")]
    [TestCase("System.Func<int, int> Target(Other receiver) => receiver.Callback;", "public sealed class Other { public int Callback(int value) => value + 1; }")]
    public void NonvirtualSourceBindingLowers(string member, string additionalSource)
    {
        using var subject = TypedProgramSubject.Create(member, additionalSource);
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
    }

    [TestCase("System.Action Target(Other receiver) => receiver.Callback;", "public class Other { public virtual void Callback() { } }")]
    [TestCase("System.Action Target(Other receiver) => receiver.Callback<int>;", "public class Other { public void Callback<T>() { } }")]
    [TestCase("System.Action Target(Other<int> receiver) => receiver.Callback;", "public class Other<T> { public void Callback() { } }")]
    [TestCase("System.Action Target(Outer<int>.Inner receiver) => receiver.Callback;", "public class Outer<T> { public class Inner { public void Callback() { } } }")]
    [TestCase("System.Action Target(Other receiver) => receiver.Callback;", "public struct Other { public void Callback() { } }")]
    [TestCase("System.Action Target(Other receiver) => receiver.Callback;", "public class Other { } public static class Extensions { public static void Callback(this Other receiver) { } }")]
    [TestCase("System.Action<T> Target<T>(Other receiver) where T : class => receiver.Callback;", "public class Other { public void Callback(object value) { } }")]
    [TestCase("RefDelegate Target(Other receiver) => receiver.Callback;", "public delegate void RefDelegate(ref int value); public class Other { public void Callback(ref int value) { } }")]
    public void ExcludedTargetsStillAbstain(string member, string additionalSource)
    {
        using var subject = TypedProgramSubject.Create(member, additionalSource);
        Assert.That(subject.LowerSourceCalls(false, opaqueCalls: true).IsExact, Is.False);
    }
}
