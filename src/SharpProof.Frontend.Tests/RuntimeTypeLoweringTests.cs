using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
[Parallelizable(ParallelScope.Children)]
public sealed class RuntimeTypeLoweringTests
{
    private const string Types =
        " readonly struct Span { private readonly long ticks; public Span(long ticks) { this.ticks = ticks; } public long Ticks => ticks; }";

    [TestCase(1, null, null)]
    [TestCase(0, typeof(System.NullReferenceException), nameof(IrExceptionKind.NullReference))]
    [TestCase(-1, typeof(System.InvalidCastException), nameof(IrExceptionKind.InvalidCast))]
    public void AValueTypeNullPatternStillEvaluatesTheUnbox(int input, System.Type? exception, string? fault)
    {
        using var subject = TypedProgramSubject.Create(
            "bool Target(int x) => Is<int>(x > 0 ? (object)x : x == 0 ? null : (object)(long)x); " +
            "static bool Is<T>(object o) => (T)o is null;"
        );
        var lowered = subject.LowerSourceCalls();
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var replay = subject.Execute(lowered, [input]);
        Assert.That(replay.ConsumedApproximation, Is.False);
        var actual = subject.Invoke([input]);
        if (exception != null)
        {
            Assert.That(actual, Is.TypeOf(exception));
            Assert.That(replay.Status, Is.EqualTo(IrProgramExecutionStatus.Exception));
            Assert.That(replay.Exception!.Kind.ToString(), Is.EqualTo(fault));
            return;
        }
        Assert.That(actual, Is.False);
        Assert.That(replay.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
        Assert.That(replay.ReturnValue!.Boolean, Is.False);
    }

    [TestCase("int Target(int x) => Read<int>(x); static T Read<T>(object value) => (T)value;")]
    [TestCase("int Target(int x) => (int)Read<Span>(new Span(x)).Ticks; static T Read<T>(object value) => (T)value;")]
    [TestCase(
        "int Target(int x) => Read<int?>(x > 0 ? (object)x : x < 0 ? (object)(long)x : null) ?? -1; "
            + "static T Read<T>(object value) => (T)value;"
    )]
    public void BoundUnboxingReplaysPayloadAndFaults(string members)
    {
        foreach (var input in new[] { -2, 0, 1, 3 })
        {
            AssertAgrees(members + Types, [input]);
        }
    }

    [TestCase("int Target(int x) => x.CompareTo(0) + (x = 0);")]
    [TestCase("int Target(int x) => x.CompareTo(x = 0);")]
    [TestCase("int Target(int x) { object o = x; return o is int ? 1 : 0; }")]
    [TestCase("int Target(int x) { object o = x; return o is long ? 1 : 0; }")]
    [TestCase("int Target(int x) { object o = x > 0 ? (object)x : null; return (o is int?) ? 1 : 0; }")]
    [TestCase("int Target(int x) { object o = x > 0 ? (object)x : (object)(long)x; return (o is System.Nullable<int>) ? 1 : 0; }")]
    [TestCase("int Target(int x) { object o = (System.DayOfWeek)x; return (o is int?) ? 1 : 0; }")]
    [TestCase("int Target(int x) { object o = (System.DayOfWeek)x; return (o is System.DayOfWeek?) ? 1 : 0; }")]
    [TestCase("int Target(int x) { object o = x > 0 ? (object)x : null; return !(o is int?) ? 1 : 0; }")]
    [TestCase("int Target(int x) { object o = x; return (o is System.Nullable<System.DateTime>) ? 1 : 0; }")]
    [TestCase("int Target(int x) { object o = x; return ((o = (object)(x++)) is int?) ? x : -1; }")]
    [TestCase("int Target(int x) { object o = x; return (int)o + 1; }")]
    [TestCase("int Target(int x) { object o = x; return o is int i ? i * 2 : -1; }")]
    [TestCase("int Target(int x) => x is int n and > 0 ? n : 0;")]
    [TestCase("int Target(int x) => x is > 0 and int n ? n : 0;")]
    [TestCase("int Target(int x) => x is { } n and > 0 ? n : 0;")]
    [TestCase("int Target(int x) { object o = x > 0 ? (object)x : (object)(long)x; return o is not int n ? 0 : n; }")]
    [TestCase("int Target(int x) => (x++ is int n and > 0 ? n : 0) + x;")]
    [TestCase("int Target(int x) { object o = x; return o is int n and > 0 ? n : 0; }")]
    [TestCase(
        "int Target(int x) { object o = x > 0 ? (object)x : x < 0 ? (object)(long)x : null; return o is int n and (> 0 and < 3) ? n : -1; }"
    )]
    [TestCase("int Target(int x) { object o = x > 0 ? (object)x : null; return o is not (int and > 0) ? 1 : 0; }")]
    [TestCase("int Target(int x) { string s = x > 0 ? \"s\" : null; return s is string and { } ? 1 : 0; }")]
    [TestCase("int Target(int x) { object o = x; return (long)o > 0 ? 1 : 0; }")]
    [TestCase("int Target(int x) { object o = x > 0 ? (object)x : null; return (int)o; }")]
    [TestCase("int Target(int x) { object o = x > 0 ? (object)x : null; int? n = (int?)o; return n ?? -1; }")]
    [TestCase("int Target(int x) { object o = x > 0 ? (object)x : null; var n = o as int?; return n ?? -1; }")]
    [TestCase("int Target(int x) { object o = x > 0 ? (object)x : (object)(long)x; var n = o as int?; return n ?? -1; }")]
    [TestCase("int Target(int x) { object o = (System.DayOfWeek)x; return (int)o; }")]
    [TestCase("int Target(int x) { object o = (System.DayOfWeek)x; return (o as int?) ?? -1; }")]
    [TestCase("int Target(int x) { object o = (System.DayOfWeek)x; return ((int?)o) ?? -1; }")]
    [TestCase("int Target(int x) { int y = 1; return y.Equals((object)(y = x)) ? 1 : 0; }")]
    [TestCase("int Target(int x) { object o = (System.DayOfWeek)x; return o is int ? 1 : 0; }")]
    [TestCase("int Target(int x) { object o = (System.DayOfWeek)x; return o is System.DayOfWeek d ? (int)d + 10 : -1; }")]
    [TestCase("int Target(int x) { object o = x; return (int)(System.DayOfWeek)o; }")]
    [TestCase("int Target(int x) { System.IComparable c = x; return c is int ? 1 : 0; }")]
    [TestCase("int Target(int x) { object o = (Small)x; return o is byte ? 1 : o is Small ? 2 : 0; } enum Small : byte { A }")]
    [TestCase(
        "int Target(int x) { System.DayOfWeek? d = x > 0 ? (System.DayOfWeek)x : null; object o = d; return o is System.DayOfWeek e ? (int)e : -1; }"
    )]
    [TestCase("int Target(int x) { object o = x; return x.Equals(o) ? 1 : 0; }")]
    [TestCase("int Target(int x) { object o = (long)x; return x.Equals(o) ? 1 : 0; }")]
    [TestCase("int Target(int x) { object o = x > 0 ? (object)x : null; int? n = 2; return n.Equals(o) ? 1 : 0; }")]
    [TestCase("int Target(int x) { int? n = x > 0 ? x : null; object o = n; return o is int k ? k : -1; }")]
    [TestCase("int Target(int x) { object o = new int[x > 0 ? 1 : 0]; return o is int[] ? 1 : 0; }")]
    [TestCase("int Target(int x) { string s = x > 0 ? \"ab\" : null; return s is { } t ? t.Length : -1; }")]
    [TestCase("int Target(int x) { string s = x > 0 ? \"ab\" : null; return s is string t ? t.Length : -1; }")]
    [TestCase("int Target(int x) { string s = x > 0 ? \"ab\" : null; if (s is { } t) { return t.Length; } return -1; }")]
    [TestCase("int Target(int x) { int[] a = x > 0 ? new int[x] : null; return a is { } b ? b.Length : -1; }")]
    [TestCase("int Target(int x) { int[] a = x > 0 ? new int[x] : null; return a is int[] b ? b.Length : -2; }")]
    [TestCase("int Target(int x) { object o = x > 0 ? new object() : (object)x; return o is int ? 1 : o is string ? 2 : 0; }")]
    [TestCase("int Target(int x) { object o = x > 0 ? new object() : (object)x; var n = o as int?; return n ?? -1; }")]
    [TestCase("int Target(int x) { object o = x > 0 ? new object() : (object)new int[1]; return o is int[] ? 1 : 0; }")]
    [TestCase("int Target(int x) { object o = x > 0 ? new object() : (object)new long[2]; return o is int[] ? 1 : o is long[] ? 2 : 0; }")]
    [TestCase("int Target(int x) { object o = new Span(x); return o is Span s ? (int)s.Ticks : -1; }")]
    [TestCase("int Target(int x) { object o = new Span(x); return (int)((Span)o).Ticks; }")]
    [TestCase("int Target(int x) { object o = x > 0 ? (object)x : x < 0 ? (object)(long)x : null; return o is int or long ? 1 : 0; }")]
    [TestCase(
        "int Target(int x) { object o = x > 0 ? (object)x : x < 0 ? (object)(long)x : new object(); return o is int or System.DayOfWeek or long ? 1 : 0; }"
    )]
    [TestCase(
        "int Target(int x) { object o = x > 0 ? (object)x : x < 0 ? (object)(long)x : null; return o is not (int or long) ? 1 : 0; }"
    )]
    [TestCase("int Target(int x) { object o = x > 0 ? (object)x : x < 0 ? (object)(long)x : null; return o is null or int ? 1 : 0; }")]
    [TestCase(
        "int Target(int x) { object o = x > 0 ? (object)x : x < 0 ? (object)(long)x : null; return o is not null and not int ? 1 : 0; }"
    )]
    [TestCase(
        "int Target(int x) { object o = x > 0 ? (object)x : x < 0 ? (object)(long)x : null; return o is not int and not long ? 1 : 0; }"
    )]
    [TestCase(
        "int Target(int x) { object o = x > 0 ? new B() : x < 0 ? new D() : null; return o is B or D ? 1 : 0; } class A { } class B : A { } class D : A { }"
    )]
    [TestCase(
        "int Target(int x) { object o = x > 0 ? new B() : x < 0 ? new D() : null; return o is not (B or D) ? 1 : 0; } class A { } class B : A { } class D : A { }"
    )]
    [TestCase(
        "int Target(int x) { object o = x > 0 ? (object)new B() : x < 0 ? (object)new D() : (object)new A(); return o is A and not B ? 1 : 0; } class A { } class B : A { } class D : A { }"
    )]
    [TestCase(
        "int Target(int x) { object o = x > 0 ? (object)new B() : x < 0 ? (object)new A() : null; return o is A a and not B && a == o ? 1 : 0; } class A { } class B : A { }"
    )]
    [TestCase(
        "int Target(int x) { object o = x > 0 ? (object)new B() : x < 0 ? (object)new D() : (object)new A(); return o is A and not D ? 1 : 0; } interface I { } class A { } class B : A, I { } class D : A, I { }"
    )]
    public void RuntimeTypesReplayLikeTheRuntime(string members)
    {
        foreach (var input in new[] { -2, 0, 1, 3 })
        {
            AssertAgrees(members + Types, [input]);
        }
    }

    [TestCase("int Target(int x) { object o = x > 0 ? new int[1] : null; return o is int[] t ? t.Length : -1; }")]
    [TestCase(
        "int Target(int x) { System.Collections.Generic.IEnumerable<int> e = x > 0 ? new int[1] : null; return e is int[] t ? t.Length : -1; }"
    )]
    public void ADeclarationOfAStringOrArrayFromAnotherTypeKeepsItsRefusal(string members)
    {
        using var subject = TypedProgramSubject.Create(members + Types);

        Assert.That(subject.LowerSourceCalls().IsExact, Is.False);
    }

    private const string Nodes =
        " class Node { public int Count; public string Name; public Node Next; public int Size => Count * 2; }"
        + " class Leaf : Node { public int Extra; }";

    private const string Maybe = "Node n = x > 0 ? new Node { Count = x, Name = x > 2 ? \"big\" : null } : x < 0 ? null : new Node(); ";

    [TestCase("int Target(int x) { " + Maybe + "return n is { Count: 0 } ? 1 : 0; }")]
    [TestCase("int Target(int x) { " + Maybe + "return n is { Count: > 1 } ? 1 : 0; }")]
    [TestCase("int Target(int x) { " + Maybe + "return n is { Name: null } ? 1 : 0; }")]
    [TestCase("int Target(int x) { " + Maybe + "return n is { Name: \"big\" } ? 1 : 0; }")]
    [TestCase("int Target(int x) { " + Maybe + "return n is { Count: > 0, Name: null } ? 1 : 0; }")]
    [TestCase("int Target(int x) { " + Maybe + "return n is { Name: null, Count: > 0 } ? 1 : 0; }")]
    [TestCase("int Target(int x) { " + Maybe + "return n is { Count: 0 or 1 } ? 1 : 0; }")]
    [TestCase("int Target(int x) { " + Maybe + "return n is { Count: not 0 } ? 1 : 0; }")]
    [TestCase("int Target(int x) { " + Maybe + "return n is { Next: null } ? 1 : 0; }")]
    [TestCase("int Target(int x) { " + Maybe + "return n is not { Count: 0 } ? 1 : 0; }")]
    [TestCase("int Target(int x) { " + Maybe + "return n is not { Count: > 0, Name: null } ? 1 : 0; }")]
    [TestCase("int Target(int x) { " + Maybe + "return n is { Count: 0 } m ? m.Count + 5 : -1; }")]
    [TestCase("int Target(int x) { " + Maybe + "return n is Node { Count: 1 } ? 1 : 0; }")]
    [TestCase("int Target(int x) { " + Maybe + "if (n is { Count: > 0 } m) { return m.Count; } return -1; }")]
    [TestCase("int Target(int x) { " + Maybe + "return n is { Count: 1 } && n is { Name: null } ? 1 : 0; }")]
    [TestCase(
        "int Target(int x) { object o = "
            + "x > 0 ? (object)new Node { Count = x } : x < 0 ? null : new object(); return o is Node { Count: 1 } ? 1 : 0; }"
    )]
    [TestCase(
        "int Target(int x) { object o = x > 0 ? (object)new Leaf { Extra = x } : x < 0 ? null : (object)new Node(); return o is Leaf { Extra: > 1 } ? 1 : 0; }"
    )]
    [TestCase(
        "int Target(int x) { object o = x > 0 ? (object)new Leaf { Extra = x } : x < 0 ? null : (object)new Node(); return o is Node { Count: 0 } ? 1 : 0; }"
    )]
    [TestCase(
        "int Target(int x) { object o = x > 0 ? (object)new Leaf { Extra = x } : x < 0 ? null : (object)new Node(); return o is not Leaf { Extra: 1 } ? 1 : 0; }"
    )]
    [TestCase("int Target(int x) { " + Maybe + "return n is { Size: 4 } ? 1 : 0; }")]
    [TestCase("int Target(int x) { " + Maybe + "return n is { Size: > 0, Count: 1 } ? 1 : 0; }")]
    [TestCase("int Target(int x) { string s = x > 0 ? \"ab\" : null; return s is { Length: 2 } ? 1 : 0; }")]
    [TestCase("int Target(int x) { string s = x > 0 ? \"ab\" : null; return s is { Length: > 0 } t ? t.Length : -1; }")]
    [TestCase("int Target(int x) { int[] a = x > 0 ? new int[x] : null; return a is { Length: > 1 } ? 1 : 0; }")]
    [TestCase("int Target(int x) { " + Maybe + "return n is { Next: { Count: 1 } } ? 1 : 0; }")]
    [TestCase("int Target(int x) { " + Maybe + "return n is { Next: Node } ? 1 : 0; }")]
    [TestCase("int Target(int x) { " + Maybe + "return n is { Count: var c } ? c : 0; }")]
    [TestCase("int Target(int x) { " + Maybe + "return n is { Count: int c } ? c : -1; }")]
    [TestCase("int Target(int x) { " + Maybe + "return n is { Count: int c and > 0 } ? 10 / c : 0; }")]
    [TestCase("int Target(int x) { string s = x > 0 ? \"ab\" : x < 0 ? null : \"\"; return s is { Length: > 0 and int n } ? 10 / n : 0; }")]
    public void PropertyPatternsReplayLikeTheRuntime(string members)
    {
        foreach (var input in new[] { -2, 0, 1, 3 })
        {
            AssertAgrees(members + Nodes, [input]);
        }
    }

    [TestCase("int Target(int x) { return System.Environment.CommandLine is { Length: > 0 } ? 1 : 0; }")]
    [TestCase("int Target(int x) { System.Exception e = x > 0 ? new System.Exception() : null; return e is { Message: \"a\" } ? 1 : 0; }")]
    [TestCase(
        "int Target(int x) { "
            + Maybe
            + "return n is { Count: 1 } m && System.Math.Abs(((System.Func<int>)(() => m.Count))()) > 0 ? 1 : 0; }"
    )]
    public void APropertyPatternOfOtherShapesKeepsItsRefusal(string members)
    {
        using var subject = TypedProgramSubject.Create(members + Nodes);

        Assert.That(subject.LowerSourceCalls().IsExact, Is.False);
    }

    [TestCase("int Target(nint x) { return ((object)(int)x) is string ? 1 : 0; }")]
    [TestCase("int Target(nint x) { return ((object)(int)x) is not string ? 1 : 0; }")]
    [TestCase("int Target(nint x) { return ((object)(int)x) is string s ? s.Length : 0; }")]
    [TestCase("int Target(nint x) { return ((object)(int)x) is string or int ? 1 : 0; }")]
    [TestCase("int Target(nint x) { return ((object)(int)x) as string == null ? 1 : 0; }")]
    [TestCase("int Target(nint x) { return 1.Equals((object)(int)x) ? 1 : 0; }")]
    public void ANonExactOperandKeepsItsAbstention(string members)
    {
        using var subject = TypedProgramSubject.Create(members + Types);
        var lowered = subject.LowerSourceCalls();

        Assert.That(lowered.IsExact, Is.False);
        Assert.That(lowered.Classification.Abstention, Is.EqualTo(FrontendAbstention.ConversionMayChangeValue));
    }

    [TestCase("int Target(int x) { object o = x > 0 ? \"s\" : null; return o is string and { Length: > 0 } ? 1 : 0; }")]
    [TestCase("int Target(int x) => x is int n and > 0 ? ((System.Func<int>)(() => n))() : 0;")]
    [TestCase("int Target(int x) { return Check<int>(x); } static int Check<T>(object o) => o is T or string ? 1 : 0;")]
    public void ACombinedPatternOfOtherTestsKeepsItsRefusal(string members)
    {
        using var subject = TypedProgramSubject.Create(members + Types);

        Assert.That(subject.LowerSourceCalls().IsExact, Is.False);
    }

    [Test]
    public void ACombinedPatternNestedTooDeeplyKeepsItsRefusal()
    {
        var chain = string.Join(" or ", System.Linq.Enumerable.Repeat("string", 300));
        using var subject = TypedProgramSubject.Create(
            "int Target(int x) { object o = x > 0 ? \"s\" : null; return o is " + chain + " ? 1 : 0; }"
        );

        Assert.That(subject.LowerSourceCalls().IsExact, Is.False);
    }

    [TestCase("int Target(int x) { return Check(\"s\"); } static int Check(object o) => o is string ? 1 : 0;")]
    [TestCase("int Target(int x) { object o = x > 0 ? \"s\" : null; return o is string ? 1 : 0; }")]
    [TestCase("int Target(int x) { object o = x > 0 ? \"s\" : null; return o is string and { } ? 1 : 0; }")]
    public void AnUntrackedRuntimeTypeConsumesApproximation(string members)
    {
        ArgumentNullException.ThrowIfNull(members);
        using var subject = TypedProgramSubject.Create(members);
        var lowered = subject.LowerSourceCalls();

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        Assert.That(subject.Execute(lowered, [1]).ConsumedApproximation, Is.True);
    }

    [TestCase("int Target(int x) { object[][] rows = x > 0 ? new object[1][] : null; var s = (string[][])rows; return s == null ? 0 : 1; }", false)]
    [TestCase("int Target(int x) { object[,][] rows = x > 0 ? new object[1, 1][] : null; var s = (string[,][])rows; return s == null ? 0 : 1; }", false)]
    [TestCase("int Target(int x) { object[][] rows = x > 0 ? new object[1][] : null; var list = (System.Collections.Generic.IList<string[]>)rows; return list == null ? 0 : 1; }", true)]
    public void ExplicitJaggedArrayCastsReplayLikeTheRuntime(string members, bool allowUnknownException)
    {
        ArgumentNullException.ThrowIfNull(members);
        foreach (var input in new[] { 0, 1 })
        {
            using var subject = TypedProgramSubject.Create(members);
            var expected = subject.Invoke([input]);
            var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);
            Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention + ": " + members);
            var replay = subject.Execute(lowered, [input]);
            if (expected is System.Exception thrown)
            {
                if (allowUnknownException && replay.ConsumedApproximation)
                {
                    continue;
                }
                Assert.That(replay.ConsumedApproximation, Is.False, members + " with " + input);
                Assert.That(replay.Status, Is.EqualTo(IrProgramExecutionStatus.Exception), members + " threw " + thrown.GetType().Name);
                Assert.That(replay.Exception!.Kind, Is.EqualTo(IrExceptionKind.InvalidCast));
                continue;
            }
            Assert.That(replay.ConsumedApproximation, Is.False, members + " with " + input);
            Assert.That(replay.Status, Is.EqualTo(IrProgramExecutionStatus.Returned), members + " with " + input);
            Assert.That(
                replay.ReturnValue!.IntegerNumericValue,
                Is.EqualTo(new System.Numerics.BigInteger(System.Convert.ToInt64(expected, System.Globalization.CultureInfo.InvariantCulture))),
                members + " with " + input
            );
        }
    }

    [Test]
    public void NullOpenArrayTryCastStaysNullEvenWhenUnknownTestIsTrue()
    {
        using var subject = TypedProgramSubject.Create(
            "int Target(int x) { return Check<string>(x); } " +
            "static int Check<T>(int x) { object o = x > 0 ? new object() : null; return (o as T[][]) == null ? 0 : 1; }"
        );
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var factory = subject.Factory;
        var entry = subject.Context.Parameters.Single().Entry;
        var options = new IrProgramReplayOptions(request =>
        {
            var type = factory.GetVariableInfo(request.Variable).Type;
            return type == factory.BooleanType
                ? factory.CreateBooleanValue(true)
                : factory.CreateSequenceValue(type, []);
        });
        var replay = new IrProgramInterpreter(factory).Execute(
            lowered.Program,
            System.Collections.Immutable.ImmutableDictionary<IrVarId, IrValue>.Empty.Add(entry, factory.CreateIntegerValue(0)),
            10000,
            options,
            TestContext.CurrentContext.CancellationToken
        );
        Assert.That(replay.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
        Assert.That(replay.ReturnValue!.Integer, Is.EqualTo(0));
    }

    private static void AssertAgrees(string members, System.Collections.Immutable.ImmutableArray<object> inputs)
    {
        using var subject = TypedProgramSubject.Create(members);
        var expected = subject.Invoke(inputs);
        var lowered = subject.LowerSourceCalls();
        var context = members + " with " + string.Join(", ", inputs);
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention + ": " + context);
        var replay = subject.Execute(lowered, inputs);
        Assert.That(replay.ConsumedApproximation, Is.False, context);
        if (expected is System.Exception thrown)
        {
            Assert.That(replay.Status, Is.EqualTo(IrProgramExecutionStatus.Exception), context + " threw " + thrown.GetType().Name);
            return;
        }
        Assert.That(replay.Status, Is.EqualTo(IrProgramExecutionStatus.Returned), context);
        Assert.That(
            replay.ReturnValue!.IntegerNumericValue,
            Is.EqualTo(new System.Numerics.BigInteger(System.Convert.ToInt64(expected, System.Globalization.CultureInfo.InvariantCulture))),
            context
        );
    }
}
