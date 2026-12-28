using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

// A cast, type test or array store that may ask an IDynamicInterfaceCastable
// object for an interface runs that object's code.
[TestFixture]
public sealed class DynamicInterfaceCastLoweringTests
{
    private const string Types = """
         public interface IFoo { }
        public interface IBar { }
        public class Base { }
        public sealed class Sealed { }
        public class Plain : IFoo { }
        public struct Point { }
        public interface IHas { int X { get; } }
        public class Castable : System.Runtime.InteropServices.IDynamicInterfaceCastable
        {
            public bool IsInterfaceImplemented(System.RuntimeTypeHandle type, bool throwIfNotImplemented) => true;
            public System.RuntimeTypeHandle GetInterfaceImplementation(System.RuntimeTypeHandle type) => default;
        }
        """;

    private static readonly string[] Asking =
    [
        "bool Target(object o) => o is IFoo;",
        "bool Target(object o) => o is not IFoo;",
        "bool Target(Base o) => o is IFoo;",
        "bool Target(IBar o) => o is IFoo;",
        "bool Target(object o) => o is IFoo f;",
        "bool Target(object o) => o is IFoo { };",
        "bool Target(object o) => o is IFoo or IBar;",
        "bool Target(object o) => o is not (IFoo or null);",
        "object? Target(object o) => o as IFoo;",
        "bool Target(object o) { var f = (IFoo)o; return true; }",
        "bool Target<T>(T o) => o is IFoo;",
        "bool Target<T>(T o) => o is null or IFoo;",
        "bool Target<T>(object o) => o is T and not string;",
        "void Target(IFoo[] a, IFoo f) { a[0] = f; }",
        "void Target(object[] a, object f) { a[0] = f; }",
        "void Target(IFoo f) { var a = new IFoo[] { f }; }",
        "bool Target(object o) => o is IHas { X: 1 };",
        "bool Target<T>(T o) => o is IFoo _;",
        "bool Target<T, U>(T o) => o is U;",
        "bool Target() => new Castable() is IFoo;",
    ];

    // Each of these lowers only where an unknown call may stand for the check.
    private static readonly string[] AskingWithModels =
    [
        "void Target(IFoo f) { var a = new System.Collections.Generic.List<IFoo>(); a.Add(f); }",
        "void Target(System.Collections.Generic.List<IFoo> a, IFoo f) { a.Add(f); }",
        "void Target(System.Collections.Generic.List<IFoo> a, IFoo f) { a[0] = f; }",
        "void Target(System.Collections.Generic.Stack<IFoo> a, IFoo f) { a.Push(f); }",
        "void Target(System.Collections.Generic.Queue<IFoo> a, IFoo f) { a.Enqueue(f); }",
        "void Target(IFoo f) { System.Collections.Generic.IReadOnlyList<IFoo> a = [f]; }",
    ];

    private static readonly string[] NotAsking =
    [
        "bool Target(Sealed o) => o is IFoo;",
        "bool Target(object o) => o is Base;",
        "bool Target<T>(T o) => o is object;",
        "bool Target<T>(T o) where T : struct => o is IFoo or int;",
        "bool Target<T>(object o) where T : struct => o is T or string;",
        "bool Target(Plain o) => o is IFoo;",
        "bool Target(string o) => o is System.IComparable;",
        "bool Target(int[] o) => o is System.Collections.IList;",
        "void Target() { var a = new IFoo[] { new Plain() }; }",
        "void Target() { var a = new IFoo[] { null! }; }",
        "void Target(object o) { var a = new object[] { o }; }",
        "void Target(Sealed[] a, Sealed s) { a[0] = s; }",
        "void Target(IFoo[] a) { a[0] = null!; }",
    ];

    [TestCaseSource(nameof(Asking))]
    public void AnInterfaceCheckIsAnUnknownCall(string member)
    {
        using var subject = TypedProgramSubject.Create(member + Types, admitsUnknownCalls: true);
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        Assert.That(InterfaceCasts(subject, lowering), Is.Not.Empty.And.All.EqualTo(IrOpaqueCallEffects.All));
    }

    [TestCaseSource(nameof(AskingWithModels))]
    public void AStoreIntoAnInterfaceCollectionIsAnUnknownCall(string member)
    {
        using var subject = TypedProgramSubject.Create(member + Types, admitsUnknownCalls: true);
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        Assert.That(InterfaceCasts(subject, lowering), Is.Not.Empty);
    }

    [TestCaseSource(nameof(Asking))]
    [TestCaseSource(nameof(AskingWithModels))]
    public void WithoutUnknownCallsAnInterfaceCheckIsNotExact(string member)
    {
        using var subject = TypedProgramSubject.Create(member + Types, admitsUnknownCalls: true);
        var lowering = subject.LowerSourceCalls(false);

        Assert.That(lowering.IsExact, Is.False);
    }

    [TestCaseSource(nameof(NotAsking))]
    public void ACheckThatRunsNoObjectCodeHasNoCall(string member)
    {
        using var subject = TypedProgramSubject.Create(member + Types, admitsUnknownCalls: true);
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        Assert.That(InterfaceCasts(subject, lowering), Is.Empty);
    }

    private static IrOpaqueCallEffects[] InterfaceCasts(TypedProgramSubject subject, FrontendProgramLoweringResult lowering)
    {
        return
        [
            .. lowering
                .Program.Blocks.SelectMany(static block => block.Instructions)
                .OfType<IrCallInstruction>()
                .Where(call => subject.Factory.GetString(subject.Factory.GetMemberInfo(call.Member).Name) == "opaque-call:interface-cast")
                .Select(call => IrOpaqueCallSite.Effects(subject.Factory, call.Operation)),
        ];
    }
}
