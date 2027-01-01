using System.Collections.Immutable;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class MethodGroupRefusalRegressionTests
{
    [TestCase("return new System.Action(Callbacks.Run<int>);", "public static class Callbacks { public static void Run<T>() {} }")]
    [TestCase("return new System.Action(Callbacks<int>.Run);", "public static class Callbacks<T> { public static void Run() {} }")]
    [TestCase("return new(Callbacks.Run);", "public static class Callbacks { public static void Run() {} }")]
    [TestCase("static void Local() {} return new System.Action(Local);", "")]
    public void ExplicitMethodGroupsAllocateFreshDelegates(string body, string declarations)
    {
        using var subject = TypedProgramSubject.Create("System.Action Target() { " + body + " }", declarations);
        Assert.That(subject.Invoke([]), Is.Not.SameAs(subject.Invoke([])));

        var lowered = subject.LowerSourceCalls();
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var allocation = lowered.Program.Blocks.SelectMany(block => block.Instructions).OfType<IrAllocationInstruction>().Single();
        Assert.That(IrStaticDelegateAllocationSite.Matches(subject.Factory, allocation), Is.True);
    }

    [TestCase("new System.Action(input)")]
    [TestCase("new(input)")]
    public void ExplicitDelegateCopiesWrapTheInputWithoutInvokingIt(string expression)
    {
        using var subject = TypedProgramSubject.Create("System.Action Target(System.Action input) => " + expression + ";");
        var calls = 0;
        System.Action input = () => calls++;
        var wrapped = (System.Action)subject.Invoke([input])!;
        Assert.That(calls, Is.Zero);
        Assert.That(wrapped, Is.Not.SameAs(input));
        Assert.That(wrapped.Target, Is.SameAs(input));
        wrapped();
        Assert.That(calls, Is.EqualTo(1));
        Assert.That(subject.Invoke([null!]), Is.TypeOf<ArgumentException>());

        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var instructions = lowered.Program.Blocks.SelectMany(block => block.Instructions);
        Assert.That(instructions.OfType<SharpProof.Ir.IrAllocationInstruction>().Count(), Is.EqualTo(1));
        var captures = instructions
            .OfType<SharpProof.Ir.IrWriteInstruction>()
            .Where(store => store.Field is { } field && SharpProof.Ir.IrDelegateCaptureSite.IsTargetField(subject.Factory, field));
        Assert.That(captures.Count(), Is.EqualTo(1));
    }

    [TestCase("System.AsyncCallback")]
    [TestCase("System.Func<int>")]
    public void ExplicitDelegateCopiesCanBeArguments(string type)
    {
        using var subject = TypedProgramSubject.Create(
            "void Target(" + type + " input) { System.GC.KeepAlive(new " + type + "(input)); }"
        );
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
    }

    [TestCase("System.Action unused = new System.Action(input);")]
    [TestCase("_ = new System.Action(input);")]
    public void ExplicitDelegateCopiesCanBeErasedWhenUnused(string statement)
    {
        using var subject = TypedProgramSubject.Create("int Target(System.Action input) { " + statement + " return 42; }");
        Assert.That(subject.Invoke([null!]), Is.EqualTo(42));
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        Assert.That(lowered.Program.Blocks.SelectMany(block => block.Instructions).OfType<SharpProof.Ir.IrAllocationInstruction>(), Is.Empty);
    }

    [TestCase("System.Action Target(string s) { return s.Bump; }")]
    [TestCase("System.Action Target(string s) { return new System.Action(s.Bump); }")]
    [TestCase("System.Action Target(string s) { return Next(s).Bump; } static string Next(string s) => s;")]
    [TestCase("System.Action Target() { return ((string)null).Bump; }")]
    [TestCase("System.Action Target(string s) { var local = s; return local.Bump; }")]
    [TestCase("System.Action Target(string s) { return (s ?? string.Empty).Bump; }")]
    [TestCase("System.Action Target(string s) { return new System.Action((s ?? string.Empty).Bump); }")]
    [TestCase("System.Action Target(bool pick, string a, string b) => (pick ? a : b).Bump;")]
    [TestCase("System.Action Target(bool pick, string a, string b) => new System.Action((pick ? a : b).Bump);")]
    [TestCase("System.Action Target(bool pick, string a, string b) => (pick ? a ?? b : b).Bump;")]
    [TestCase("System.Action Target(string s) { return Next(s ?? string.Empty).Bump; } static string Next(string s) => s;")]
    [TestCase("System.Action Target(string s, string other) => Next(s ?? other).Bump; static string Next(string s) => s;")]
    [TestCase("System.Action Target(object item) => (item as string).Bump;")]
    [TestCase("System.Action Target(string value, string next) => new System.Action((value = next).Bump);")]
    public void ClosedExtensionGroupsCaptureTheirReceiver(string members)
    {
        using var subject = TypedProgramSubject.Create(members, "public static class Ext { public static void Bump(this string s) { } }");
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());

        var instructions = lowered.Program.Blocks.SelectMany(block => block.Instructions);
        var captures = instructions
            .OfType<SharpProof.Ir.IrWriteInstruction>()
            .Where(store => store.Field is { } field && SharpProof.Ir.IrDelegateCaptureSite.IsTargetField(subject.Factory, field));

        Assert.That(captures.Count(), Is.EqualTo(1));
    }

    [TestCase(true, "left", "right")]
    [TestCase(false, "left", "right")]
    [TestCase(true, null, "right")]
    [TestCase(false, "left", null)]
    public void CapturedExtensionReceiverMatchesTheSelectedRuntimeValue(bool pick, string? left, string? right)
    {
        using var subject = TypedProgramSubject.Create(
            "System.Action Target(bool pick, string a, string b) => (pick ? a ?? b : b).Bump;",
            "public static class Ext { public static void Bump(this string s) { } }");
        var action = (System.Action)subject.Invoke([pick, left!, right!])!;
        Assert.That(action.Target, Is.SameAs(pick ? left ?? right : right));
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());

        var factory = subject.Factory;
        var inputs = ImmutableDictionary<IrVarId, IrValue>.Empty
            .Add(subject.Context.Parameters[0].Entry, factory.CreateBooleanValue(pick))
            .Add(subject.Context.Parameters[1].Entry, Text(left))
            .Add(subject.Context.Parameters[2].Entry, Text(right));
        var captured = new List<IrValue>();
        var replay = new IrProgramInterpreter(factory).Execute(
            lowered.Program, inputs, 1000,
            new IrProgramReplayOptions(static _ => null)
            {
                CompletedInstructionObserver = (instruction, value, _) =>
                {
                    if (instruction is IrWriteInstruction { Field: { } field } && IrDelegateCaptureSite.IsTargetField(factory, field))
                    { captured.Add(value!); }
                }
            },
            TestContext.CurrentContext.CancellationToken);
        Assert.That(replay.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
        Assert.That(captured.Single().Payload, Is.SameAs(action.Target));

        IrValue Text(string? value) => value == null
            ? factory.CreateNullValue(factory.StringType) : factory.CreateStringValue(value);
    }

    [TestCase(true)]
    [TestCase(false)]
    public void OnlyTheSelectedExtensionReceiverRunsAndItRunsOnce(bool pick)
    {
        using var subject = TypedProgramSubject.Create(
            """
            int Target(bool pick)
            {
                int count = 0;
                System.Action unused = (pick ? Next(++count) : Next(++count)).Bump;
                return count;
            }
            static string Next(int n) => "value";
            """,
            "public static class Ext { public static void Bump(this string s) { } }");
        Assert.That(subject.Invoke([pick]), Is.EqualTo(1));
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var replay = subject.Execute(lowered, [pick]);
        Assert.That(replay.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
        Assert.That(replay.ReturnValue!.Integer, Is.EqualTo(1));
    }

    [TestCase("System.Action<int> Target(string s) { return s.Bump; }")]
    [TestCase("System.Action<int> Target(string s) { return new System.Action<int>(s.Bump); }")]
    public void ClosedExtensionGroupBindsNullToTheSelectedOverload(string members)
    {
        using var subject = TypedProgramSubject.Create(
            members,
            "public static class Ext { public static void Bump(this string s, string value) => throw new System.Exception(); "
                + "public static void Bump(this string s, int value) { if (s != null || value != 7) throw new System.Exception(); } }"
        );
        var action = (System.Action<int>)subject.Invoke([null!])!;
        action(7);

        Assert.That(subject.LowerSourceCalls(false, opaqueCalls: true).IsExact, Is.True);
    }

    [TestCase("System.Action Target(string s) { return s.Bump; }")]
    [TestCase("System.Action Target<T>(T s) where T : class { return s.Bump; }")]
    [TestCase("System.Action Target<T>(T s) where T : class { return new System.Action(s.Bump); }")]
    [TestCase("System.Action Target(int[][] rows) => rows.Bump;")]
    [TestCase("System.Action Target(int[][] rows) => new System.Action(rows.Bump);")]
    public void ClosedExtensionGroupsCaptureReferenceReceiversWithoutANullCheck(string members)
    {
        using var subject = TypedProgramSubject.Create(
            members,
            "public static class Ext { public static void Bump<T>(this T s) where T : class { } }"
        );

        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var instructions = lowered.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();
        Assert.That(instructions.OfType<IrThrowInstruction>(), Is.Empty);
        Assert.That(instructions.OfType<IrCallInstruction>(), Is.Empty);
        var captures = instructions.OfType<IrWriteInstruction>()
            .Where(store => store.Field is { } field && IrDelegateCaptureSite.IsTargetField(subject.Factory, field));
        Assert.That(captures.Count(), Is.EqualTo(1));
    }

    [TestCase("ref")]
    [TestCase("in")]
    public void UnboundByReferenceExtensionMethodsKeepTheirReceiverParameter(string modifier)
    {
        using var subject = TypedProgramSubject.Create(
            "Handler Target() => new Handler(Ext.Bump);",
            $"public delegate void Handler({modifier} int s); public static class Ext {{ public static void Bump(this {modifier} int s) {{ }} }}"
        );
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        Assert.That(lowered.Program.Blocks.SelectMany(block => block.Instructions).OfType<SharpProof.Ir.IrWriteInstruction>(), Is.Empty);
    }

    [TestCase("System.Action Target(string s) { return s.Bump; }")]
    [TestCase("System.Action Target(string s) { return new System.Action(s.Bump); }")]
    public void ClosedExtensionGroupsWithStaticInitRequireOpaqueCalls(string members)
    {
        using var subject = TypedProgramSubject.Create(
            members,
            "public static class Ext { static Ext() { throw new System.Exception(); } public static void Bump(this string s) { } }"
        );

        Assert.That(subject.LowerSourceCalls(false).IsExact, Is.False);
        Assert.That(subject.LowerSourceCalls(false, opaqueCalls: true).IsExact, Is.True);
    }

    [TestCase("int Target() { System.Action a = Next().Bump; return 1; } static string Next() => new string('x', 1);")]
    [TestCase("int Target() { System.Action a = new System.Action(Next().Bump); return 1; } static string Next() => new string('x', 1);")]
    public void DroppedExtensionGroupsEvaluateTheirReceiverOnce(string members)
    {
        using var subject = TypedProgramSubject.Create(members, "public static class Ext { public static void Bump(this string s) { } }");
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());

        var allocations = lowered.Program.Blocks.SelectMany(block => block.Instructions).OfType<SharpProof.Ir.IrAllocationInstruction>();

        Assert.That(allocations.Single().AllocatedType, Is.EqualTo(subject.Factory.StringType));
    }

    [TestCase(
        "int Target(int x) { int before = Holder.Count; System.Action a = Holder.Bump; a(); return Holder.Count == before ? 1 : 0; } sealed class Holder { public static int Count; public static void Bump() { Count++; } }",
        TestName = "StaticScalarCapture"
    )]
    [TestCase(
        "int Target(int x) { var before = Holder.Current; System.Action a = Holder.Replace; a(); return Holder.Current == before ? 1 : 0; } sealed class Holder { public static Node Current = new Node(); public static void Replace() { Current = new Node(); } } sealed class Node { public int Value; }",
        TestName = "StaticReferenceCapture"
    )]
    [TestCase(
        "int Target(int x) { var box = new Box(); int before = box.Count; System.Action a = box.Bump; a(); return box.Count == before ? 1 : 0; } sealed class Box { public int Count; public void Bump() { Count++; } }",
        TestName = "InstanceScalarCapture"
    )]
    [TestCase(
        "int Target(int x) { var box = new Box(); var before = box.Current; System.Action a = box.Replace; a(); return box.Current == before ? 1 : 0; } sealed class Box { public Node Current = new Node(); public void Replace() { Current = new Node(); } } sealed class Node { public int Value; }",
        TestName = "InstanceReferenceCapture"
    )]
    [TestCase(
        "int Target(int x) { Base b = new Derived(); int before = b.Count; System.Action a = b.Bump; a(); return b.Count == before ? 1 : 0; } class Base { public int Count; public virtual void Bump() { } } sealed class Derived : Base { public override void Bump() { Count++; } }",
        TestName = "VirtualScalarCapture"
    )]
    [TestCase(
        "int Target(int x) { Base b = new Derived(); var before = b.Current; System.Action a = b.Replace; a(); return b.Current == before ? 1 : 0; } class Base { public Node Current = new Node(); public virtual void Replace() { } } sealed class Derived : Base { public override void Replace() { Current = new Node(); } } sealed class Node { public int Value; }",
        TestName = "VirtualReferenceCapture"
    )]
    public void MethodGroupDelegateStaysRefused(string members)
    {
        using var subject = TypedProgramSubject.Create(members);
        var lowered = subject.LowerSourceCalls();

        Assert.That(
            lowered.IsExact,
            Is.False,
            "A method-group delegate that mutates its captured state must stay refused until captured storage is modeled. " + members
        );
    }

    [TestCase("int Target(int x) { System.Func<int, int> f = Twice; return x; } static int Twice(int y) { return y + y; }")]
    [TestCase("int Target(int x) { System.Func<int, int> f = Twice; return f(x); } static int Twice(int y) { return y + y; }")]
    [TestCase(
        "int Target(int x) { return Apply(Twice, x); } static int Apply(System.Func<int, int> f, int v) { return f(v); } static int Twice(int y) { return y + y; }"
    )]
    [TestCase("int Target(int x) { return Apply(Other.Twice, x); } static int Apply(System.Func<int, int> f, int v) { return f(v); }")]
    [TestCase(
        "int Target(int x) { return Apply(Twice<int>, x); } static int Apply(System.Func<int, int> f, int v) { return 1; } static T Twice<T>(T y) { return y; }"
    )]
    [TestCase("int Target(int x) { return Apply(Outer.Ext); } static int Apply(System.Func<string, int> f) { return 1; }")]
    [TestCase("int Target(int x) { return Apply(Outer.Ext); } static int Apply(System.Func<string, int> f) { return f(null); }")]
    [TestCase("int Target<T>(T x) { System.Func<T, T> f = Twice<T>; return 1; } static T Twice<T>(T y) { return y; }")]
    [TestCase("int Target(int x) { static int Local(int y) { return y + y; } System.Func<int, int> f = Local; return f(x); }")]
    [TestCase("int Target<T>(T x) { static T Local(T y) { return y; } System.Func<T, T> f = Local; return 1; }")]
    [TestCase("int Target(int x) { System.Func<int, int> f = GenericStatic<int>.Twice; return f(x); }")]
    [TestCase("int Target<T>(T x) { System.Func<T, T> f = GenericStatic<T>.Twice; return 1; }")]
    [TestCase("int Target(int x) { System.Func<int, int> f = EffectfulInit.Twice; return f(x); }")]
    [TestCase("int Target<T>(int x) where T : IStaticOp<T> { System.Func<int, int> f = T.Apply; return f(x); }")]
    [TestCase("int Target<T>(int x) where T : IStaticOp<T> { System.Func<int, int> f = T.Default; return f(x); }")]
    [TestCase("int Target<T>(int x) where T : IStaticOp<T> { System.Func<int, int> f = new System.Func<int, int>(T.Apply); return f(x); }")]
    public void StaticMethodGroupConversionLowersAsAnUnknownReference(string members)
    {
        using var subject = TypedProgramSubject.Create(
            members,
            " public static class Other { public static int Twice(int y) { return y; } }"
                + " public static class Outer { public static int Ext(this string s) { return 1; } }"
                + " public static class GenericStatic<T> { public static T Twice(T y) { return y; } }"
                + " public static class EffectfulInit { static readonly int Seed = System.Environment.ProcessorCount; public static int Twice(int y) { return y + Seed; } }"
                + " public interface IStaticOp<T> { static abstract int Apply(int y); static virtual int Default(int y) { return y; } }"
        );
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention + " :: " + members);

        var instructions = lowered.Program.Blocks.SelectMany(block => block.Instructions).ToArray();

        Assert.That(
            instructions.OfType<SharpProof.Ir.IrHavocInstruction>().Any(havoc => havoc.Origin == SharpProof.Ir.IrHavocOrigin.Approximation),
            Is.True
        );
    }

    [TestCase(
        "int Target(Box box) { System.Func<int, int> f = box.Twice; return x(f); } static int x(System.Func<int, int> f) { return 1; }"
    )]
    [TestCase("int Target(Box box) { System.Func<int, int> f = box.Self.Self.Twice; return 1; }")]
    [TestCase("int Target(int x) { return Apply(new Box().Twice); } static int Apply(System.Func<int, int> f) { return 1; }")]
    [TestCase("int Target(Box box) { System.Func<int, int> f; f = box.Self.Twice; return 1; }")]
    [TestCase("int Target(Derived d) { System.Func<int, int> f = d.Twice; return 1; } public sealed class Derived : Base { }")]
    [TestCase("int Target(Base b) { System.Func<int, int> f = b.Virtual; return 1; }")]
    [TestCase("int Target(IShape s) { System.Func<int, int> f = s.Area; return 1; }")]
    [TestCase("int Target(IShape s) { System.Func<int, int> f = new System.Func<int, int>(s.Area); return 1; }")]
    [TestCase("System.Func<string> Target(object o) { return o.ToString; }")]
    [TestCase("System.Func<int, int> Target(IShape s) { return s.Area; }")]
    [TestCase("int Target(Generic<int> g) { System.Func<int, int> f = g.Twice; return 1; }")]
    [TestCase("int Target<T>(Generic<T> g) { System.Func<T, T> f = g.Echo; return 1; }")]
    [TestCase("int Target(GenericDerived<int> g) { System.Func<int, int> f = g.Twice; return 1; }")]
    [TestCase("int Target(Box box) { System.Func<int, int> f = box.Identity<int>; return 1; }")]
    [TestCase("int Target<T>(Box box) { System.Func<T, T> f = box.Identity<T>; return 1; }")]
    [TestCase("int Target(string s) { System.Func<string, bool> f = s.Contains; return 1; }")]
    [TestCase("int Target(GenericBase<int> g) { System.Func<int, int> f = g.Virtual; return 1; }")]
    [TestCase("int Target(IGeneric<int> g) { System.Func<int, int> f = g.Twice; return 1; }")]
    [TestCase("int Target<T>(IGeneric<T> g) { System.Func<T, T> f = g.Echo; return 1; }")]
    [TestCase("System.Func<string> Target(int[] a) { return a.ToString; }")]
    [TestCase("System.Func<object> Target(int[] a) { return a.Clone; }")]
    [TestCase("System.Func<string> Target<T>(T x) where T : class { return x.ToString; }")]
    [TestCase("System.Func<int, int> Target<T>(T x) where T : Base { return x.Twice; }")]
    [TestCase("System.Func<int, int> Target<T>(T x) where T : class, IShape { return x.Area; }")]
    [TestCase("int Target<T>(T s) where T : IShape { System.Func<int, int> f = s.Area; return 1; }")]
    [TestCase("int Target(Shape s) { System.Func<int, int> f = s.Twice; return 1; }")]
    [TestCase("System.Func<string> Target(int x) { return x.ToString; }")]
    [TestCase("System.Action Target(System.Action d) { return d.Invoke; }")]
    [TestCase("System.Action Target(System.Action d) { return new System.Action(d.Invoke); }")]
    [TestCase("System.Func<System.Delegate[]> Target(System.Action d) { return d.GetInvocationList; }")]
    [TestCase("System.Func<System.Type> Target(object o) { return o.GetType; }")]
    [TestCase("System.Action Target(SelfCounter c) { return c.MakeBump(); }")]
    [TestCase("System.Func<double, double> Target() { return System.Math.Sin; }")]
    [TestCase("System.Func<System.Collections.Generic.IEnumerable<int>, bool> Target() { return System.Linq.Enumerable.Any<int>; }")]
    public void InstanceMethodGroupConversionLowers(string members)
    {
        using var subject = TypedProgramSubject.Create(members, InstanceTargets);
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention + " :: " + members);
    }

    [TestCase("int Target(int? x) { System.Func<string> f = x.ToString; return 1; }")]
    public void OtherMethodGroupsStillStop(string members)
    {
        using var subject = TypedProgramSubject.Create(members, InstanceTargets);

        Assert.That(subject.LowerSourceCalls(false, opaqueCalls: true).IsExact, Is.False, members);
    }

    [TestCase("int Target(int x) { int Local(int y) { x++; return y; } System.Func<int, int> f = Local; return 1; }")]
    [TestCase("int Target(int x) { int Local(int y) { return x + y; } System.Func<int, int> f = Local; return 1; }")]
    [TestCase("int Target(string s) { int Local(int y) { return s.Length + y; } System.Func<int, int> f = Local; return 1; }")]
    [TestCase(
        "int Target() { int Local(int y) { int z = y; System.Func<int> g = () => z; return g(); } System.Func<int, int> f = Local; return 1; }"
    )]
    [TestCase(
        "int Target() { int Local(int y) { System.Func<int, int> g = Local; return g(y); } System.Func<int, int> f = Local; return 1; }"
    )]
    public void LocalFunctionGroupsLower(string members)
    {
        using var subject = TypedProgramSubject.Create(members, InstanceTargets);
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention + " :: " + members);
    }

    [TestCase("System.Func<int, int> Target(IShape s) { return s.Area; }")]
    [TestCase("System.Func<int, int> Target() { return EffectfulInit.Twice; }")]
    [TestCase("System.Func<int, int> Target<T>() where T : IStaticOp<T> { return T.Apply; }")]
    public void AnUnknownMethodGroupNeedsUnknownCalls(string members)
    {
        using var subject = TypedProgramSubject.Create(
            members,
            InstanceTargets
                + " public static class EffectfulInit { static readonly int Seed = System.Environment.ProcessorCount; public static int Twice(int y) { return y + Seed; } }"
                + " public interface IStaticOp<T> { static abstract int Apply(int y); }"
        );

        Assert.That(subject.LowerSourceCalls(false).IsExact, Is.False);
    }

    private const string InstanceTargets =
        " public class Base { public int Twice(int y) { return y; } public virtual int Virtual(int y) { return y; } }"
        + " public sealed class Box { public Box Self = null; public int Twice(int y) { return y; } public T Identity<T>(T y) { return y; } }"
        + " public interface IShape { int Area(int y); } public struct Shape { public int Twice(int y) { return y; } }"
        + " public sealed class Generic<T> { public int Twice(int y) { return y; } public T Echo(T y) { return y; } } public sealed class GenericDerived<T> : Base { }"
        + " public class GenericBase<T> { public virtual int Virtual(int y) { return y; } } public interface IGeneric<T> { int Twice(int y); T Echo(T y); }"
        + " public sealed class SelfCounter { public int Count; public void BumpOnSelf() { Count++; } public System.Action MakeBump() => BumpOnSelf; }";

    [TestCase(
        "int Target(int x) { int before = Holder.Count; Holder.Bump(); return Holder.Count == before ? 1 : 0; } sealed class Holder { public static int Count; public static void Bump() { Count++; } }",
        TestName = "StaticDirectCallControl"
    )]
    [TestCase(
        "int Target(int x) { var box = new Box(); int before = box.Count; box.Bump(); return box.Count == before ? 1 : 0; } sealed class Box { public int Count; public void Bump() { Count++; } }",
        TestName = "InstanceDirectCallControl"
    )]
    public void DirectCallControlLowersExactly(string members)
    {
        using var subject = TypedProgramSubject.Create(members);
        var lowered = subject.LowerSourceCalls();

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention + " :: " + members);
    }
}
