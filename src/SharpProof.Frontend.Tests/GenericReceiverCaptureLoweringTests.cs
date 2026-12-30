using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class GenericReceiverCaptureLoweringTests
{
    private const string Types = """
        public interface ICounter { void Bump(); int Count { get; } }
        public struct GenericBox<T>
        {
            public int Count;
            public T Item;
            public void Bump() { Count++; }
            public int Read() => Count;
        }
        public struct PlainBox
        {
            public int Count;
            public void Bump() { Count++; }
        }
        public static class Helper
        {
            public static int Run(System.Func<int> f) => f();
        }
        """;

    [TestCase("int Target(GenericBox<int> box) { System.Func<int> f = () => { box.Bump(); return box.Count; }; f(); return box.Count; }", "box")]
    [TestCase("int Target<T>(GenericBox<T> box) { System.Func<int> f = () => { box.Bump(); return box.Count; }; f(); return box.Count; }", "box")]
    [TestCase("int Target(GenericBox<int> box) { System.Func<int> f = () => { box.Count++; return box.Count; }; f(); return box.Count; }", "box")]
    [TestCase("int Target<T>(GenericBox<T> box) { System.Func<int> f = () => { box.Count = box.Count + 1; return box.Count; }; f(); return box.Count; }", "box")]
    [TestCase("int Target<T>(GenericBox<T> box) { System.Func<int> f = () => { box.Item = default; return box.Count; }; f(); return box.Count; }", "box")]
    [TestCase("int Target<T>(T value) where T : ICounter { System.Func<int> f = () => { value.Bump(); return value.Count; }; f(); return value.Count; }", "value")]
    [TestCase("int Target<T>(T value) where T : struct, ICounter { System.Func<int> f = () => { value.Bump(); return value.Count; }; f(); return value.Count; }", "value")]
    [TestCase("int Target<T>(GenericBox<T> box) { var local = box; System.Func<int> f = () => { local.Bump(); return local.Count; }; f(); return local.Count; }", "local")]
    [TestCase("int Target(GenericBox<int> box) { Helper.Run(() => { box.Bump(); return box.Count; }); return box.Count; }", "box")]
    [TestCase("int Target<T>(T value) where T : ICounter { Helper.Run(() => { value.Bump(); return value.Count; }); return value.Count; }", "value")]
    [TestCase("int Target(GenericBox<int> box) { Helper.Run(() => { box.Count++; return box.Count; }); return box.Count; }", "box")]
    [TestCase("int Target(PlainBox box) { System.Func<int> f = () => { box.Bump(); return box.Count; }; f(); return box.Count; }", "box")]
    public void ACapturedGenericValueReceiverIsForgottenAtTheCallback(string member, string cellName)
    {
        ArgumentNullException.ThrowIfNull(member);
        ArgumentNullException.ThrowIfNull(cellName);

        using var subject = TypedProgramSubject.Create(member, Types);
        var lowered = subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true);

        Assert.That(
            lowered.IsExact,
            Is.True,
            string.Join(", ", lowered.Abstentions.Select(static item => item.Reason)));

        var cell = cellName == "local"
            ? subject.Context.Variables.Single(static binding => binding.Symbol.Name == "local").Variable
            : subject.Context.Parameters[0].Current;
        var writes = lowered
            .Program.Blocks.SelectMany(static block => block.Instructions)
            .OfType<IrAssignInstruction>()
            .Where(assign => assign.Target == cell && assign.Value is IrVariableTerm source &&
                subject.Factory.GetString(subject.Factory.GetVariableInfo(source.Variable).Name)
                    .StartsWith("reference-alias:", StringComparison.Ordinal))
            .ToArray();
        Assert.That(writes, Is.Not.Empty, "the captured cell must be forgotten at the callback boundary");
    }
}
