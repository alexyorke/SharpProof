using System.Numerics;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class CSharpConstructLoweringTests
{
    private const string SharedTypes =
        "public sealed class Box { public int Value; } "
        + "public sealed class Holder { public Box Item; public int Count; } "
        + "public sealed class ObjHolder { public object Value; } "
        + "public sealed class Wrapper { public string Name; public Wrapper Next; } "
        + "public interface IHasValue { int X { get; } } "
        + "public struct OpaqueImpl : IHasValue { public double D; public int X => 1; } "
        + "public abstract record Choice<L, R> { public sealed record Left(L Value) : Choice<L, R>; public sealed record Right(R Value) : Choice<L, R>; } "
        + "public sealed class Pair { public int A; public string B; public void Deconstruct(out int a, out string b) { a = A; b = B; } } "
        + "public sealed class IntArrayPair { public int A; public int[] B; public void Deconstruct(out int a, out int[] b) { a = A; b = B; } } "
        + "public sealed class ExtPair { public int X; } "
        + "public static class ExtPairExtensions { public static void Deconstruct(this ExtPair p, out int x) { x = p.X; } } "
        + "public struct CustomValue { public int N; public override string ToString() => N.ToString(); } "
        + "public struct Cell { public int Number; public int Value => Number; } "
        + "public readonly struct Extent { public readonly int Size; public Extent(int size) { Size = size; } } "
        + "public struct Counter { public int Number; public int Next { get { return ++Number; } } } "
        + "public static class Calls { public static void Accept(object[] items) { } public static void AcceptSeq(System.Collections.Generic.IEnumerable<string> items) { } public static T Echo<T>(T[] items) => items[0]; }";

    [TestCase("int Target(int x) { object o = x > 0 ? null : new Box(); var s = (string)o; return s == null ? 1 : 0; }")]
    [TestCase("int Target(int x) { object o = x > 0 ? null : new Box(); var s = o as string; return s == null ? 1 : 0; }")]
    [TestCase("int Target(int x) { object o = x > 0 ? null : new Box(); return o is string s ? s.Length : -1; }")]
    [TestCase("int Target(int x) { object o = x > 0 ? null : new Box(); return o is string { Length: 2 } s ? s.Length : -1; }")]
    [TestCase("int Target(int x) { object o = x > 0 ? null : new Box(); return o switch { string s => s.Length, Box _ => 7, _ => 3 }; }")]
    [TestCase("int Target(int x) { string s = x > 0 ? \"ab\" : null; return s is System.IComparable c ? 1 : 0; }")]
    [TestCase("int Target(int x) { object o = x > 0 ? null : new Box(); return o is var v ? (v == null ? 1 : 2) : 0; }")]
    [TestCase("int Target(int x) => x switch { 0 => 10, var v => v + 1 };")]
    [TestCase("int Target(int x) { object o = x > 0 ? new Box() : null; return o is System.DateTime ? 1 : 0; }")]
    [TestCase("int Target(int x) { object o = x > 0 ? new Box() : null; return o is System.DateTime dt ? 1 : 0; }")]
    [TestCase(
        "int Target(int x) { var h = new ObjHolder { Value = x > 0 ? (object)x : x < 0 ? (object)(long)x : null }; "
            + "return h is { Value: int n and > 0 } ? n : -1; }"
    )]
    [TestCase(
        "int Target(int x) { var w = new Watch { Count = x }; return w is { Next: int n and > 0 } ? n + w.Count : w.Count; } "
            + "public sealed class Watch { public int Count; public int Next { get { return ++Count; } } }"
    )]
    [TestCase("int Target(int x) { object o = x > 0 ? new Box() : null; return o is System.DateTime or System.DateTimeOffset ? 1 : 0; }")]
    [TestCase("int Target(int x) { object o = x > 0 ? new Box() : null; return o is double or float or decimal ? 1 : 0; }")]
    [TestCase("int Target(int x) { Cell c = default; c.Number = x; return c is { Number: > 0 } v ? v.Number : 0; }")]
    [TestCase("int Target(int x) { Cell c = default; c.Number = x; return c is not { Value: > 0 } ? 0 : x; }")]
    [TestCase("int Target(int x) => default(Cell) is { Number: 0 } ? x : -1;")]
    [TestCase("int Target(int x) { Cell c = default; c.Number = x; if (c is { Number: > 0 } v) v.Number = -1; return c.Number; }")]
    [TestCase("int Target(int x) => new Extent(x++) is { Size: > 0 } e ? x - e.Size : x;")]
    [TestCase("int Target(int x) { object o = new Extent(x); return o is Extent { Size: > 0 } e ? e.Size : 0; }")]
    [TestCase(
        "int Target(int x) { object o = x > 0 ? (object)new Extent(x) : x < 0 ? (object)x : null; return o is Extent { Size: > 0 } e ? e.Size : -1; }"
    )]
    public void StringCastsAndPatternsReplayLikeTheRuntime(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member, SharedTypes);
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        foreach (var input in new[] { -1, 0, 1, 2 })
        {
            var expected = subject.Invoke([input]);
            var replay = subject.Execute(lowered, [input]);
            Assert.That(replay.ConsumedApproximation, Is.False, $"{member} with {input}");
            if (expected is Exception)
            {
                Assert.That(replay.Status, Is.EqualTo(IrProgramExecutionStatus.Exception), $"{member} with {input}");
            }
            else
            {
                Assert.That(replay.Status, Is.EqualTo(IrProgramExecutionStatus.Returned), $"{member} with {input}");
                Assert.That(replay.ReturnValue!.IntegerNumericValue, Is.EqualTo(new BigInteger((int)expected!)), $"{member} with {input}");
            }
        }
    }

    [TestCase("string Target(object o) => (string)o;")]
    [TestCase("string Target(object o) => o as string;")]
    [TestCase("int Target(object o) => o is string s ? s.Length : -1;")]
    [TestCase("int Target(object o) => o is string { Length: > 0 } s ? s.Length : -1;")]
    [TestCase("int Target(System.Collections.ArrayList a) { int n = 0; foreach (string s in a) { if (s != null) { n++; } } return n; }")]
    [TestCase("int Target(object[] a) { int n = 0; foreach (string s in a) { if (s != null) { n++; } } return n; }")]
    [TestCase(
        "void Target(object o, System.Threading.CancellationToken ct) { System.Reflection.MethodInfo m = null; m.Invoke(o, [o, ct]); }"
    )]
    [TestCase(
        "void Target(System.Type t) { System.Linq.Expressions.Expression.Call(typeof(string), \"Concat\", new System.Type[] { t }); }"
    )]
    [TestCase("object Target(string a, string b) { return System.Linq.Enumerable.Concat(new[] { a }, new[] { b }); }")]
    [TestCase("object Target(string a) { return new System.Collections.Generic.HashSet<string>(new[] { a }); }")]
    [TestCase(
        "System.Threading.Tasks.ValueTask<System.Collections.Generic.IEnumerable<string>> Target(string a) { return new System.Threading.Tasks.ValueTask<System.Collections.Generic.IEnumerable<string>>(new[] { a }); }"
    )]
    [TestCase("Box Target(Box b) => Calls.Echo(new[] { b });")]
    [TestCase("Box Target(Box b) => Calls.Echo([b]);")]
    [TestCase("void Target(System.DateTime d) { Calls.Accept(new object[] { d }); }")]
    [TestCase("void Target(System.Text.StringBuilder sb, int n, string s) { sb.Append($\"n={n}, s={s}\"); }")]
    [TestCase("string Target(System.ReadOnlySpan<char> s, int color) => $\"<FONT COLOR=#{color:X6}>{s}</FONT>\";")]
    [TestCase("string Target(CustomValue? v) => $\"v={v}\";")]
    [TestCase("string Target(string s, char c, bool b) => $\"{s,5}:{c,3}:{b:X}\";")]
    [TestCase("string Target(string s, char c, bool b, int x) => $\"v={s}:{c}:{b}:{x}\";")]
    [TestCase("string Target(string a, string b, bool f) => $\"{a}{(f ? \"\" : $\":{b}\")}->\" + $\"{b}\";")]
    [TestCase("bool Target<T>(T cursor) where T : class => cursor switch { Box b => b.Value > 0, _ => false };")]
    [TestCase("T Target<T>(object o, T fallback) => o switch { T t => t, _ => fallback };")]
    [TestCase("bool Target<T>(object o) where T : System.Exception => o is T t;")]
    [TestCase("int Target<T>(object o) => o is T { } ? 1 : 0;")]
    [TestCase("int Target(object o) => o switch { System.DateTime dt => dt.Year, System.DateTimeOffset dto => dto.Year, _ => 0 };")]
    [TestCase("int Target(object o) => o switch { System.DateTime { Year: > 2000 } dt => dt.Year, _ => 0 };")]
    [TestCase("int Target(System.DateTime dt) => dt is { Year: > 2000 } d ? d.Year : 0;")]
    [TestCase("int Target(System.TimeOnly time) { switch (time) { case { Hour: 0, Minute: 0 }: return 1; case { Hour: 12, Minute: 0 }: return 2; default: return 0; } }")]
    [TestCase("int Target(System.TimeOnly time) => time switch { { Hour: 0, Minute: 0 } => 1, { Hour: 12, Minute: 0 } => 2, _ => 0 };")]
    [TestCase("int Target<T>(System.Collections.Generic.IEnumerable<T> source) => source switch { System.Collections.Generic.ICollection<T> { Count: 0 } => 0, System.Collections.Generic.IReadOnlyCollection<T> { Count: 0 } => 1, _ => 2 };")]
    [TestCase(
        "int Target(Choice<int, string> c) => c switch { Choice<int, string>.Right(var s) => s.Length, Choice<int, string>.Left(var n) => n, _ => 0 };"
    )]
    [TestCase("int Target(object o) => o switch { Pair(var a, _) => a, _ => 0 };")]
    [TestCase("int Target(object o) => o switch { ExtPair(var x) => x, _ => 0 };")]
    [TestCase("int Target(bool a, int b) => (a, b) switch { (true, > 0) => 1, (_, 0) => 2, _ => 3 };")]
    [TestCase("int Target((bool, int) t) => t switch { (true, var n) => n, _ => 0 };")]
    [TestCase("int Target((int, int) t) => t is (1, > 0) pair ? 1 : 0;")]
    [TestCase("int Target((int, int) t) => t is (int n and > 0, _) ? n : 0;")]
    [TestCase("int Target(Pair p) => p is (> 0 and int n, _) ? n : 0;")]
    [TestCase(
        "int Target((Choice<int, string>, Choice<int, string>) t) => t switch { (Choice<int, string>.Right(var a), Choice<int, string>.Right(var b)) => a.Length + b.Length, _ => 0 };"
    )]
    [TestCase("int Target(Wrapper w) => w is { Next: Wrapper { Name: \"a\" } inner } ? inner.Name.Length : 0;")]
    [TestCase("bool Target(Wrapper w) => w is { Next.Name: \"a\" };")]
    [TestCase("int Target(Holder h) => h is { Item: Box { Value: > 0 } b } ? b.Value : 0;")]
    [TestCase("bool Target(Box b) => b is { Value: _ };")]
    [TestCase("int Target(ObjHolder h) => h is { Value: string s } ? s.Length : 0;")]
    [TestCase("int Target(ObjHolder h) => h is { Value: System.DateTime dt } ? dt.Year : 0;")]
    [TestCase("int Target(ObjHolder h) => h is { Value: not string } ? 1 : 0;")]
    [TestCase("int Target(System.DateTime dt) => dt switch { var d => d.Year };")]
    [TestCase("string Target(string s, bool b) => $\"{s,5}{(b ? \"a\" : \"b\")}\";")]
    public void ConstructsLowerExactlyWithOpaqueCalls(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member, SharedTypes);
        var context = new TotalLoweringContext(subject.Factory, subject.Context.Target)
        {
            AdmitsUnknownInitializerCalls = true,
            AdmitsReferenceParameters = true,
        };
        var lowered = RoslynProgramLowering.LowerCandidate(
            subject.Graph,
            context,
            static _ => true,
            null,
            TestContext.CurrentContext.CancellationToken,
            opaqueCalls: true
        );

        Assert.That(lowered.IsExact, Is.True, string.Join(", ", lowered.Abstentions.Select(static abstention => abstention.Reason)));
    }

    [TestCase("int Target(IHasValue input) => input switch { { X: 0 } => 1, { X: 1 } => 2, _ => 0 };")]
    [TestCase("int Target<T>(System.Collections.Generic.IEnumerable<T> source) => source switch { System.Collections.Generic.ICollection<T> { Count: 0 } => 0, System.Collections.Generic.IList<T> { Count: 1 } => 1, _ => 2 };")]
    [TestCase("int Target(TimeOnly clock) => clock switch { { Hour: 0 } => 1, { Hour: 12 } => 2, _ => 0 }; public readonly struct TimeOnly { public int Hour { get { System.Console.WriteLine(); return 0; } } }")]
    [TestCase("int Target(object o) => o is int[] { Length: 1 } ? 1 : 0;")]
    [TestCase("bool Target(OpaqueImpl s) => s is IHasValue { X: 1 };")]
    [TestCase("bool Target(Counter c) => c is { Next: 1 };")]
    [TestCase("bool Target(ObjHolder h) => h is { Value: int[] { Length: 1 } };")]
    [TestCase("bool Target((int, int[]) t) => t is (1, [1, .., 3]);")]
    [TestCase("bool Target(IntArrayPair p) => p is (1, [1, .., 3]);")]
    [TestCase("bool Target(int n) => __refvalue(__makeref(n), int) is var x;")]
    [TestCase("int Target(object o) => o is Pair(var a, var b) ? a : 0;", false)]
    [TestCase("int Target((int, int) t) => t is (1, 2) ? 1 : 0;", false)]
    [TestCase("string Target(string s, char c) => $\"{c,3}\";", false)]
    [TestCase("string Target(string s) => $\"{s,5}\";", false)]
    [TestCase("string Target(bool b) => $\"{b:X}\";", false)]
    [TestCase("string Target(System.ReadOnlySpan<char> s) => $\"{s}\";", false)]
    public void UnsupportedOrOpaqueDependentShapesStayRefused(string member, bool opaqueCalls = true)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member, SharedTypes);
        var context = new TotalLoweringContext(subject.Factory, subject.Context.Target)
        {
            AdmitsUnknownInitializerCalls = true,
            AdmitsReferenceParameters = true,
        };
        var lowered = RoslynProgramLowering.LowerCandidate(
            subject.Graph,
            context,
            static _ => true,
            null,
            TestContext.CurrentContext.CancellationToken,
            opaqueCalls: opaqueCalls
        );

        Assert.That(lowered.IsExact, Is.False);
    }

    [Test]
    public void InlinedSpecializedTypeParameterPatternStaysRefused()
    {
        using var subject = TypedProgramSubject.Create("bool Target(object o) => IsT<int>(o); static bool IsT<T>(object o) => o is T t;");
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: false);

        Assert.That(lowered.IsExact, Is.False);
    }

    [Test]
    public void CapturedMultiPartSplicedInterpolationLowers()
    {
        using var subject = TypedProgramSubject.Create(
            "string Target(string a, string b, string c, bool f) => $\"{a}-{b}-{c}-{a}\" + (f ? a : b);"
        );
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
    }

    [TestCase("int Target(Point p) => p switch { { X: 0, Y: 0 } => 1, { X: 1, Y: 0 } => 2, _ => 0 }; public sealed class Point { public int X { get; } public int Y { get; } }")]
    [TestCase("int Target(MutableBox b) => b switch { { Value: 0 } => 1, { Value: 1 } => 2, _ => 0 }; public sealed class MutableBox { public int Value { get; set; } }")]
    [TestCase("int Target(Point p) { switch (p) { case { X: 0 }: return 1; case { X: 1 }: return 2; default: return 0; } } public sealed class Point { public int X { get; } }")]
    [TestCase("int Target(Point p) => p switch { { X: 0 } when Check(p) => 1, { X: 1 } => 2, _ => 0 }; public sealed class Point { public int X { get; } } static bool Check(Point p) => true;")]
    public void FieldBackedPropertyPatternsInSwitchesLowerExactly(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member, SharedTypes);
        var context = new TotalLoweringContext(subject.Factory, subject.Context.Target)
        {
            AdmitsUnknownInitializerCalls = true,
            AdmitsReferenceParameters = true,
        };
        var lowered = RoslynProgramLowering.LowerCandidate(
            subject.Graph,
            context,
            static _ => true,
            null,
            TestContext.CurrentContext.CancellationToken,
            opaqueCalls: true
        );

        Assert.That(lowered.IsExact, Is.True, string.Join(", ", lowered.Abstentions.Select(static abstention => abstention.Reason)));
    }

    [TestCase("int Target(MutableBox b) => b switch { { Value: 0 } when Check(b) => 1, { Value: 1 } => 2, _ => 0 }; public sealed class MutableBox { public int Value { get; set; } } static bool Check(MutableBox b) => true;")]
    [TestCase("int Target(Counter c) => c switch { { Next: 0 } => 1, { Next: 1 } => 2, _ => 0 };")]
    [TestCase("int Target(VirtualBox b) => b switch { { Value: 0 } => 1, { Value: 1 } => 2, _ => 0 }; public class VirtualBox { public virtual int Value { get; } }")]
    public void MutableOrDispatchablePropertyPatternsInSwitchesStayRefused(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member, SharedTypes);
        var context = new TotalLoweringContext(subject.Factory, subject.Context.Target)
        {
            AdmitsUnknownInitializerCalls = true,
            AdmitsReferenceParameters = true,
        };
        var lowered = RoslynProgramLowering.LowerCandidate(
            subject.Graph,
            context,
            static _ => true,
            null,
            TestContext.CurrentContext.CancellationToken,
            opaqueCalls: true
        );

        Assert.That(lowered.IsExact, Is.False);
    }
}
