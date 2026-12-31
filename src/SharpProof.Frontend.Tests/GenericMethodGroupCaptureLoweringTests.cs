using NUnit.Framework;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class GenericMethodGroupCaptureLoweringTests
{
    private const string Types = """
        public interface ICounter { void Bump(); int ReadCount(); int Count { get; } }
        public struct GenericBox<T>
        {
            public int Count;
            public T Item;
            public void Bump() { Count++; }
            public int Read() => Count;
        }
        public class GenericHolder<T>
        {
            public int Count;
            public void Bump() { Count++; }
        }
        public class Holder
        {
            public GenericBox<int> Box;
        }
        public class CounterBase
        {
            public int Count;
            public virtual void Bump() { Count++; }
        }
        public class PlainCounter
        {
            public int Count;
            public void Bump() { Count++; }
        }
        public static class Helper
        {
            public static void RunAction(System.Action a) => a();
            public static int Run(System.Func<int> f) => f();
        }
        """;

    // A method-group delegate captures a copy of a value-type receiver (or the
    // heap reference itself), so invoking it cannot stale the owner's variable
    // the way a lambda sharing the closure cell can. These cases therefore
    // need no cell forgetting at the invocation boundary.
    [TestCase("int Target<T>(T value) where T : ICounter { System.Action f = value.Bump; f(); return value.Count; }")]
    [TestCase("int Target<T>(T value) where T : struct, ICounter { System.Action f = value.Bump; f(); return value.Count; }")]
    [TestCase("int Target<T>(GenericBox<T> box) { System.Action f = box.Bump; f(); return box.Count; }")]
    [TestCase("int Target(GenericBox<int> box) { System.Action f = box.Bump; f(); return box.Count; }")]
    [TestCase("int Target<T>(T value) where T : ICounter { Helper.RunAction(value.Bump); return value.Count; }")]
    [TestCase("int Target<T>(GenericBox<T> box) { Helper.RunAction(box.Bump); return box.Count; }")]
    [TestCase("int Target<T>(T value) where T : ICounter { System.Func<int> f = value.ReadCount; return f() + value.Count; }")]
    [TestCase("int Target(Holder h) { System.Action f = h.Box.Bump; f(); return h.Box.Count; }")]
    [TestCase("int Target<T>(GenericHolder<T> holder) { System.Action f = holder.Bump; f(); return holder.Count; }")]
    [TestCase("int Target<T>(T value) where T : ICounter { System.Action f = value.Bump; Helper.RunAction(() => { }); f(); return value.Count; }")]
    [TestCase("int Target<T>(T value) where T : CounterBase { System.Action f = value.Bump; f(); return value.Count; }")]
    [TestCase("int Target<T>(T value) where T : ICounter { var local = value; System.Action f = local.Bump; f(); return local.Count; }")]
    [TestCase("System.Action Target<T>(T value) where T : ICounter => value.Bump;")]
    [TestCase("int Target<T>(T value) where T : ICounter { System.Action f = new System.Action(value.Bump); f(); return value.Count; }")]
    [TestCase("int Target<T>(T value) where T : PlainCounter { System.Action f = new System.Action(value.Bump); f(); return value.Count; }")]
    [TestCase("int Target(PlainCounter value) { System.Action f = new System.Action(value.Bump); f(); return value.Count; }")]
    public void AMethodGroupOnAGenericValueReceiverLowersExactly(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member, Types);
        var lowered = subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true);

        Assert.That(
            lowered.IsExact,
            Is.True,
            string.Join(", ", lowered.Abstentions.Select(static item => item.Reason)));
    }
}
